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

    public FakeRouterPoller(Database.Store store, DeviceInventory inventory)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
        _loop = Task.Run(() => LoopAsync(_stop.Token));
    }

    /// <summary>Swaps in the demo generator's poll. Call before the loop's first tick, or the
    /// first poll may already have run (harmless: it reports "no router configured").</summary>
    public void UseFake(Func<RouterState> fake) => _fake = fake;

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

    /// <summary>Tests only: blocks until the first poll has completed. Throws if the poller was
    /// disposed first.</summary>
    public void WaitForFirstPoll() => _firstPoll.Wait(TimeSpan.FromSeconds(10));

    /// <summary>The state the last poll produced. The dashboard reads this.</summary>
    public RouterState Last
    {
        get { lock (_gate) return _last; }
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
                lock (_gate) _last = state;
                if (state.Ok)
                {
                    // The same fold a real poll runs: sightings in, stale devices offline, and the
                    // trusted names (shared-name guard applied) remembered for display.
                    _inventory.ApplyClients(state.Clients, state.Updated ?? DateTimeOffset.UtcNow);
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