using HomeNetworkMonitor.Core;
using System.Text.Json;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Service;

/// <summary>
/// Polls the two link radios: every second while someone is looking at the link (the home Link
/// tab, or the site's while it says a viewer is there), every five seconds otherwise. SNMP comes
/// first when the radios' community is set - airMAX figures plus IF-MIB throughput, port speed and
/// uptime. airOS's status.cgi over HTTPS, with the read-only user, fills only what SNMP lacks
/// (capacity, the per-direction link score, the far end's port and uptime), at most once a
/// minute, and only when a login is set; it is the whole reading when SNMP is off or fails.
/// Every reading goes to a five-minute live buffer (the Live chart); one reading per radio every
/// <see cref="StoreEvery"/> lands in the store as two samples (this end and the far end). A radio
/// with no host is not polled at all. Errors never stop the loop; the health page shows them.
/// </summary>
public sealed class RadioPoller : IDisposable
{
    /// <summary>The poll interval while nobody is looking.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    /// <summary>The poll interval while the link is being watched.</summary>
    public static readonly TimeSpan ViewedInterval = TimeSpan.FromSeconds(1);

    /// <summary>How often a reading is stored: the 5-second readings, whatever the poll rate.</summary>
    public const int StoreEvery = 5;

    /// <summary>How often status.cgi is asked for the figures SNMP lacks.</summary>
    public static readonly TimeSpan ExtrasEvery = TimeSpan.FromSeconds(60);

    /// <summary>status.cgi figures older than this are not merged into an SNMP reading.</summary>
    public static readonly TimeSpan ExtrasFreshFor = TimeSpan.FromMinutes(3);

    /// <summary>How much the live buffer holds.</summary>
    public const int LiveSeconds = 300;
    public static readonly string[] Radios = ["a", "b"];

    private readonly Store _store;
    private readonly Func<string, string, string, CertificatePin, AirOsClient> _clientFactory;
    private readonly Func<string, string, CancellationToken, Task<IReadOnlyDictionary<string, long>>> _snmp;
    private readonly Dictionary<string, (string Signature, AirOsClient Client)> _clients = [];
    private readonly Dictionary<string, RadioStatus> _status = [];
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;
    private DateTimeOffset _viewedUntil;
    private readonly Dictionary<string, long> _lastStored = [];
    private readonly Dictionary<string, (DateTimeOffset At, long? In, long? Out)> _counters = [];
    private readonly Dictionary<string, (DateTimeOffset At, RadioSample Local, RadioSample? Remote)> _extras = [];
    private readonly Dictionary<string, DateTimeOffset> _extrasTried = [];
    private readonly Dictionary<(string Radio, string End), LinkedList<RadioSample>> _live = [];

    /// <summary>Someone is looking at the link: poll every second for the next
    /// <paramref name="seconds"/> seconds.</summary>
    public void MarkViewed(int seconds = 4)
    {
        var until = DateTimeOffset.UtcNow.AddSeconds(seconds);
        lock (_gate) if (until > _viewedUntil) _viewedUntil = until;
    }

    /// <summary>True while someone is looking at the link.</summary>
    public bool Viewed { get { lock (_gate) return DateTimeOffset.UtcNow < _viewedUntil; } }

    /// <summary>The live buffer's readings of one end since <paramref name="since"/>, oldest first.</summary>
    public IReadOnlyList<RadioSample> Live(string radio, string end, long since)
    {
        lock (_gate)
            return _live.TryGetValue((radio, end), out var list) ? [.. list.Where(s => s.T >= since)] : [];
    }

    /// <summary>The newest reading of each end, from the live buffer (fresher than the store
    /// while the link is watched).</summary>
    public IReadOnlyList<RadioSample> LatestLive()
    {
        lock (_gate)
            return [.. _live.Values.Where(l => l.Count > 0).Select(l => l.Last!.Value).OrderBy(s => s.Radio).ThenBy(s => s.End)];
    }

