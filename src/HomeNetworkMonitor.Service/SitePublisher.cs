using System.Net.Http.Json;
using System.Text.Json;
using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Service;

/// <summary>
/// Pushes home's state to the website. One direction only: this service POSTs, and the site never
/// calls home. Everything the site shows was sent by one of these pushes.
///
/// Three cadences, per the phase 3 brief:
///   - a snapshot every 30 seconds - the picture of the network right now;
///   - a rollup every five minutes - the five-minute totals, so the site keeps a history without
///     keeping every snapshot;
///   - events as they happen, batched and capped so a burst of firewall lines cannot flood the
///     channel or the site's disk.
///
/// It stays off until a site URL is configured in Settings. The private key is generated on first
/// run and never leaves the service; the site holds only the public key.
///
/// Outages: a failed push backs off and retries. A missed snapshot is skipped (the next one
/// supersedes it - the site shows the newest picture, not a queue of old ones). A missed rollup is
/// filled in when the site returns, because the rollup is the history and skipping it would leave
/// a hole. Events are not replayed either: a gap in the event log is honest, and the site is told
/// when a batch was truncated.
///
/// History: the site files a request for data older than its retention, and home answers inside the
/// next push's response. Home only ever sends, so a request can only reach it that way - there is
/// no endpoint here for the site to call.
///
/// The hard rule every payload here carries: NO MACs, and NO IPs except the WAN's own public
/// address. Devices are named, remote hosts are companies and countries. The eye button is the
/// only way a LAN address leaves home, and it is not this channel.
/// </summary>
public sealed class SitePublisher : IDisposable
{
    /// <summary>Snapshot cadence. The brief says 30 seconds.</summary>
    public static readonly TimeSpan SnapshotInterval = TimeSpan.FromSeconds(30);

    /// <summary>Rollup cadence. The brief says five minutes.</summary>
    public static readonly TimeSpan RollupInterval = TimeSpan.FromMinutes(5);

    /// <summary>How long an event batch waits before it is sent, so a trickle of lines is not one
    /// push per line.</summary>
    public static readonly TimeSpan EventBatchInterval = TimeSpan.FromSeconds(10);

    /// <summary>How long the addresses push waits when nothing changed: the inventory is sent as
    /// soon as it changes, and otherwise at most this often.</summary>
    public static readonly TimeSpan AddressesInterval = TimeSpan.FromMinutes(5);

    /// <summary>The most events one push carries. A burst beyond this is truncated and the site is
    /// told, rather than the push growing without bound.</summary>
    public const int MaxEventsPerPush = 200;

    /// <summary>How many devices one payload lists. The dashboard shows the top 40; the push
    /// matches it, so the site is not handed rows it cannot draw.</summary>
    public const int MaxDevicesPerPush = 40;

    /// <summary>The most map points one payload carries, and the most companies.</summary>
    public const int MaxPointsPerPush = 100;
    public const int MaxServicesPerPush = 20;
    public const int MaxRemotesPerPush = 40;
    public const int MaxOrgsPerPush = 20;

    /// <summary>Backoff floor and ceiling. A site that is down is retried, not abandoned.</summary>
    public static readonly TimeSpan RetryFloor = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan RetryCeiling = TimeSpan.FromMinutes(5);

    private readonly Store _store;
    private readonly IngestHost _ingest;
    private readonly DeviceInventory _inventory;
    private readonly FakeRouterPoller _poller;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly object _gate = new();

    // One answering pass at a time: a history upload is answered through the same SendAsync that
    // reads answers, and the store holds only one open reader per query. Without this, the
    // answer to a history push would re-enter the answering pass with a database query already
    // open. The real site never files a request inside the answer to its own answer; this keeps
    // that guarantee even against a broken one.
    private readonly SemaphoreSlim _answering = new(1, 1);

    private string _url = "";
    private string _privateKeyPem = "";
    private TimeSpan _backoff = RetryFloor;
    private DateTimeOffset _nextRollupAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastRollupSentAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastSnapshotAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastEventPushAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastAddressesAt = DateTimeOffset.MinValue;
    // The addresses list as last successfully sent, in wire order. The publisher compares the
    // inventory against it to decide whether the list changed: a change pushes immediately, and
    // an unchanged list waits out the five-minute floor. Guarded by _gate like the other
    // cadence state. Null until the first successful send.
    private List<PushAddress>? _lastSentAddresses;
    // Set when the test fixture seeds events. The publisher does not know the fixture's clock
    // from its own, so it does not guess: a seeded backlog is pushed on the first tick.
    private volatile bool _eventsSeeded;
    private long _pushed;
    private long _failed;
    private string? _lastError;

    public SitePublisher(Store store, IngestHost ingest, DeviceInventory inventory, FakeRouterPoller poller,
        HttpClient? http = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _ingest = ingest ?? throw new ArgumentNullException(nameof(ingest));
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
        _poller = poller ?? throw new ArgumentNullException(nameof(poller));
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _loop = Task.Run(() => LoopAsync(_stop.Token));
        _linkLoop = Task.Run(() => LinkLiveLoopAsync(_stop.Token));
        _deviceLoop = Task.Run(() => DeviceLoopAsync(_stop.Token));
    }

    private readonly Task _deviceLoop;
    private IReadOnlyList<string> _siteDeviceViewers = [];
    private bool _siteAcceptsDevice;

    /// <summary>The device keys the site's last answer said someone is looking at.</summary>
    public IReadOnlyList<string> SiteDeviceViewers { get { lock (_gate) return _siteDeviceViewers; } }

