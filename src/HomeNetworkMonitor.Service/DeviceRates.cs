using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Service;

/// <summary>
/// Each device's send and receive speed, as the router reports it per client (status.client,
/// <see cref="PeplinkClient.ParseSpeed"/>). The router poller hands every good poll in here:
/// the last five minutes of polls stay in memory for the device panel's Live chart, and each
/// minute's average goes to the store for the 1-hour and 24-hour charts. Keyed by MAC, which
/// stays home - the panel asks by the device key.
/// </summary>
public sealed class DeviceRates
{
    private readonly Store _store;
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedList<(long T, double Down, double Up)>> _live = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (double Down, double Up, int N)> _minute = new(StringComparer.Ordinal);
    private long _minuteT = -1;
    private long _lastPrune;

    public DeviceRates(Store store) => _store = store ?? throw new ArgumentNullException(nameof(store));

    /// <summary>Records one good poll's clients. A client the poll left out is simply absent for
    /// that poll; the charts show a gap, not a made-up zero.</summary>
    public void Record(IReadOnlyList<ClientInfo> clients, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(clients);
        var t = at.ToUnixTimeSeconds();
        var minute = t / 60 * 60;
        long flushT = -1;
        List<(string, double, double)>? flush = null;
        lock (_gate)
        {
            // A new minute closes the previous one: its averages go to the store.
            if (_minuteT >= 0 && minute != _minuteT && _minute.Count > 0)
            {
                flushT = _minuteT;
                flush = [.. _minute.Select(kv => (kv.Key, kv.Value.Down / kv.Value.N, kv.Value.Up / kv.Value.N))];
                _minute.Clear();
            }
            _minuteT = minute;
            foreach (var client in clients)
            {
                if (DeviceInventory.NormalizeMac(client.Mac) is not { } mac) continue;
                if (!_live.TryGetValue(mac, out var list)) _live[mac] = list = new();
                if (list.Last is { } last && last.Value.T >= t) continue; // the same poll twice
                list.AddLast((t, client.DownKbps, client.UpKbps));
                var m = _minute.GetValueOrDefault(mac);
                _minute[mac] = (m.Down + client.DownKbps, m.Up + client.UpKbps, m.N + 1);
            }
            var cutoff = t - DeviceDetailLimits.LiveSeconds;
            foreach (var mac in _live.Keys.ToList())
            {
                var list = _live[mac];
                while (list.First is { } first && first.Value.T < cutoff) list.RemoveFirst();
                if (list.Count == 0) _live.Remove(mac);
            }
        }
        if (flush is not null) _store.AddDeviceRates(flushT, flush);
        // Once an hour, the table drops what is older than its retention.
        if (t - Interlocked.Read(ref _lastPrune) >= 3600)
        {
            Interlocked.Exchange(ref _lastPrune, t);
            _store.PruneDeviceRates(t - (long)Store.DeviceRateRetention.TotalSeconds);
        }
    }

    /// <summary>One device's polls since <paramref name="since"/>, oldest first.</summary>
    public IReadOnlyList<DeviceRatePoint> Live(string mac, long since)
    {
        lock (_gate)
            return _live.TryGetValue(mac, out var list)
                ? [.. list.Where(p => p.T >= since).Select(p => new DeviceRatePoint(p.T, p.Down, p.Up))]
                : [];
    }

    /// <summary>
    /// One device's stored speeds over the last <paramref name="seconds"/>, one point per
    /// <paramref name="bucket"/>, oldest first. A bucket with no reading is a null point, so the
    /// chart shows the gap rather than a line drawn through it. The minute in progress is not
    /// stored yet; the Live chart covers it.
    /// </summary>
    public IReadOnlyList<DeviceRatePoint> Series(string mac, long now, int seconds, int bucket)
    {
        var since = (now - seconds) / bucket * bucket;
        var rows = _store.DeviceRateSeries(mac, since, bucket).ToDictionary(r => r.T);
        var points = new List<DeviceRatePoint>();
        for (var t = since; t <= now / bucket * bucket; t += bucket)
            points.Add(rows.TryGetValue(t, out var r)
                ? new DeviceRatePoint(t, Math.Round(r.DownKbps, 1), Math.Round(r.UpKbps, 1))
                : new DeviceRatePoint(t, null, null));
        return points;
    }
}