    public RadioPoller(Store store,
        Func<string, string, string, CertificatePin, AirOsClient>? clientFactory = null,
        Func<string, string, CancellationToken, Task<IReadOnlyDictionary<string, long>>>? snmp = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _clientFactory = clientFactory ?? ((host, user, password, pin) => new AirOsClient(host, user, password, pin));
        _snmp = snmp ?? AirMaxSnmp.ReadAsync;
    }

    public void Start() => _loop ??= Task.Run(() => LoopAsync(_stop.Token));

    private Func<string, long, (RadioSample Local, RadioSample? Remote)>? _fake;

    /// <summary>Demo mode: both radios read from the generator instead of the network.</summary>
    public void UseFake(Func<string, long, (RadioSample Local, RadioSample? Remote)> fake) => _fake = fake;

    private Func<string, long, RadioInfo>? _fakeInfo;
    private readonly Dictionary<string, RadioInfo> _info = [];

    /// <summary>Demo mode: the radios' details (model, firmware, ...) from the generator too.</summary>
    public void UseFakeInfo(Func<string, long, RadioInfo> info) => _fakeInfo = info;

    private void KeepInfo(RadioInfo info) { lock (_gate) _info[info.Radio] = info; }

    /// <summary>A radio's latest details from status.cgi (model, firmware, modes, CPU, bytes, MACs),
    /// or null when it has not answered one yet - with SNMP alone, status.cgi is read at most once
    /// a minute, and only with a login.</summary>
    public RadioInfo? InfoOf(string radio) { lock (_gate) return _info.TryGetValue(radio, out var i) ? i : null; }

    /// <summary>A radio's last poll, for the health page and the link tab.</summary>
    public sealed record RadioStatus(bool Configured, bool Ok, string? Source, string? Error,
        bool CertificateChanged, DateTimeOffset? LastOk);

    public RadioStatus StatusOf(string radio)
    {
        lock (_gate)
            return _status.TryGetValue(radio, out var s) ? s
                : new RadioStatus(_fake is not null || Host(radio).Length > 0, false, null, null, false, null);
    }

    private string Host(string radio) =>
        (_store.GetSetting(radio == "a" ? SettingsStore.RadioAHostKey : SettingsStore.RadioBHostKey) ?? "").Trim();

    /// <summary>Reads the settings again: the "trust again" switch clears the pins (and turns
    /// itself off); a changed host or login rebuilds that radio's client.</summary>
    public void ApplySettings()
    {
        if (_store.GetSetting(SettingsStore.RadioRepinKey) == "1")
        {
            foreach (var radio in Radios) _store.SetSetting(SettingsStore.RadioPinKey(radio), "");
            _store.SetSetting(SettingsStore.RadioRepinKey, "0");
            lock (_gate)
            {
                foreach (var (_, c) in _clients.Values) c.Dispose();
                _clients.Clear();
            }
        }
    }