    private async Task DeviceLoopAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(DeviceDetailLimits.PushSeconds), cancellation); }
            catch (OperationCanceledException) { break; }
            try { await DeviceTickAsync(cancellation); }
            catch (OperationCanceledException) { break; }
            catch { /* a failed device push is skipped; the next tick tries again */ }
        }
    }

    /// <summary>
    /// One device push, when the site says someone has a device panel open: the detail of each
    /// device it names, the same answer home's own /api/device gives. A key home does not know is
    /// skipped. Internal so a test drives it without the clock.
    /// </summary>
    internal async Task<bool> DeviceTickAsync(CancellationToken cancellation)
    {
        string url, key;
        IReadOnlyList<string> viewers;
        bool accepts;
        lock (_gate) { url = _url; key = _privateKeyPem; viewers = _siteDeviceViewers; accepts = _siteAcceptsDevice; }
        if (!accepts || viewers.Count == 0 || url.Length == 0) return false;
        var now = DateTimeOffset.UtcNow;
        var details = viewers.Where(DeviceDetailLimits.IsDeviceKey).Distinct(StringComparer.Ordinal)
            .Take(DeviceDetailLimits.MaxDevicesPerPush)
            .Select(k => DeviceDetailApi.Build(_store, _inventory, _poller, k, now))
            .OfType<DeviceDetail>()
            .ToList();
        if (details.Count == 0) return false;
        return await SendAsync(PushKinds.Device, PushPayloadJson.Write(new DevicePush { Devices = details }), url, key,
            cancellation, answerRequests: false);
    }

    private readonly Task _linkLoop;
    private RadioPoller? _radios;
    private bool _siteLinkViewer;

    /// <summary>The radio poller, for the near-live link pushes: while the site says its Link tab
    /// is open, the poller is kept at its fast rate and its newest readings go up every
    /// <see cref="PushKinds.LinkLiveSeconds"/> seconds.</summary>
    public void UseRadios(RadioPoller radios) => _radios = radios;

    private HealthReport? _health;

    /// <summary>Whether the site's last answer said it takes health pushes.</summary>
    private bool _siteAcceptsHealth;

    /// <summary>The Health tab's source: with it, every snapshot tick also pushes the tab to a
    /// site that takes it.</summary>
    public void UseHealth(HealthReport health) => _health = health;

    private AlertEngine? _alerts;

    /// <summary>Whether the site's last answer said it takes alert pushes.</summary>
    private bool _siteAcceptsAlerts;

    /// <summary>The alerts' source: with it, every snapshot tick also pushes the open and recently
    /// cleared alerts to a site that takes them, and rule changes asked for on the site are applied.</summary>
    public void UseAlerts(AlertEngine alerts) => _alerts = alerts;

    /// <summary>True while the site's last answer said someone has its Link tab open.</summary>
    public bool SiteLinkViewer { get { lock (_gate) return _siteLinkViewer; } }

    private async Task LinkLiveLoopAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(PushKinds.LinkLiveSeconds), cancellation); }
            catch (OperationCanceledException) { break; }
            try { await LinkLiveTickAsync(cancellation); }
            catch (OperationCanceledException) { break; }
            catch { /* a failed live push is skipped; the next tick tries again */ }
        }
    }

    /// <summary>One near-live link push, when the site says a viewer is there. Internal so a
    /// test drives it without the clock.</summary>
    internal async Task<bool> LinkLiveTickAsync(CancellationToken cancellation)
    {
        string url, key;
        bool viewer, accepts;
        lock (_gate) { url = _url; key = _privateKeyPem; viewer = _siteLinkViewer; accepts = _siteAcceptsLink; }
        if (!viewer || !accepts || url.Length == 0 || _radios is not { } radios) return false;
        radios.MarkViewed(PushKinds.LinkLiveSeconds * 2);
        if (BuildLink(radios.LatestLive()) is not { } push) return false;
        return await SendAsync(PushKinds.Link, PushPayloadJson.Write(push with { Live = true }), url, key, cancellation,
            answerRequests: false);
    }

    /// <summary>
    /// Reads the settings and starts or stops pushing. Called at start and after every settings
    /// save, so turning pushing on does not need a restart.
    /// </summary>
    public void ApplySettings()
    {
        var url = (_store.GetSetting(SettingsStore.SiteUrlKey) ?? "").Trim();
        lock (_gate)
        {
            if (url.Length == 0)
            {
                if (_url.Length > 0) Console.WriteLine("Website push: off (no site URL configured).");
                _url = "";
                _privateKeyPem = "";
                return;
            }
            if (url == _url) return; // unchanged: nothing to do, and no new key generated

            if (!TrySiteUrl(url, out var normalised))
            {
                Console.Error.WriteLine($"Website push: the configured URL is not usable ({url}). Pushing stays off.");
                _url = "";
                return;
            }

            _url = normalised;
            _privateKeyPem = PushKeys.EnsurePrivateKey(_store);
            _backoff = RetryFloor;
            _nextRollupAt = DateTimeOffset.MinValue; // a fresh start fills the rollup it missed
            Console.WriteLine($"Website push: on, pushing to {normalised}.");
        }
    }

    /// <summary>The push endpoint's path under the site root.</summary>
    internal const string EndpointPath = "/network/push";

    /// <summary>
    /// Normalises the configured URL into the push endpoint. Accepts a site root
    /// (https://example.com) or the endpoint itself, and refuses anything that is not
    /// https - the signature proves who sent a push, not that nobody read it.
    /// </summary>
    internal static bool TrySiteUrl(string url, out string endpoint)
    {
        endpoint = "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed)) return false;
        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (parsed.UserInfo.Length > 0) return false; // credentials in a URL are a mistake, not a feature

        // The endpoint is {root}/network/push. Not under /api: the live host answers every
        // /api/* path itself, before the site sees it. A URL that already names the endpoint,
        // including the old /api/network/push, is cut back to its root and gets the current one.
        var path = parsed.AbsolutePath.TrimEnd('/');
        foreach (var suffix in new[] { "/api/network/push", "/network/push" })
        {
            if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                path = path[..^suffix.Length];
                break;
            }
        }
        endpoint = $"{parsed.Scheme}://{parsed.Authority}{path}{EndpointPath}";
        return true;
    }

    /// <summary>True when a site URL is configured and pushing is on.</summary>
    public bool IsEnabled
    {
        get { lock (_gate) return _url.Length > 0; }
    }

    /// <summary>How many pushes succeeded, failed, and what the last failure said. For the health
    /// line and the console; never carries the URL's credentials or the key.</summary>
    public (long Pushed, long Failed, string? LastError, DateTimeOffset LastSnapshot, DateTimeOffset LastRollup) Status
    {
        get
        {
            lock (_gate) return (_pushed, _failed, _lastError, _lastSnapshotAt, _lastRollupSentAt);
        }
    }

    private async Task LoopAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try { await Task.Delay(SnapshotInterval, cancellation); }
            catch (OperationCanceledException) { break; }

            // A test driving a tick by hand owns the cadence: the loop stands down while it does.
            if (!await _pause.WaitAsync(0, cancellation)) continue;
            try
            {
                try { await TickAsync(cancellation); }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    // A failed tick never kills the loop: the next one tries again, and the health
                    // line shows what went wrong.
                    NoteFailure(ex.Message);
                }
            }
            finally { _pause.Release(); }
        }
    }

    /// <summary>Tests only: drives one tick through the configured transport, so the cadence and
    /// the failure accounting can be checked without waiting on the loop's 30-second clock.
    /// The loop is stopped first: a tick driven by hand must not race the loop's own ticks.</summary>
    internal async Task TickForTestAsync(CancellationToken cancellation)
    {
        await _pause.WaitAsync(cancellation);
        try { await TickAsync(cancellation); }
        finally { _pause.Release(); }
    }

    /// <summary>Held by <see cref="TickForTestAsync"/> while a test drives a tick by hand, so the
    /// loop's own ticks stand down and the two cannot interleave.</summary>
    private readonly SemaphoreSlim _pause = new(1, 1);

    /// <summary>Tests only: marks the fixture's events as a seeded backlog, so the first tick
    /// pushes them even when the batch interval has not passed since the publisher started. The
    /// publisher does not know the fixture's clock from its own, so it does not guess.</summary>
    internal void NoteEventsSeededForTest() => _eventsSeeded = true;

    private async Task TickAsync(CancellationToken cancellation)
    {
        string url, key;
        lock (_gate)
        {
            if (_url.Length == 0) return; // off: nothing to do, and no key is generated
            url = _url;
            key = _privateKeyPem;
        }

        var now = DateTimeOffset.UtcNow;
        var rollupDue = false;
        lock (_gate) rollupDue = now >= _nextRollupAt;

        // Rollups first: a missed one is filled in when the site returns, and the rollup that is
        // due now is the one that was missed.
        if (rollupDue)
        {
            var rollup = PushPayloadJson.Write(BuildRollup(now));
            if (await SendAsync(PushKinds.Rollup, rollup, url, key, cancellation))
            {
                lock (_gate)
                {
                    _lastRollupSentAt = now;
                    _nextRollupAt = now.Add(RollupInterval);
                    _backoff = RetryFloor;
                }
                // The radio link rides with the rollup, every five minutes, to a site that takes it.
                bool link;
                lock (_gate) link = _siteAcceptsLink;
                if (link && BuildLink() is { } linkPush)
                    await SendAsync(PushKinds.Link, PushPayloadJson.Write(linkPush), url, key, cancellation);
            }
            else
            {
                // The rollup is the history: keep the window where it was so the next success
                // fills the gap rather than skipping it.
                lock (_gate) _nextRollupAt = now;
                return;
            }
        }

        // Then the snapshot. A missed one is skipped, not queued: the site shows the newest
        // picture, and an old one would only make the page lie about "as of".
        var snapshot = PushPayloadJson.Write(BuildSnapshot(now));
        if (await SendAsync(PushKinds.Snapshot, snapshot, url, key, cancellation))
        {
            lock (_gate)
            {
                _lastSnapshotAt = now;
                _backoff = RetryFloor;
            }
        }
        else
        {
            return;
        }

        // The alerts ride with every snapshot too: every open one and those cleared lately, so a
        // missed push changes nothing - the next one carries the same picture.
        bool alertsOn;
        lock (_gate) alertsOn = _siteAcceptsAlerts;
        if (alertsOn && _alerts is { } engine)
        {
            try { await SendAsync(PushKinds.Alerts, PushPayloadJson.Write(engine.BuildPush(now)), url, key, cancellation); }
            catch (Exception ex) when (ex is not OperationCanceledException) { NoteFailure(PushKinds.Alerts, $"alerts: {ex.Message}"); }
        }

        // The Health tab rides with every snapshot (30 s, the key machines' check interval), to a
        // site that takes it. Names only: no host, no address. A failure waits for the next tick.
        bool health;
        lock (_gate) health = _siteAcceptsHealth;
        if (health && _health is { } report)
        {
            try { await SendAsync(PushKinds.Health, PushPayloadJson.Write(report.Build(now)), url, key, cancellation); }
            catch (Exception ex) when (ex is not OperationCanceledException) { NoteFailure(PushKinds.Health, $"health: {ex.Message}"); }
        }

        // Then the addresses: the one payload that carries IPs and MACs. It goes when the
        // inventory changed since the last successful send, and otherwise at most every five
        // minutes. A failed send leaves the list unmarked, so the next tick retries it.
        var addresses = BuildAddresses().Devices;
        List<PushAddress>? lastSent;
        lock (_gate) lastSent = _lastSentAddresses;
        var changed = lastSent is null || !AddressesEqual(lastSent, addresses);
        if (changed || now - _lastAddressesAt >= AddressesInterval)
        {
            if (await SendAsync(PushKinds.Addresses, PushPayloadJson.Write(new AddressesPush { Devices = addresses }),
                    url, key, cancellation))
            {
                lock (_gate)
                {
                    _lastAddressesAt = now;
                    _lastSentAddresses = [.. addresses];
                    _backoff = RetryFloor;
                }
            }
        }

        // Events last: they ride along on the same connection, and a batch is only sent when one
        // has accumulated and the batch interval has passed. A seeded backlog is the exception:
        // the fixture's events are already old, and waiting the full interval would make the
        // first tick after a restart look like nothing happened.
        if (_eventsSeeded || now - _lastEventPushAt >= EventBatchInterval)
        {
            var events = TakeEvents(out var dropped);
            if (events.Count > 0 && await SendAsync(PushKinds.Events, PushPayloadJson.Write(new EventsPush
            {
                Events = events,
                Truncated = dropped > 0,
                Dropped = dropped,
            }), url, key, cancellation))
            {
                lock (_gate) _lastEventPushAt = now;
            }
        }
    }

    /// <summary>
    /// One signed push. Returns false when the site refused it or could not be reached; the caller
    /// decides what to do next (skip the snapshot, keep the rollup window).
    /// </summary>
    private async Task<bool> SendAsync(string kind, string payloadJson, string url, string privateKeyPem,
        CancellationToken cancellation, bool answerRequests = true)
    {
        if (PausedUntil(kind) is not null) return false; // refused lately: wait out the pause quietly
        var envelope = PushEnvelope.Create(kind, payloadJson, privateKeyPem);
        try
        {
            using var response = await _http.PostAsJsonAsync(url, envelope, PushEnvelope.Json, cancellation);
            if (!response.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;
                if (code is >= 400 and < 500 && Pausable(kind))
                {
                    // The site refused this push: the same one tomorrow is refused the same way.
                    // Stop sending this kind for a while, longer each time, instead of every tick.
                    var pause = Pause(kind);
                    NoteFailure(kind, $"{kind}: the site answered {code}; not sending {kind} again for {pause.TotalMinutes:0} min.");
                }
                else NoteFailure(kind, $"{kind}: the site answered {code}.");
                return false;
            }
            lock (_gate) _paused.Remove(kind);

            lock (_gate)
            {
                _pushed++;
                _lastError = null;
                _warned.Remove(kind); // recovered: the next failure is news again
            }

            // The answer may carry history requests. Home only ever sends, so this is the only
            // way one reaches home. A push that is itself part of an answer does not answer
            // again: the site lists the request until it is filled, so answering inside an answer
            // would start the same request over, inside itself.
            var answer = await ReadResponseAsync(response, cancellation);
            lock (_gate)
            {
                _siteAcceptsBackfill = answer.AcceptsBackfill;
                _siteAcceptsLink = answer.AcceptsLink;
                _siteLinkViewer = answer.LinkViewerActive;
                _siteAcceptsDevice = answer.AcceptsDevice;
                _siteAcceptsHealth = answer.AcceptsHealth;
                _siteAcceptsAlerts = answer.AcceptsAlerts;
                _siteDeviceViewers = [.. (answer.DeviceViewers ?? []).Take(DeviceDetailLimits.MaxDevicesPerPush)];
            }
            // Rule changes asked for on the website: off, on, snoozed.
            if (_alerts is { } alertEngine)
                foreach (var change in (answer.AlertRuleChanges ?? []).Take(AlertRules.All.Count * 2))
                    alertEngine.Apply(change, DateTimeOffset.UtcNow);
            if (answerRequests)
                foreach (var request in answer.HistoryRequests) await AnswerHistoryAsync(request, url, privateKeyPem, cancellation);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            NoteFailure(kind, $"{kind}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Reads the history requests out of a push's answer. An answer with no body, or one that is
    /// not the expected shape, is not an error: the push was accepted, and a missing request just
    /// means the site has nothing to ask for right now.
    /// </summary>
    private static async Task<PushResponse> ReadResponseAsync(
        HttpResponseMessage response, CancellationToken cancellation)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<PushResponse>(PushPayloadJson.Options, cancellation)
                ?? new PushResponse();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or ArgumentException)
        {
            return new PushResponse();
        }
    }

    /// <summary>Whether the site's last answer said it takes backfill batches.</summary>
    private bool _siteAcceptsBackfill;

    /// <summary>Whether the site's last answer said it takes radio link pushes.</summary>
    private bool _siteAcceptsLink;

    /// <summary>The radio link's newest reading of each end, address-free. Null when there is
    /// nothing to send.</summary>
    internal LinkPush? BuildLink(IReadOnlyList<RadioSample>? from = null)
    {
        var latest = from ?? _store.LatestRadioSamples();
        if (latest.Count == 0) return null;
        return new LinkPush
        {
            Ends = [.. latest.Select(s => new LinkEnd
            {
                Radio = s.Radio, End = s.End, T = s.T, Source = s.Source,
                SignalDbm = s.SignalDbm, NoiseDbm = s.NoiseDbm, LinkScore = s.LinkScore,
                CapacityKbps = s.CapacityKbps, RxKbps = s.RxKbps, TxKbps = s.TxKbps,
                TxRate = s.TxRate, RxRate = s.RxRate, FrequencyMhz = s.FrequencyMhz,
                ChannelMhz = s.ChannelMhz, DistanceM = s.DistanceM, UptimeS = s.UptimeS, EthMbps = s.EthMbps,
            })],
            // The radios' details for the PTP Link cards, never with a MAC.
            Info = _radios is { } radios
                ? [.. RadioPoller.Radios.Select(radios.InfoOf).OfType<RadioInfo>().Select(i => i.WithoutMacs())]
                : [],
        };
    }

    /// <summary>
    /// Uploads one requested range, in answer to the request the site filed. The range comes from
    /// the local database; nothing is invented to fill a gap, and a range with no rows in it is
    /// answered with empty windows rather than skipped, so the site's request is closed either way.
    /// </summary>
    private async Task AnswerHistoryAsync(HistoryRequest request, string url, string privateKeyPem,
        CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(request.Id) || request.To <= request.From) return;
        if (_store.HistoryAnswered(request.Id)) return; // already answered: never upload it twice

        // One answer at a time; a request that arrives while one is running waits for the next
        // push's answer (the site lists it until it is filled) rather than queueing here.
        if (!await _answering.WaitAsync(0, cancellation)) return;
        try
        {
            bool batches;
            lock (_gate) batches = _siteAcceptsBackfill;
            if (batches)
            {
                // Hourly windows, up to two days to a push: thirty days is fifteen pushes or more.
                // A busy network's two days can be larger than the site takes in one push, so a
                // chunk is split in half until its envelope fits. The last push says so; the site
                // fills the request only then.
                var windows = RollupWindowsFor(request.From, request.To, PushKinds.BackfillWindowSeconds);
                var chunks = windows.Chunk(PushKinds.BackfillWindowsPerPush).ToList();
                for (var i = 0; i < chunks.Count; i++)
                {
                    var rollups = chunks[i].Select(w => BuildRollup(w.End, w.Start, source: PushKinds.History)).ToList();
                    var parts = FitBySize(rollups, part => EnvelopeBytes(PushPayloadJson.Write(
                        new BackfillPush { RequestId = request.Id, Rollups = [.. part] })), PushKinds.BackfillTargetBytes);
                    for (var j = 0; j < parts.Count; j++)
                    {
                        var batch = new BackfillPush
                        {
                            RequestId = request.Id,
                            Rollups = [.. parts[j]],
                            Final = i == chunks.Count - 1 && j == parts.Count - 1,
                        };
                        if (!await SendAsync(PushKinds.Backfill, PushPayloadJson.Write(batch), url, privateKeyPem,
                                cancellation, answerRequests: false)) return;
                    }
                }
            }
            else
            {
                foreach (var window in RollupWindowsFor(request.From, request.To))
                {
                    var rollup = PushPayloadJson.Write(BuildRollup(window.End, window.Start, source: PushKinds.History));
                    if (!await SendAsync(PushKinds.History, rollup, url, privateKeyPem, cancellation,
                            answerRequests: false)) return;
                }
            }

            _store.MarkHistoryAnswered(request.Id, request.From, request.To);
        }
        finally { _answering.Release(); }
    }

    /// <summary>Splits <paramref name="items"/> in halves until each part's size is at most
    /// <paramref name="maxBytes"/>, keeping their order. A single item is a part whatever its size.</summary>
    internal static List<IReadOnlyList<T>> FitBySize<T>(IReadOnlyList<T> items, Func<IReadOnlyList<T>, int> size, int maxBytes)
    {
        var parts = new List<IReadOnlyList<T>>();
        void Fit(IReadOnlyList<T> part)
        {
            if (part.Count <= 1 || size(part) <= maxBytes) { if (part.Count > 0) parts.Add(part); return; }
            var half = part.Count / 2;
            Fit([.. part.Take(half)]);
            Fit([.. part.Skip(half)]);
        }
        Fit(items);
        return parts;
    }

    /// <summary>About how many bytes a payload is on the wire: the envelope carries it as an
    /// escaped JSON string, plus the envelope's own fields and signature.</summary>
    internal static int EnvelopeBytes(string payloadJson) =>
        JsonSerializer.SerializeToUtf8Bytes(payloadJson, PushEnvelope.Json).Length + 1024;

    /// <summary>
    /// Splits a requested range into five-minute windows on the same boundaries the periodic
    /// rollups use, so the site's history is one continuous series whatever asked for it.
    /// </summary>
    internal static IReadOnlyList<(DateTimeOffset Start, DateTimeOffset End)> RollupWindowsFor(
        DateTimeOffset from, DateTimeOffset to, int stepSeconds = PushKinds.RollupWindowSeconds)
    {
        var windows = new List<(DateTimeOffset, DateTimeOffset)>();
        var start = DateTimeOffset.FromUnixTimeSeconds(from.ToUnixTimeSeconds() / stepSeconds * stepSeconds);
        for (var cursor = start; cursor < to; cursor = cursor.AddSeconds(stepSeconds))
        {
            var end = cursor.AddSeconds(stepSeconds);
            if (end > to) end = to;
            windows.Add((cursor, end));
        }
        return windows;
    }

    /// <summary>
    /// Where a push failure is reported beyond the health page. The service points it at its
    /// logger, so a refused push reaches the Windows event log (the console does not, when it runs
    /// as a service). Null in tests that do not care.
    /// </summary>
    public Action<string>? OnWarning { get; set; }

    /// <summary>How often the same failure is warned about again while it persists.</summary>
    internal static readonly TimeSpan RepeatWarningAfter = TimeSpan.FromMinutes(15);
    private readonly Dictionary<string, (string Message, DateTimeOffset At)> _warned = [];

    /// <summary>Warns once when a kind starts failing or its failure changes, then at most every
    /// <see cref="RepeatWarningAfter"/> while it persists - a site down for an hour is four
    /// lines, not a hundred and twenty.</summary>
    private void Warn(string kind, string message)
    {
        var now = DateTimeOffset.UtcNow;
        bool say;
        lock (_gate)
        {
            say = !_warned.TryGetValue(kind, out var last) || last.Message != message || now - last.At >= RepeatWarningAfter;
            if (say) _warned[kind] = (message, now);
        }
        if (say) OnWarning?.Invoke($"Website push failed: {message}");
    }

    /// <summary>The first pause after a site refuses a push kind with a 4xx; each refusal in a row
    /// doubles it, up to <see cref="RefusedPauseCeiling"/>.</summary>
    internal static readonly TimeSpan RefusedPauseFloor = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan RefusedPauseCeiling = TimeSpan.FromHours(1);
    private readonly Dictionary<string, (DateTimeOffset Until, TimeSpan Length)> _paused = [];

    /// <summary>Snapshots and rollups are the heartbeat and the history: they keep the loop's own
    /// backoff. Every other kind pauses on a 4xx.</summary>
    private static bool Pausable(string kind) => kind is not (PushKinds.Snapshot or PushKinds.Rollup);

    private TimeSpan Pause(string kind)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            var length = _paused.TryGetValue(kind, out var last)
                ? TimeSpan.FromSeconds(Math.Min(RefusedPauseCeiling.TotalSeconds, last.Length.TotalSeconds * 2))
                : RefusedPauseFloor;
            _paused[kind] = (now + length, length);
            return length;
        }
    }

    /// <summary>When a refused kind may be sent again, or null when it is not paused.</summary>
    internal DateTimeOffset? PausedUntil(string kind)
    {
        lock (_gate)
            return _paused.TryGetValue(kind, out var p) && p.Until > DateTimeOffset.UtcNow ? p.Until : null;
    }

    private void NoteFailure(string message) => NoteFailure("tick", message);

    private void NoteFailure(string kind, string message)
    {
        Warn(kind, message);
        lock (_gate)
        {
            _failed++;
            _lastError = message;
            // Exponential, capped: a site that is down for an hour is not hammered every 30 seconds.
            _backoff = _backoff >= RetryCeiling ? RetryCeiling : TimeSpan.FromSeconds(Math.Min(
                RetryCeiling.TotalSeconds, Math.Max(RetryFloor.TotalSeconds, _backoff.TotalSeconds * 2)));
        }
    }

    // ---------------------------------------------------------------- payload building

    /// <summary>The snapshot payload: the picture of the network right now. Same query shapes as
    /// the dashboard's stats, so the site's numbers match the page's - and the same rule: no IPs,
    /// no MACs. Devices are named; remote hosts are companies and countries. The window is the
    /// last <paramref name="windowSeconds"/> seconds; the publisher's own ticks use the 30-second
    /// constant, and the parameter exists so a test can widen it past the demo's minute buckets.</summary>
    internal SnapshotPush BuildSnapshot(DateTimeOffset now, int windowSeconds = PushKinds.SnapshotWindowSeconds)
    {
        var state = _poller.Last;
        // Traffic is stored in one-minute rows stamped with the minute's start. A 30-second window
        // missed the current minute for half of every minute and every earlier one always, so the
        // snapshot's companies, map points and traffic rows were empty much of the time - the
        // site's map had nothing to draw. The window reaches back to the start of the previous
        // minute: never shorter than asked, never empty while traffic flows.
        var nowSeconds = now.ToUnixTimeSeconds();
        var since = Math.Min(nowSeconds - windowSeconds, nowSeconds / 60 * 60 - 60);
        windowSeconds = (int)(nowSeconds - since);
        var (up, down, flows, devices, remotes) = Totals(since);
        var (upBps, downBps) = _ingest.Live.BytesPerSecondByDirection;

        return new SnapshotPush
        {
            TakenAt = now,
            WindowSeconds = windowSeconds,
            // For the hosted map's home point. Null when unset, and the site falls back to its own.
            Home = DashboardConfig.HomeOf(_store),
            Router = _store.GetSetting(SettingsStore.RouterKey) ?? "none",
            Totals = new SnapshotTotals
            {
                UpBytes = up, DownBytes = down, Flows = flows,
                Devices = devices, Remotes = remotes, Blocked = BlockedIn(since),
            },
            Router_ = new SnapshotRouter
            {
                Ok = state.Ok,
                Error = state.Error,
                Wan = [.. state.Wan.Select(w => new SnapshotWan
                {
                    Id = w.Id, Name = w.Name, Status = w.Status, Led = w.Led,
                    // The WAN's own address is public and already on the page; it is not a LAN
                    // address, so it crosses.
                    Ip = w.Ip,
                    DownKbps = w.DownKbps,
                    UpKbps = w.UpKbps,
                    Type = w.Type,
                    Uptime = w.Uptime,
                })],
                // The Total card's own number: the sum of the WAN rates when the router gives
                // them, else the clients' live speeds - so the site and home show the same total.
                DownKbps = state.WanDownKbps,
                UpKbps = state.WanUpKbps,
            },
            Devices = SnapshotDeviceRows(since, state),
            Orgs = OrgRows(since),
            Points = PointRows(since),
            Timeline = TimelineRows(since),
            Services = ServiceRows(since),
            Remotes = RemoteRows(since),
            LiveUpBps = Math.Round(upBps),
            LiveDownBps = Math.Round(downBps),
            RouterOk = state.Ok,
            RouterError = state.Error,
        };
    }

    /// <summary>One five-minute rollup. <paramref name="end"/> is the window's end and
    /// <paramref name="start"/> its start; the periodic rollup passes the last five minutes, a
    /// history answer passes one window of a requested range.</summary>
    internal RollupPush BuildRollup(DateTimeOffset end, DateTimeOffset? start = null, string source = PushKinds.Rollup)
    {
        var windowStart = start ?? end.AddSeconds(-PushKinds.RollupWindowSeconds);
        var since = windowStart.ToUnixTimeSeconds();
        var until = end.ToUnixTimeSeconds();
        var (up, down, flows, devices, remotes) = Totals(since, until);

        return new RollupPush
        {
            WindowStart = windowStart,
            // The window's real length: five minutes for the periodic rollup, an hour for a
            // backfill window, less for the last window of a range that ends mid-window.
            WindowSeconds = (int)Math.Max(1, (end - windowStart).TotalSeconds),
            Totals = new SnapshotTotals
            {
                UpBytes = up, DownBytes = down, Flows = flows,
                Devices = devices, Remotes = remotes, Blocked = BlockedIn(since, until),
            },
            Devices = DeviceRows(since, until, online: null),
            Orgs = OrgRows(since, until),
            Points = PointRows(since, until),
            Services = ServiceRows(since, until),
            Remotes = RemoteRows(since, until),
            Source = source,
        };
    }

    /// <summary>
    /// The addresses push: one row per device in the inventory, keyed by its device_key, with the
    /// IP the device holds now and its MAC. This is the only payload that carries addresses - the
    /// design says home sends the site everything a remote viewer needs - and the site reads the
    /// rows it stores only through its admin-only reveal endpoint, one value per call.
    ///
    /// The key is what ties an address row to a device row on the site: the snapshot and rollup
    /// device rows carry the same key, so the page can ask for one device's address by key
    /// without ever carrying the MAC itself. The key is stable across restarts (same secret,
    /// same MAC) and changes with the install's secret. The IP is the one with the most recent
    /// sighting, so a device that moved address shows where it is now. A device with no IP yet
    /// has no row to send: there is nothing to reveal.
    /// </summary>
    internal AddressesPush BuildAddresses()
    {
        // The MAC and IP are read out first, then the keys are derived: DeviceKeys.For reads the
        // secret from the store, and the store disposes the previous reader when a new query
        // opens - deriving inside this read would close this reader mid-loop.
        // One row per device: its newest IP. A device the router lists with several IPs in one
        // poll has them all at the same last_seen; the tie is broken by the IP itself, so the
        // pick is stable from push to push. (Two rows for one device_key made the site's unique
        // key refuse the whole push - every push, since the tie never goes away.)
        var rows = _store.Query("""
            SELECT d.mac,
                   (SELECT i.ip FROM device_ips i WHERE i.mac = d.mac
                    ORDER BY i.last_seen DESC, i.ip LIMIT 1) ip
            FROM devices d
            ORDER BY d.last_seen DESC;
            """, r =>
            {
                var rows = new List<(string Mac, string Ip)>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                while (r.Read())
                {
                    if (r.IsDBNull(1)) continue;
                    var key = r.GetString(0);
                    // A legacy stand-in is keyed by an IP, and some IPs (12 digits once the dots
                    // go) would pass as a MAC: it is not a device the site can key on.
                    if (Store.IsLegacyDeviceKey(key)) continue;
                    var mac = DeviceInventory.NormalizeMac(key);
                    if (mac is null || !seen.Add(mac)) continue; // not six byte pairs, or already sent
                    rows.Add((mac, r.GetString(1)));
                }
                return rows;
            });
        return new AddressesPush
        {
            Devices = [.. rows.Select(r => new PushAddress
            {
                DeviceKey = DeviceKeys.For(_store, r.Mac),
                Ip = r.Ip,
                Mac = r.Mac,
            })],
        };
    }

    /// <summary>True when two address lists carry the same rows in the same order. Order matters
    /// because the list is compared against what was last sent: a reordered list is a change, and
    /// sending it again is harmless.</summary>
    private static bool AddressesEqual(List<PushAddress> a, IReadOnlyList<PushAddress> b) =>
        a.Count == b.Count && !a.Where((x, i) =>
            x.DeviceKey != b[i].DeviceKey || x.Ip != b[i].Ip || x.Mac != b[i].Mac).Any();

    /// <summary>Drains the event store into a bounded batch. The cap is the honest part: a burst
    /// beyond it is dropped and counted, and the payload says so rather than pretending.</summary>
    internal IReadOnlyList<SnapshotEvent> TakeEvents(out int dropped)
    {
        dropped = 0;

        // Read the ids and the rows in one pass, keeping the ids so the delete below removes
        // exactly what was sent. The rows are mapped to the wire shape (addresses dropped) inside
        // the read; the id rides along next to each mapped row.
        //
        // The mapping is deferred until the rows are in hand: ToSnapshotEvent looks the destination
        // up in the remotes cache, which runs its own query, and the store closes the previous
        // reader when a new one opens. Mapping inside this read would close this reader mid-loop.
        var rows = _store.Query("""
            SELECT id, t, kind, severity, action, direction, conn, src, dst, proto, spt, dpt, message
            FROM events ORDER BY id LIMIT @limit;
            """, r =>
            {
                var rows = new List<SyslogEntry>();
                var ids = new List<long>();
                while (r.Read())
                {
                    ids.Add(r.GetInt64(0));
                    rows.Add(new SyslogEntry
                    {
                        Kind = r.GetString(2),
                        ReceivedAt = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(1)),
                        Severity = r.IsDBNull(3) ? null : r.GetInt32(3),
                        Action = r.IsDBNull(4) ? null : r.GetString(4),
                        Direction = r.IsDBNull(5) ? null : r.GetString(5),
                        Conn = r.IsDBNull(6) ? null : r.GetString(6),
                        Src = r.IsDBNull(7) ? null : r.GetString(7),
                        Dst = r.IsDBNull(8) ? null : r.GetString(8),
                        Proto = r.IsDBNull(9) ? null : r.GetString(9),
                        Spt = r.IsDBNull(10) ? null : r.GetInt32(10),
                        Dpt = r.IsDBNull(11) ? null : r.GetInt32(11),
                        Message = r.IsDBNull(12) ? null : r.GetString(12),
                    });
                }
                return (Ids: ids, Rows: rows);
            }, ("@limit", MaxEventsPerPush));

        if (rows.Rows.Count == 0) return [];

        // Delete exactly the ids that were read, so a row written between the read and the delete
        // is not lost. Anything over the cap stays in the table for the next batch, and the count
        // of what is left over the cap is what the payload reports as dropped.
        var ids = string.Join(',', rows.Ids);
        _store.Execute($"DELETE FROM events WHERE id IN ({ids});");
        // A fresh query: the reader above is closed once the read is done, and a closed reader
        // cannot be read again.
        var remaining = _store.Query(
            "SELECT COUNT(*) FROM events;", r => { r.Read(); return (int)r.GetInt64(0); });
        dropped = Math.Max(0, remaining - (MaxEventsPerPush - rows.Rows.Count));

        // Mapping happens after the read is closed: ToSnapshotEvent runs its own query for the
        // destination's country and company.
        return [.. rows.Rows.Select(ToSnapshotEvent)];
    }

    /// <summary>
    /// One event row without its addresses. The source and destination stay home: what crosses is
    /// the country, the company and the message. The destination is looked up in the remotes cache
    /// - the same cache the map queries use - and only the country and company come back out.
    /// </summary>
    internal SnapshotEvent ToSnapshotEvent(SyslogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        string? country = null, org = null;
        if (!string.IsNullOrWhiteSpace(entry.Dst) && SyslogParser.IsPublic(entry.Dst))
        {
            // The address is used here and then dropped: only the country and the company leave.
            var geo = GeoFor(entry.Dst);
            country = geo.Cc;
            org = geo.Org;
        }

        return new SnapshotEvent
        {
            When = entry.ReceivedAt,
            Kind = entry.Kind,
            Severity = entry.Severity,
            Action = entry.Action,
            Direction = entry.Direction,
            Conn = entry.Conn,
            Proto = ProtoNumber(entry.Proto),
            Spt = entry.Spt,
            Dpt = entry.Dpt,
            Country = country,
            Org = org,
            Message = entry.Message ?? FirewallLine(entry),
        };
    }

    /// <summary>A firewall line, rebuilt from the fields that are safe to send. The addresses are
    /// left out on purpose: the site is told what was denied and where it went, not who.</summary>
    private static string? FirewallLine(SyslogEntry entry)
    {
        if (entry.Kind != "fw") return null;
        var parts = new List<string> { entry.Action ?? "Logged" };
        if (!string.IsNullOrWhiteSpace(entry.Conn)) parts.Add($"CONN={entry.Conn}");
        if (!string.IsNullOrWhiteSpace(entry.Direction)) parts.Add($"DIR={entry.Direction}");
        if (!string.IsNullOrWhiteSpace(entry.Proto)) parts.Add($"PROTO={entry.Proto}");
        if (entry.Dpt is > 0) parts.Add($"DPT={entry.Dpt}");
        if (entry.Spt is > 0) parts.Add($"SPT={entry.Spt}");
        return string.Join(' ', parts);
    }

    private static int? ProtoNumber(string? proto) => proto?.ToUpperInvariant() switch
    {
        "TCP" => 6,
        "UDP" => 17,
        "ICMP" => 1,
        _ => null,
    };

    /// <summary>The geolocation of a remote address, straight from the remotes cache. Never
    /// throws and never returns the address: the caller keeps the country and the company only.</summary>
    private GeoLocation GeoFor(string ip) =>
        _store.Query("SELECT cc, org FROM remotes WHERE ip=@ip;", r =>
            r.Read() ? new GeoLocation { Ip = ip, Cc = r.IsDBNull(0) ? null : r.GetString(0),
                                          Org = r.IsDBNull(1) ? null : r.GetString(1) }
                     : GeoLocation.Empty, ("@ip", ip));

    // ---------------------------------------------------------------- queries

    /// <summary>The traffic source, same shape as the dashboard's: minute rows plus hourly
    /// rollups, both inside one window. Minute rows are never deleted; the rollup folds them into
    /// traffic_h and marks them folded, so the union never double-counts.</summary>
    private const string TrafficSource =
        "(SELECT t, lan, remote, proto, rport, up, down, flows FROM traffic WHERE t >= @since AND t < @until " +
        "UNION ALL SELECT t, lan, remote, proto, rport, up, down, flows FROM traffic_h WHERE t >= @since AND t < @until) x";

    private static (string Name, object? Value)[] Window(long since, long? until = null) =>
        [("@since", since), ("@until", until ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds())];

    private (long Up, long Down, long Flows, int Devices, int Remotes) Totals(long since, long? until = null) =>
        _store.Query("SELECT COALESCE(SUM(up),0), COALESCE(SUM(down),0), COALESCE(SUM(flows),0), " +
            "COUNT(DISTINCT lan), COUNT(DISTINCT remote) FROM " + TrafficSource, r =>
            {
                r.Read();
                return (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt32(3), r.GetInt32(4));
            }, Window(since, until));

    private int BlockedIn(long since, long? until = null) =>
        _store.Query("SELECT COUNT(*) FROM events WHERE t >= @since AND t < @until AND action='Denied';",
            r => { r.Read(); return (int)r.GetInt64(0); }, Window(since, until));

    /// <summary>Per-device rows, named and keyed. The IP is used to look up the name and the MAC -
    /// both are dropped afterwards; what crosses is the name, the numbers, and the device_key, the
    /// opaque per-install key the site's reveal endpoint looks an address up by. A device with no
    /// name is not sent at all: an unnamed row would be an address by omission.</summary>
    /// <summary>
    /// The snapshot's device rows: who is online now, and who moved traffic in the window. Every
    /// client on the router's active list is a row with <c>online = true</c> - that list is what
    /// "Devices online" counts, on the site as at home - whether or not it moved traffic in the
    /// last 30 seconds. A client with no name the guard trusts is sent under its vendor, or as
    /// "Unnamed device": a label, never an address. Traffic rows for devices not on the list are
    /// sent as before, with <c>online = false</c>.
    /// </summary>
    private IReadOnlyList<PushDevice> SnapshotDeviceRows(long since, RouterState state)
    {
        // The inventory's vendor and tags ride on every snapshot row, keyed the same way, so the
        // site's Devices tab shows what home's does. Neither is an address.
        // So does the inventory's first sighting: the site cannot work it out on its own.
        var known = new Dictionary<string, (string? Vendor, string[] Tags, long FirstSeen)>(StringComparer.Ordinal);
        var vendors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in _store.Devices())
        {
            if (RealMac(d.Mac) is not { } realMac) continue;
            var vendor = string.IsNullOrWhiteSpace(d.Vendor) ? null : d.Vendor.Trim();
            if (vendor is not null) vendors[realMac] = vendor;
            known.TryAdd(DeviceKeys.For(_store, realMac), (vendor, [.. Store.ParseTags(d.Tags)], d.FirstSeen.ToUnixTimeSeconds()));
        }
        PushDevice Describe(PushDevice row) => known.TryGetValue(row.DeviceKey, out var k)
            ? row with { Vendor = k.Vendor, Tags = k.Tags.Length > 0 ? k.Tags : null, FirstSeen = k.FirstSeen }
            : row;

        var traffic = DeviceRows(since, online: false).Select(Describe).ToList();
        if (!state.Ok) return traffic;

        var trafficByKey = traffic
            .Where(d => d.DeviceKey.Length > 0)
            .GroupBy(d => d.DeviceKey)
            .ToDictionary(g => g.Key, g => g.First());
        var online = new List<PushDevice>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var client in state.Clients)
        {
            var mac = DeviceInventory.NormalizeMac(client.Mac);
            if (mac is null) continue;
            var key = DeviceKeys.For(_store, mac);
            if (!seen.Add(key)) continue;
            var name = (trafficByKey.TryGetValue(key, out var moved) ? moved.Name : null)
                ?? _inventory.NameOf(client.Ip)
                ?? (vendors.TryGetValue(mac, out var vendor) ? vendor : null)
                ?? "Unnamed device";
            online.Add(Describe(new PushDevice
            {
                DeviceKey = key,
                Name = name.Trim(),
                UpBytes = moved?.UpBytes ?? 0,
                DownBytes = moved?.DownBytes ?? 0,
                Flows = moved?.Flows ?? 0,
                Remotes = moved?.Remotes ?? 0,
                Online = true,
                // The router reports kbps; the page reads bits per second. Whole bits: a float
                // tail ("10700.000000000002") is noise, and a long digit run reads like a MAC to
                // anything scanning the payload for one.
                RateBps = Math.Round((client.DownKbps + client.UpKbps) * 1000),
                ConnType = string.IsNullOrWhiteSpace(client.Type) ? null : client.Type,
            }));
        }
        return [.. online, .. traffic.Where(d => !seen.Contains(d.DeviceKey))];
    }

    /// <summary>The device's MAC when it is a real one; null for a legacy stand-in (keyed by an
    /// IP) or anything else DeviceKeys cannot key - which would throw and fail the whole push.</summary>
    private static string? RealMac(string? key) =>
        key is null || Store.IsLegacyDeviceKey(key) || DeviceInventory.NormalizeMac(key) is null ? null : key;

    private IReadOnlyList<PushDevice> DeviceRows(long since, long? until = null, bool? online = null)
    {
        var rows = _store.Query("SELECT lan, SUM(up) up, SUM(down) down, SUM(flows) flows, " +
            "COUNT(DISTINCT remote) remotes FROM " + TrafficSource +
            " GROUP BY lan ORDER BY SUM(up) + SUM(down) DESC LIMIT @limit", r =>
            {
                var rows = new List<(string Lan, long Up, long Down, long Flows, int Remotes)>();
                while (r.Read())
                    rows.Add((r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt32(3), r.GetInt32(4)));
                return rows;
            }, [.. Window(since, until), ("@limit", MaxDevicesPerPush)]);

        // Names and keys are resolved after the reader is closed: NameOf and DeviceForIp run their
        // own queries, and the store disposes the previous reader when a new one opens.
        return [.. rows
            .Select(d => (Row: d, Name: _inventory.NameOf(d.Lan), Mac: RealMac(_store.DeviceForIp(d.Lan))))
            .Where(d => !string.IsNullOrWhiteSpace(d.Name))
            .Select(d => new PushDevice
            {
                DeviceKey = d.Mac is null ? "" : DeviceKeys.For(_store, d.Mac),
                Name = d.Name!.Trim(),
                UpBytes = d.Row.Up,
                DownBytes = d.Row.Down,
                Flows = d.Row.Flows,
                Remotes = d.Row.Remotes,
                Online = online,
            })];
    }

    private IReadOnlyList<SnapshotOrg> OrgRows(long since, long? until = null) =>
        _store.Query("SELECT COALESCE(r.org,'Unknown') org, " +
            "CASE WHEN COUNT(DISTINCT r.cc) = 1 THEN MAX(r.cc) END cc, " +
            "SUM(x.up) up, SUM(x.down) down, SUM(x.flows) flows, COUNT(DISTINCT x.remote) remotes, " +
            "MAX(r.asn) asn, CASE WHEN COUNT(DISTINCT r.cc) = 1 THEN MAX(r.country) END country " +
            "FROM " + TrafficSource + " LEFT JOIN remotes r ON r.ip = x.remote " +
            "GROUP BY COALESCE(r.org,'Unknown') ORDER BY SUM(x.up) + SUM(x.down) DESC LIMIT @limit", r =>
            {
                var rows = new List<SnapshotOrg>();
                while (r.Read())
                {
                    rows.Add(new SnapshotOrg
                    {
                        Org = r.GetString(0),
                        Country = r.IsDBNull(1) ? null : r.GetString(1),
                        UpBytes = r.GetInt64(2),
                        DownBytes = r.GetInt64(3),
                        Flows = r.GetInt64(4),
                        Remotes = r.GetInt32(5),
                        Asn = r.IsDBNull(6) ? null : r.GetInt64(6),
                        CountryName = r.IsDBNull(7) ? null : r.GetString(7),
                    });
                }
                return rows;
            }, [.. Window(since, until), ("@limit", MaxOrgsPerPush)]);

    /// <summary>Map points, rounded to one decimal place. A pin at full precision is an address;
    /// a rounded one is a city.</summary>
    private IReadOnlyList<SnapshotPoint> PointRows(long since, long? until = null) =>
        _store.Query("SELECT ROUND(r.lat,1) lat, ROUND(r.lon,1) lon, MAX(r.cc) cc, MAX(r.city) city, " +
            "MAX(r.org) org, SUM(x.up) up, SUM(x.down) down, COUNT(DISTINCT x.remote) remotes, MAX(r.country) country " +
            "FROM " + TrafficSource + " INNER JOIN remotes r ON r.ip = x.remote " +
            "WHERE r.lat IS NOT NULL AND r.lon IS NOT NULL " +
            "GROUP BY ROUND(r.lat,1), ROUND(r.lon,1) ORDER BY SUM(x.up) + SUM(x.down) DESC LIMIT @limit", r =>
            {
                var rows = new List<SnapshotPoint>();
                while (r.Read())
                {
                    rows.Add(new SnapshotPoint
                    {
                        Lat = r.GetDouble(0),
                        Lon = r.GetDouble(1),
                        Country = r.IsDBNull(2) ? null : r.GetString(2),
                        City = r.IsDBNull(3) ? null : r.GetString(3),
                        Org = r.IsDBNull(4) ? null : r.GetString(4),
                        UpBytes = r.GetInt64(5),
                        DownBytes = r.GetInt64(6),
                        Remotes = r.GetInt32(7),
                        CountryName = r.IsDBNull(8) ? null : r.GetString(8),
                    });
                }
                return rows;
            }, [.. Window(since, until), ("@limit", MaxPointsPerPush)]);

    /// <summary>Traffic by protocol and port, named the way the dashboard names it.</summary>
    private IReadOnlyList<PushService> ServiceRows(long since, long? until = null) =>
        _store.Query("SELECT proto, rport, SUM(up) up, SUM(down) down, SUM(flows) flows, COUNT(DISTINCT lan) devices " +
            "FROM " + TrafficSource + " GROUP BY proto, rport ORDER BY SUM(up) + SUM(down) DESC LIMIT @limit", r =>
            {
                var rows = new List<PushService>();
                while (r.Read())
                {
                    var proto = r.GetInt32(0);
                    var port = r.GetInt32(1);
                    rows.Add(new PushService
                    {
                        Proto = proto, Rport = port,
                        Service = ServiceNames.Name(proto, port), ProtoName = ServiceNames.ProtocolName(proto),
                        UpBytes = r.GetInt64(2), DownBytes = r.GetInt64(3), Flows = r.GetInt64(4), Devices = r.GetInt32(5),
                    });
                }
                return rows;
            }, [.. Window(since, until), ("@limit", MaxServicesPerPush)]);

    /// <summary>
    /// The busiest remote hosts: company, place, ports - and an opaque key in place of the address.
    /// The address is read for the join and the key, then dropped; it never reaches the payload.
    /// </summary>
    private IReadOnlyList<PushRemote> RemoteRows(long since, long? until = null)
    {
        var rows = _store.Query("SELECT x.remote, MAX(r.org) org, MAX(r.cc) cc, MAX(r.city) city, MAX(r.country) country, " +
            "SUM(x.up) up, SUM(x.down) down, MAX(x.t) last, GROUP_CONCAT(DISTINCT x.rport) ports " +
            "FROM " + TrafficSource + " LEFT JOIN remotes r ON r.ip = x.remote " +
            "GROUP BY x.remote ORDER BY SUM(x.up) + SUM(x.down) DESC LIMIT @limit", r =>
            {
                var list = new List<(string Address, PushRemote Row)>();
                while (r.Read())
                {
                    var ports = (r.IsDBNull(8) ? "" : r.GetString(8))
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(p => int.TryParse(p, out var n) ? n : 0).Where(n => n > 0).Distinct().Take(6).ToList();
                    list.Add((r.GetString(0), new PushRemote
                    {
                        RemoteKey = "",
                        Org = r.IsDBNull(1) ? null : r.GetString(1),
                        Cc = r.IsDBNull(2) ? null : r.GetString(2),
                        City = r.IsDBNull(3) ? null : r.GetString(3),
                        CountryName = r.IsDBNull(4) ? null : r.GetString(4),
                        UpBytes = r.GetInt64(5), DownBytes = r.GetInt64(6),
                        Last = r.IsDBNull(7) ? null : r.GetInt64(7),
                        Ports = ports,
                    }));
                }
                return list;
            }, [.. Window(since, until), ("@limit", MaxRemotesPerPush)]);
        // Keys are derived after the reader closes: DeviceKeys reads the secret from the store.
        return [.. rows.Select(x => x.Row with { RemoteKey = DeviceKeys.ForRemote(_store, x.Address) })];
    }

    /// <summary>The traffic curve for the snapshot's window, in one-second buckets. The window is
    /// thirty seconds, so this is thirty points - the same shape the dashboard's timeline uses.</summary>
    private IReadOnlyList<SnapshotBucket> TimelineRows(long since) =>
        _store.Query("SELECT t, SUM(up) up, SUM(down) down FROM " + TrafficSource +
            " GROUP BY t ORDER BY t", r =>
            {
                var rows = new List<SnapshotBucket>();
                while (r.Read())
                    rows.Add(new SnapshotBucket
                    {
                        T = r.GetInt64(0), UpBytes = r.GetInt64(1), DownBytes = r.GetInt64(2),
                    });
                return rows;
            }, Window(since));

    public void Dispose()
    {
        _stop.Cancel();
        try { _loop.Wait(TimeSpan.FromSeconds(5)); } catch { /* shutting down */ }
        try { _linkLoop.Wait(TimeSpan.FromSeconds(5)); } catch { /* shutting down */ }
        try { _deviceLoop.Wait(TimeSpan.FromSeconds(5)); } catch { /* shutting down */ }
        _stop.Dispose();
        _http.Dispose();
    }
}