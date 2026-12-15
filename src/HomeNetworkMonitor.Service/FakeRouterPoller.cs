using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Service;

/// <summary>
/// The router the service polls. In production it is the configured backend (Peplink, later
/// UniFi) talking to the real router. In demo mode there is no real router - the brief forbids
/// any live call until the cutover - so a fake one takes over: the demo generator's poll, on
/// the same cadence, filling the same <see cref="RouterState"/> shape.
///
/// The poller is deliberately thin: one task, one poll every few seconds, the result handed to
/// the device inventory and kept for the dashboard. Everything downstream reads the state the
/// poller produces, whether it came from the real router or the fake one.
/// </summary>
public sealed class FakeRouterPoller : IDisposable
{
    /// <summary>How long between polls. The Python collector polled every 5 seconds.</summary>
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);


    private readonly Database.Store _store;
    private readonly DeviceInventory _inventory;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private Func<RouterState>? _fake;
    private RouterState _last = new() { Ok = false, Error = "No router is configured yet." };
    private readonly object _gate = new();
    private volatile bool _frozen;
    private readonly ManualResetEventSlim _firstPoll = new(false);
    private volatile IRouterBackendOwner? _backend;
    private readonly PollFold _fold = new();

    public FakeRouterPoller(Database.Store store, DeviceInventory inventory)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
        Rates = new DeviceRates(store);
        Wans = new WanHealth(store);
        _loop = Task.Run(() => LoopAsync(_stop.Token));
    }

    /// <summary>Swaps in the demo generator's poll. Call before the loop's first tick, or the
    /// first poll may already have run (harmless: it reports "no router configured").</summary>
    public void UseFake(Func<RouterState> fake)
    {
        _fake = fake;
        Wans.CountRates = true; // the generator has rates, not counters
    }

    /// <summary>
    /// Swaps in the real backend - the configured router client. Like <see cref="UseFake"/>, it
    /// takes effect from the next tick. Passing null drops the backend: the poller goes back to
    /// reporting "no router configured". The backend is not disposed here - the caller owns it.
    /// </summary>
    public void UseBackend(IRouterBackendOwner? backend) => _backend = backend;

    /// <summary>
    /// Tests only: freezes the loop after the first completed poll, so the state the payload is
    /// built from is one stable snapshot instead of a five-second tick that may land between
    /// reads. Returns once that first poll has landed, so a test never waits on a clock.
    /// </summary>
    public void FreezeAfterFirstPoll() => _frozen = true;

    /// <summary>Tests only: blocks until the first poll has completed - its inventory, rates and
    /// WAN records included. Throws when it has not within a minute, rather than letting the test
    /// carry on with no poll and fail somewhere less obvious.</summary>
    public void WaitForFirstPoll()
    {
        if (!_firstPoll.Wait(TimeSpan.FromMinutes(1)))
            throw new TimeoutException("The poller's first poll did not complete within a minute.");
    }

    /// <summary>The state the dashboard reads: the last poll's, or - while a run of failed polls
    /// is younger than <see cref="PollFold.HoldLastGoodFor"/> - the last good one, carrying the
    /// newest error.</summary>
    public RouterState Last
    {
        get { lock (_gate) return _last; }
    }

    /// <summary>Each device's speed, from every good poll: the device panel's charts.</summary>
    public DeviceRates Rates { get; }

    /// <summary>Each WAN's data use and the failover timeline, from the good polls.</summary>
    public WanHealth Wans { get; }

    /// <summary>How the polls are going, for the health page.</summary>
    public PollHealth Health
    {
        get { lock (_gate) return _fold.Health; }
    }

    private async Task LoopAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try { await Task.Delay(Interval, cancellation); }
            catch (OperationCanceledException) { break; }
            try
            {
                RouterState state;
                if (_fake is { } fake) state = fake();
                else if (_backend is { } backend) state = await backend.PollAsync(cancellation);
                else state = new RouterState { Ok = false, Error = "No router is configured yet." };
                lock (_gate) _last = _fold.Apply(state, DateTimeOffset.UtcNow);
                if (state.Ok)
                {
                    // The same fold a real poll runs: sightings in, stale devices offline, and the
                    // trusted names (shared-name guard applied) remembered for display.
                    _inventory.ApplyClients(state.Clients, state.Updated ?? DateTimeOffset.UtcNow);
                    // Each client's speed, for the device panel. A good poll only: a failed one
                    // that leans on the last good picture would repeat old speeds as new.
                    Rates.Record(state.Clients, DateTimeOffset.UtcNow);
                    // Data use and the failover timeline (the Health tab).
                    Wans.Record(state.Wan, DateTimeOffset.UtcNow);
                }
                _firstPoll.Set();
                if (_frozen) break; // the test's deterministic snapshot; one poll, no more
            }
            catch (Exception)
            {
                // A failed poll never kills the loop: the next tick tries again, and the health
                // line shows whatever the last good state was.
            }
        }
    }

    public void Dispose()
    {
        _firstPoll.Set(); // never leave a test waiting on a poll that will not come
        _stop.Cancel();
        try { _loop.Wait(TimeSpan.FromSeconds(5)); } catch { /* shutting down */ }
        _firstPoll.Dispose();
        _stop.Dispose();
    }
}

/// <summary>The poller's running record, for the health page.</summary>
public sealed record PollHealth(long Polls, long Failures, long ConsecutiveFailures, string? LastError,
    DateTimeOffset? LastErrorAt, DateTimeOffset? LastOkAt);

/// <summary>
/// Folds each poll's result into what the dashboard reads. A good poll is taken as it is. A failed
/// one is counted, and while the last good picture is younger than <see cref="HoldLastGoodFor"/>
/// that picture stays - still ok, with its own <c>Updated</c> time and the failure in
/// <c>Error</c> - so one refused call does not blank the client list and the device count. Not
/// thread-safe; the poller calls it under its lock.
/// </summary>
internal sealed class PollFold
{
    /// <summary>How long a failed poll may lean on the last good one. Past this age the picture
    /// is too old to call "now" and the failed state is shown as it is.</summary>
    internal static readonly TimeSpan HoldLastGoodFor = TimeSpan.FromSeconds(60);

    private RouterState? _lastGood;
    private long _polls, _failures, _consecutiveFailures;
    private string? _lastError;
    private DateTimeOffset? _lastErrorAt;

    public PollHealth Health =>
        new(_polls, _failures, _consecutiveFailures, _lastError, _lastErrorAt, _lastGood?.Updated);

    public RouterState Apply(RouterState state, DateTimeOffset now)
    {
        _polls++;
        if (state.Ok)
        {
            _consecutiveFailures = 0;
            _lastGood = state;
            return state;
        }
        _failures++;
        _consecutiveFailures++;
        _lastError = state.Error;
        _lastErrorAt = now;
        if (_lastGood is { Updated: { } goodAt } good && now - goodAt <= HoldLastGoodFor)
        {
            return new RouterState
            {
                Ok = true,
                Error = state.Error,
                Updated = good.Updated,
                Wan = good.Wan,
                Clients = good.Clients,
                DownKbps = good.DownKbps,
                UpKbps = good.UpKbps,
                WanDownKbps = good.WanDownKbps,
                WanUpKbps = good.WanUpKbps,
            };
        }
        return state;
    }
}