    private async Task LoopAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            var started = DateTimeOffset.UtcNow;
            try { await PollOnceAsync(started, cancellation); }
            catch (OperationCanceledException) { break; }
            catch { /* never kills the loop; each radio's error is in its status */ }
            // Wait out the interval a second at a time, so a viewer arriving mid-wait is served
            // within a second rather than at the end of the slow interval.
            try
            {
                while (!cancellation.IsCancellationRequested)
                {
                    var due = started + (Viewed ? ViewedInterval : Interval);
                    var left = due - DateTimeOffset.UtcNow;
                    if (left <= TimeSpan.Zero) break;
                    await Task.Delay(left < ViewedInterval ? left : ViewedInterval, cancellation);
                }
            }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>One round over both radios. Internal so a test drives it without the clock.</summary>
    internal async Task PollOnceAsync(DateTimeOffset now, CancellationToken cancellation)
    {
        var user = _store.GetSetting(SettingsStore.RadioUserKey) ?? "";
        var password = _store.GetSetting(SettingsStore.RadioPasswordKey) ?? "";
        var community = _store.GetSetting(SettingsStore.RadioSnmpCommunityKey) ?? "";
        if (_fake is { } fake)
        {
            foreach (var radio in Radios)
            {
                Keep(radio, fake(radio, now.ToUnixTimeSeconds()), now.ToUnixTimeSeconds());
                if (_fakeInfo is { } info) KeepInfo(info(radio, now.ToUnixTimeSeconds()));
                lock (_gate) _status[radio] = new RadioStatus(true, true, "demo", null, false, now);
            }
            return;
        }
        foreach (var radio in Radios)
        {
            var host = Host(radio);
            if (host.Length == 0)
            {
                lock (_gate) _status[radio] = new RadioStatus(false, false, null, null, false, null);
                continue;
            }
            var t = now.ToUnixTimeSeconds();
            var login = user.Length > 0;
            string? error = null;
            var mismatch = false;

            // SNMP first.
            if (community.Length > 0)
            {
                try
                {
                    var columns = await _snmp(host, community, cancellation);
                    var (rx, tx) = Rates(radio, now, columns);
                    var (local, remote) = AirMaxSnmp.FromColumns(columns, radio, t, rx, tx);
                    // status.cgi only for what SNMP lacks, at most once a minute, only with a login.
                    string? extrasError = null;
                    if (login && ExtrasDue(radio, now))
                    {
                        var client = ClientFor(radio, host, user, password);
                        try
                        {
                            var json = await client.StatusAsync(cancellation);
                            var http = AirOsStatus.Parse(json, radio, t);
                            KeepInfo(AirOsStatus.Info(json, radio, t));
                            SavePin(radio, client.Pin);
                            lock (_gate) _extras[radio] = (now, http.Local, http.Remote);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException || !cancellation.IsCancellationRequested)
                        {
                            mismatch = client.Pin.Mismatch;
                            extrasError = "status.cgi: " + (mismatch ? CertificateError : Short(ex.Message));
                        }
                    }
                    var extras = FreshExtras(radio, now);
                    var merged = (AirMaxSnmp.Fill(local, extras?.Local),
                        remote is null ? extras?.Remote : AirMaxSnmp.Fill(remote, extras?.Remote));
                    if (merged.Item2 is { } r2 && r2.Source != AirOsStatus.SourceSnmp) merged.Item2 = r2 with { T = t, Source = AirOsStatus.SourceSnmp };
                    Keep(radio, (merged.Item1, merged.Item2), t);
                    var source = extras is null ? AirOsStatus.SourceSnmp : $"{AirOsStatus.SourceSnmp} + status.cgi";
                    lock (_gate) _status[radio] = new RadioStatus(true, true, source, extrasError, mismatch, now);
                    continue;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellation.IsCancellationRequested)
                {
                    error = $"SNMP: {Short(ex.Message)}";
                }
            }

            // No SNMP, or SNMP failed: status.cgi is the whole reading - when a login is set.
            if (login)
            {
                var client = ClientFor(radio, host, user, password);
                try
                {
                    var json = await client.StatusAsync(cancellation);
                    var reading = AirOsStatus.Parse(json, radio, t);
                    KeepInfo(AirOsStatus.Info(json, radio, t));
                    SavePin(radio, client.Pin);
                    lock (_gate) _extras[radio] = (now, reading.Local, reading.Remote);
                    Keep(radio, reading, t);
                    lock (_gate) _status[radio] = new RadioStatus(true, true, AirOsStatus.SourceHttp, error, false, now);
                    continue;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellation.IsCancellationRequested)
                {
                    mismatch = client.Pin.Mismatch;
                    var why = mismatch ? CertificateError : Short(ex.Message);
                    error = error is null ? why : $"{error}; status.cgi: {why}";
                }
            }
            else if (community.Length == 0)
            {
                error = "Set the radios' SNMP community, or a read-only login, in Settings.";
            }

            lock (_gate)
            {
                var lastOk = _status.TryGetValue(radio, out var before) ? before.LastOk : null;
                _status[radio] = new RadioStatus(true, false, null, error, mismatch, lastOk);
            }
        }
    }

