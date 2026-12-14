using System.Text.Json;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Service;

/// <summary>
/// Polls the two link radios every <see cref="Interval"/>: airOS's status.cgi over HTTPS with the
/// read-only user, and - when that fails and a community is set - the airMAX SNMP fallback. Each
/// reading lands in the store as two samples (this end and the far end). A radio with no host is
/// not polled at all. Errors never stop the loop; the health page shows them.
/// </summary>
public sealed class RadioPoller : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(20);
    public static readonly string[] Radios = ["a", "b"];

    private readonly Store _store;
    private readonly Func<string, string, string, CertificatePin, AirOsClient> _clientFactory;
    private readonly Func<string, string, CancellationToken, Task<IReadOnlyDictionary<string, long>>> _snmp;
    private readonly Dictionary<string, (string Signature, AirOsClient Client)> _clients = [];
    private readonly Dictionary<string, RadioStatus> _status = [];
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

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
            try { await PollOnceAsync(DateTimeOffset.UtcNow, cancellation); }
            catch (OperationCanceledException) { break; }
            catch { /* never kills the loop; each radio's error is in its status */ }
            try { await Task.Delay(Interval, cancellation); }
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
                Store(fake(radio, now.ToUnixTimeSeconds()));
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
            var client = ClientFor(radio, host, user, password);
            string? error = null;
            try
            {
                var status = await client.StatusAsync(cancellation);
                Store(AirOsStatus.Parse(status, radio, t));
                SavePin(radio, client.Pin);
                lock (_gate) _status[radio] = new RadioStatus(true, true, AirOsStatus.SourceHttp, null, false, now);
                continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellation.IsCancellationRequested)
            {
                error = client.Pin.Mismatch
                    ? "the radio's certificate changed - refused (turn on \"Trust the radios' certificates again\" if expected)"
                    : Short(ex.Message);
            }

            if (community.Length > 0)
            {
                try
                {
                    var columns = await _snmp(host, community, cancellation);
                    Store(AirMaxSnmp.FromColumns(columns, radio, t));
                    lock (_gate) _status[radio] = new RadioStatus(true, true, AirOsStatus.SourceSnmp, error, client.Pin.Mismatch, now);
                    continue;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellation.IsCancellationRequested)
                {
                    error = $"{error}; SNMP: {Short(ex.Message)}";
                }
            }
            lock (_gate)
            {
                var lastOk = _status.TryGetValue(radio, out var before) ? before.LastOk : null;
                _status[radio] = new RadioStatus(true, false, null, error, client.Pin.Mismatch, lastOk);
            }
        }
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
