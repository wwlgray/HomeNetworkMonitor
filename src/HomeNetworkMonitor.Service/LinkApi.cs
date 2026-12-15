using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Database;

namespace HomeNetworkMonitor.Service;

/// <summary>
/// The link tab's data: for each configured radio, how its last poll went, the newest reading of
/// both ends and a series for the chosen window. Serialised snake_case like /api/stats. No
/// address and no host name - a radio is "Radio A" or "Radio B".
/// </summary>
public static class LinkApi
{
    /// <summary>The windows the tab offers, and the bucket each is drawn in. Live is the poller's
    /// five-minute buffer, every reading, unbucketed (bucket 0).</summary>
    public static readonly (string Name, int Seconds, int Bucket)[] Windows =
        [("live", RadioPoller.LiveSeconds, 0), ("1h", 3600, 30), ("24h", 86400, 600), ("7d", 604800, 3600), ("30d", 2592000, 10800)];

    /// <summary>An Ethernet port at or below this speed is flagged: the cable or the switch port is
    /// holding the link back.</summary>
    public const int SlowEthernetMbps = 100;

    public sealed record EndView(
        string End, string Source, long T, double? SignalDbm, double? NoiseDbm, double? MarginDb,
        double? LinkScore, double? CapacityKbps, double? RxKbps, double? TxKbps, double? UsePercent,
        string? TxRate, string? RxRate, int? FrequencyMhz, int? ChannelMhz, int? DistanceM, long? UptimeS,
        int? EthMbps, bool EthSlow);

    public sealed record PointView(long T, double? SignalDbm, double? NoiseDbm, double? CapacityKbps, double? RxKbps, double? TxKbps);

    public sealed record RadioView(
        string Id, string Label, bool Ok, string? Source, string? Error, bool CertificateChanged, long? LastOk,
        IReadOnlyList<EndView> Latest, IReadOnlyDictionary<string, IReadOnlyList<PointView>> Series,
        RadioInfo? Info = null, bool MacReveal = false);

    public sealed record LinkPayload(string Window, int Bucket, bool Configured, IReadOnlyList<RadioView> Radios);

    public static EndView View(RadioSample s)
    {
        // How much of the capacity this end's receive direction is using right now.
        double? use = s.RxKbps is { } rx && s.CapacityKbps is > 0 ? Math.Round(rx / s.CapacityKbps.Value * 100, 1) : null;
        return new EndView(s.End, s.Source, s.T, s.SignalDbm, s.NoiseDbm, s.MarginDb, s.LinkScore, s.CapacityKbps,
            s.RxKbps, s.TxKbps, use, s.TxRate, s.RxRate, s.FrequencyMhz, s.ChannelMhz, s.DistanceM, s.UptimeS,
            s.EthMbps, s.EthMbps is > 0 and <= SlowEthernetMbps);
    }

    public static LinkPayload Build(Store store, RadioPoller poller, string window, DateTimeOffset now)
    {
        var (name, seconds, bucket) = Windows.FirstOrDefault(w => string.Equals(w.Name, window, StringComparison.OrdinalIgnoreCase)) is { Name: not null } hit
            ? hit : Windows[2];
        var since = now.ToUnixTimeSeconds() - seconds;
        // The newest reading: the live buffer's when it has one (it is seconds old while the link
        // is watched), else the store's.
        var stored = store.LatestRadioSamples();
        var live = poller.LatestLive();
        var latest = stored.Where(s => !live.Any(l => l.Radio == s.Radio && l.End == s.End && l.T >= s.T)).Concat(live).ToList();
        var radios = new List<RadioView>();
        foreach (var radio in RadioPoller.Radios)
        {
            var status = poller.StatusOf(radio);
            if (!status.Configured) continue;
            radios.Add(new RadioView(radio, $"Radio {radio.ToUpperInvariant()}", status.Ok, status.Source, status.Error,
                status.CertificateChanged, status.LastOk?.ToUnixTimeSeconds(),
                [.. latest.Where(s => s.Radio == radio).OrderBy(s => s.End == "local" ? 0 : 1).Select(View)],
                new Dictionary<string, IReadOnlyList<PointView>>
                {
                    ["local"] = bucket == 0 ? LiveSeries(poller, radio, "local", since) : Series(store, radio, "local", since, bucket),
                    ["remote"] = bucket == 0 ? LiveSeries(poller, radio, "remote", since) : Series(store, radio, "remote", since, bucket),
                },
                // The details without the MACs: the eye asks /api/link/reveal for one at a time.
                poller.InfoOf(radio)?.WithoutMacs(),
                poller.InfoOf(radio) is { } info && (info.Local?.Mac is not null || info.Remote?.Mac is not null)));
        }
        return new LinkPayload(name, bucket, radios.Count > 0, radios);
    }

    /// <summary>The PTP Link tab's eye: one radio end's wireless MAC, or null.</summary>
    public static string? RevealMac(RadioPoller poller, string? radio, string? end) =>
        radio is null || !RadioPoller.Radios.Contains(radio) ? null
        : end == "local" ? poller.InfoOf(radio)?.Local?.Mac
        : end == "remote" ? poller.InfoOf(radio)?.Remote?.Mac : null;

    private static IReadOnlyList<PointView> LiveSeries(RadioPoller poller, string radio, string end, long since) =>
        [.. poller.Live(radio, end, since).Select(s => new PointView(s.T, s.SignalDbm, s.NoiseDbm, s.CapacityKbps, s.RxKbps, s.TxKbps))];

    private static IReadOnlyList<PointView> Series(Store store, string radio, string end, long since, int bucket) =>
        [.. store.RadioSeries(radio, end, since, bucket)
            .Select(s => new PointView(s.T, s.SignalDbm, s.NoiseDbm, s.CapacityKbps, s.RxKbps, s.TxKbps))];
}