    private const string CertificateError =
        "the radio's certificate changed - refused (turn on \"Trust the radios' certificates again\" if expected)";

    /// <summary>Throughput from the wireless interface's octet counters since the last read.</summary>
    private (double? Rx, double? Tx) Rates(string radio, DateTimeOffset now, IReadOnlyDictionary<string, long> columns)
    {
        long? inNow = columns.TryGetValue(AirMaxSnmp.WirelessInKey, out var i) ? i : null;
        long? outNow = columns.TryGetValue(AirMaxSnmp.WirelessOutKey, out var o) ? o : null;
        lock (_gate)
        {
            var had = _counters.TryGetValue(radio, out var before);
            _counters[radio] = (now, inNow, outNow);
            if (!had) return (null, null);
            var seconds = (now - before.At).TotalSeconds;
            return (AirMaxSnmp.RateKbps(before.In, inNow, seconds), AirMaxSnmp.RateKbps(before.Out, outNow, seconds));
        }
    }

    private bool ExtrasDue(string radio, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_extrasTried.TryGetValue(radio, out var tried) && now - tried < ExtrasEvery) return false;
            _extrasTried[radio] = now;
            return true;
        }
    }

    private (RadioSample Local, RadioSample? Remote)? FreshExtras(string radio, DateTimeOffset now)
    {
        lock (_gate)
            return _extras.TryGetValue(radio, out var e) && now - e.At <= ExtrasFreshFor ? (e.Local, e.Remote) : null;
    }

    /// <summary>Every reading goes to the live buffer; one every <see cref="StoreEvery"/> seconds
    /// per radio goes to the store.</summary>
    private void Keep(string radio, (RadioSample Local, RadioSample? Remote) reading, long t)
    {
        lock (_gate)
        {
            foreach (var sample in new[] { reading.Local, reading.Remote })
            {
                if (sample is null) continue;
                if (!_live.TryGetValue((radio, sample.End), out var list)) _live[(radio, sample.End)] = list = new();
                list.AddLast(sample);
                while (list.First is { } first && first.Value.T < t - LiveSeconds) list.RemoveFirst();
            }
            if (_lastStored.TryGetValue(radio, out var last) && t - last < StoreEvery) return;
            _lastStored[radio] = t;
        }
        Store(reading);
    }

    private void Store((RadioSample Local, RadioSample? Remote) reading)
    {
        _store.AddRadioSample(reading.Local);
        if (reading.Remote is { } remote) _store.AddRadioSample(remote);
    }

    private AirOsClient ClientFor(string radio, string host, string user, string password)
    {
        var signature = $"{host}|{user}|{password}";
        lock (_gate)
        {
            if (_clients.TryGetValue(radio, out var held) && held.Signature == signature) return held.Client;
            held.Client?.Dispose();
            var pinned = _store.GetSetting(SettingsStore.RadioPinKey(radio));
            var client = _clientFactory(host, user, password, new CertificatePin(string.IsNullOrEmpty(pinned) ? null : pinned));
            _clients[radio] = (signature, client);
            return client;
        }
    }

    /// <summary>First contact: remember the certificate this radio presented.</summary>
    private void SavePin(string radio, CertificatePin pin)
    {
        if (pin.Pinned is { } fingerprint && _store.GetSetting(SettingsStore.RadioPinKey(radio)) != fingerprint)
            _store.SetSetting(SettingsStore.RadioPinKey(radio), fingerprint);
    }

    private static string Short(string message) => message.Length > 200 ? message[..200] : message;

    public void Dispose()
    {
        _stop.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(5)); } catch { /* shutting down */ }
        lock (_gate) foreach (var (_, c) in _clients.Values) c.Dispose();
        _stop.Dispose();
    }
}
