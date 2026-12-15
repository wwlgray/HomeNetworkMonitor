using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HomeNetworkMonitor.Core;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>
/// The public demo's network: an invented home, made up on the fly from the clock. Nothing here
/// reads or writes the database, and nothing here is real - names are made up, addresses come from
/// the documentation ranges (192.0.2.0/24, MACs 00:00:5E:10:00:xx), companies are "Demo ...", and
/// only the cities' coordinates are real, so the map has somewhere to draw. The catalogue is the one
/// home's own demo mode uses (HomeNetworkMonitor.Ingest DemoData).
///
/// Every value is a pure function of the time asked about: a daily curve (busy evenings, quiet
/// nights) times minute-to-minute noise from a fixed hash, so the charts fill, the numbers move
/// every few seconds, and two visitors at the same moment see the same network. The answers have the
/// same shapes as the real dashboard's endpoints, so the same scripts draw them.
/// </summary>
public sealed class DemoNetwork
{
    /// <summary>Where the demo's home sits on the map: the middle of the United States, nowhere in particular.</summary>
    public static (double Lat, double Lon) Home { get; } = (39.1, -94.6);

    private sealed record DemoDevice(string Name, string Vendor, string Type, double BaseKbps, double UpShare, bool Online, string[] Tags, int FirstSeenDaysAgo);

    private static readonly DemoDevice[] Devices =
    [
        new("Desk-Top", "Demo PC Co", "ethernet", 900, 0.25, true, ["office"], 120),
        new("Home-NAS", "Demo Storage", "ethernet", 1800, 0.45, true, ["server"], 300),
        new("Linux-Box", "Demo PC Co", "ethernet", 300, 0.30, true, ["office"], 90),
        new("Living-Room-TV", "Demo Screens", "wireless", 6000, 0.03, true, ["media"], 200),
        new("Phone-One", "Demo Phones", "wireless", 400, 0.20, true, ["family"], 60),
        new("Phone-Two", "Demo Phones", "wireless", 250, 0.20, true, ["family"], 45),
        new("Doorbell", "Demo Cameras", "wireless", 120, 0.85, true, ["iot"], 150),
        new("Printer", "Demo Office", "wireless", 5, 0.40, true, ["iot", "office"], 400),
        new("Thermostat", "Demo Home", "wireless", 3, 0.50, true, ["iot"], 380),
        new("Laptop", "Demo PC Co", "wireless", 800, 0.35, true, ["family"], 30),
        new("Game-Console", "Demo Games", "ethernet", 1500, 0.10, false, ["media"], 25),
        new("Tablet", "Demo Phones", "wireless", 350, 0.15, false, ["family"], 5),
    ];

    private sealed record Destination(int Port, int Proto, double Weight, string Cc, string Country, string City, double Lat, double Lon, string Org, long Asn);

    private static readonly Destination[] Destinations =
    [
        new(443, 6, 240, "US", "United States", "Ashburn", 39.04, -77.49, "Demo Cloud", 64500),
        new(443, 6, 120, "US", "United States", "Dallas", 32.78, -96.80, "Demo CDN", 64501),
        new(443, 17, 48, "US", "United States", "Mountain View", 37.39, -122.08, "Demo Search", 64502),
        new(443, 6, 15, "US", "United States", "Los Angeles", 34.05, -118.24, "Demo Video", 64503),
        new(443, 6, 6, "US", "United States", "San Francisco", 37.77, -122.42, "Demo Edge", 64504),
        new(443, 6, 4, "US", "United States", "Seattle", 47.61, -122.33, "Demo Storage", 64505),
        new(443, 6, 7.5, "US", "United States", "Redmond", 47.67, -122.12, "Demo Office", 64506),
        new(443, 6, 1.2, "US", "United States", "Boydton", 36.67, -78.39, "Demo Mail", 64507),
        new(443, 6, 8, "US", "United States", "Cupertino", 37.32, -122.03, "Demo Phones", 64508),
        new(443, 6, 8, "IE", "Ireland", "Dublin", 53.35, -6.26, "Demo Social", 64509),
        new(443, 6, 12, "US", "United States", "New York", 40.71, -74.01, "Demo News", 64510),
        new(443, 6, 1, "DE", "Germany", "Frankfurt", 50.11, 8.68, "Demo Code", 64511),
        new(443, 6, 3, "US", "United States", "San Jose", 37.34, -121.89, "Demo CDN", 64501),
        new(443, 6, 0.6, "GB", "United Kingdom", "London", 51.51, -0.13, "Demo Chat", 64512),
        new(443, 6, 0.3, "NL", "Netherlands", "Amsterdam", 52.37, 4.90, "Demo Pages", 64513),
        new(27015, 17, 8, "SE", "Sweden", "Stockholm", 59.33, 18.07, "Demo Games", 64514),
        new(53, 17, 0.03, "US", "United States", "Ashburn", 39.04, -77.49, "Demo DNS", 64515),
        new(853, 6, 0.02, "AU", "Australia", "Sydney", -33.87, 151.21, "Demo DNS", 64515),
        new(123, 17, 0.001, "US", "United States", "Chicago", 41.88, -87.63, "Demo Time", 64516),
        new(443, 6, 1, "US", "United States", "Kansas City", 39.10, -94.58, "Demo Cloud", 64500),
        new(27017, 17, 0.2, "SG", "Singapore", "Singapore", 1.35, 103.82, "Demo Games", 64514),
        new(443, 6, 0.05, "BR", "Brazil", "Sao Paulo", -23.55, -46.63, "Demo Media", 64517),
    ];

    private static readonly string[] DeviceKeys = [.. Devices.Select(d => Key("device:" + d.Name))];
    private static readonly string[] RemoteKeys = [.. Destinations.Select((d, i) => Key($"remote:{i}:{d.Org}"))];
    private static readonly double WeightTotal = Destinations.Sum(d => d.Weight);

    private static readonly (string Key, int Seconds, int Bucket)[] StatWindows =
        [("1h", 3600, 60), ("6h", 21600, 300), ("24h", 86400, 900), ("7d", 604800, 3600), ("30d", 2592000, 21600)];

    private static readonly (string Key, int Seconds, int Bucket)[] LinkWindows =
        [("live", 300, 0), ("1h", 3600, 300), ("24h", 86400, 600), ("7d", 604800, 3600), ("30d", 2592000, 10800)];

    // ---------------------------------------------------------------- the model

    /// <summary>A device's speed in kbps both ways at a moment: the daily curve times the minute's
    /// noise. Offline devices are silent for the last hours.</summary>
    private static (double Down, double Up) Rate(int device, long t)
    {
        var d = Devices[device];
        if (!d.Online && t > OfflineSince(device, t)) return (0, 0);
        var local = (t - 5 * 3600) % 86400 / 3600.0; // an evening-peaked day
        var day = 0.25 + 0.75 * Math.Max(0, Math.Sin(Math.PI * (local - 6) / 18.0));
        // Minute-to-minute swings, plus a little every five seconds so the live numbers move on
        // every poll.
        var wobble = 0.45 + 0.8 * Noise(device * 7919 + 1, t / 60) + 0.25 * Noise(device * 7919 + 2, t / 5);
        var total = d.BaseKbps * day * wobble;
        return (total * (1 - d.UpShare), total * d.UpShare);
    }

    private static long OfflineSince(int device, long now) => now - (device == 10 ? 3 * 3600 : 26 * 3600);

    /// <summary>Bytes a device moved in [from, to): the speed at the middle of each minute.</summary>
    private static (long Down, long Up) Bytes(int device, long from, long to)
    {
        double down = 0, up = 0;
        var step = Math.Max(60, (to - from) / 12);
        for (var t = from; t < to; t += step)
        {
            var span = Math.Min(step, to - t);
            var (d, u) = Rate(device, t + span / 2);
            down += d * span * 125;
            up += u * span * 125;
        }
        return ((long)down, (long)up);
    }

    /// <summary>Repeatable noise in [0, 1) for a stream and a slot.</summary>
    private static double Noise(long stream, long slot)
    {
        var x = unchecked((ulong)stream * 0x9E3779B97F4A7C15UL ^ (ulong)slot * 0xBF58476D1CE4E5B9UL);
        x ^= x >> 30; x = unchecked(x * 0xBF58476D1CE4E5B9UL);
        x ^= x >> 27; x = unchecked(x * 0x94D049BB133111EBUL);
        x ^= x >> 31;
        return (x >> 11) * (1.0 / (1UL << 53));
    }

    private static string Key(string seed) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("hnm-demo:" + seed)))[..16];

    private static string ServiceName(Destination d) => (d.Port, d.Proto) switch
    {
        (443, 17) => "quic", (443, _) => "https", (53, _) => "dns", (853, _) => "dns-over-tls",
        (123, _) => "ntp", (27015, _) => "steam", _ => "game",
    };

    private static string ProtoName(int proto) => proto == 17 ? "udp" : "tcp";

    // ---------------------------------------------------------------- the dashboard payload

    /// <summary>The dashboard's stats for a window, in the real /network/api/stats shape.</summary>
    public object Stats(string? window, DateTimeOffset nowAt)
    {
        var now = nowAt.ToUnixTimeSeconds();
        var (key, seconds, bucket) = StatWindows.FirstOrDefault(w => w.Key == (window ?? "24h").ToLowerInvariant()) is { Key: not null } hit ? hit : StatWindows[2];
        var since = now - seconds;
        var start = since / bucket * bucket;

        var timeline = new List<object>();
        var perDevice = new (long Down, long Up)[Devices.Length];
        for (var t = start; t < now; t += bucket)
        {
            var end = Math.Min(t + bucket, now);
            long down = 0, up = 0;
            for (var i = 0; i < Devices.Length; i++)
            {
                var (d, u) = Bytes(i, Math.Max(t, since), end);
                down += d; up += u;
                perDevice[i] = (perDevice[i].Down + d, perDevice[i].Up + u);
            }
            timeline.Add(new { t, up, down });
        }
        var totalDown = perDevice.Sum(p => p.Down);
        var totalUp = perDevice.Sum(p => p.Up);

        // The window's traffic split across the destinations, with a little per-window variety.
        var share = Destinations.Select((d, j) => d.Weight / WeightTotal * (0.85 + 0.3 * Noise(4001 + j, now / 300))).ToArray();
        var shareSum = share.Sum();
        (long Down, long Up) Of(int j) => ((long)(totalDown * share[j] / shareSum), (long)(totalUp * share[j] / shareSum));
        int RemotesOf(int j) => 1 + (int)(share[j] / shareSum * 60);

        var orgs = Destinations.Select((d, j) => (d, j)).GroupBy(x => x.d.Org).Select(g => new
        {
            org = g.Key, asn = (long?)g.First().d.Asn, cc = g.First().d.Cc, ncc = g.Select(x => x.d.Cc).Distinct().Count(),
            up = g.Sum(x => Of(x.j).Up), down = g.Sum(x => Of(x.j).Down),
            remotes = g.Sum(x => RemotesOf(x.j)), flows = g.Sum(x => Of(x.j).Down / 40_000 + 3),
        }).OrderByDescending(o => o.up + o.down).ToList();

        var countries = Destinations.Select((d, j) => (d, j)).GroupBy(x => x.d.Cc).Select(g => new
        {
            cc = g.Key, country = g.First().d.Country,
            up = g.Sum(x => Of(x.j).Up), down = g.Sum(x => Of(x.j).Down), remotes = g.Sum(x => RemotesOf(x.j)),
        }).OrderByDescending(c => c.up + c.down).ToList();

        var services = Destinations.Select((d, j) => (d, j)).GroupBy(x => (x.d.Proto, x.d.Port)).Select(g => new
        {
            proto = g.Key.Proto, rport = g.Key.Port, service = ServiceName(g.First().d), proto_name = ProtoName(g.Key.Proto),
            up = g.Sum(x => Of(x.j).Up), down = g.Sum(x => Of(x.j).Down), flows = g.Sum(x => Of(x.j).Down / 40_000 + 2),
            devices = 2 + g.Count() % 6,
        }).OrderByDescending(s => s.up + s.down).ToList();

        var points = Destinations.Select((d, j) => (d, j)).GroupBy(x => (x.d.Lat, x.d.Lon)).Select(g => new
        {
            lat = g.Key.Lat, lon = g.Key.Lon, city = g.First().d.City, country = g.First().d.Country, cc = g.First().d.Cc,
            up = g.Sum(x => Of(x.j).Up), down = g.Sum(x => Of(x.j).Down), remotes = g.Sum(x => RemotesOf(x.j)),
            orgs = g.Select(x => x.d.Org).Distinct().Take(4).ToArray(),
        }).OrderByDescending(p => p.up + p.down).ToList();

        var remotes = Destinations.Select((d, j) => new
        {
            org = d.Org, cc = d.Cc, city = d.City, country = d.Country,
            up = Of(j).Up, down = Of(j).Down,
            last = (DateTimeOffset?)DateTimeOffset.FromUnixTimeSeconds(now - (long)(Noise(5003 + j, now / 60) * 240)),
            ports = new[] { d.Port },
        }).OrderByDescending(r => r.up + r.down).ToList();

        var devices = perDevice.Select((p, i) => new
        {
            device_key = DeviceKeys[i], name = Devices[i].Name, up = p.Up, down = p.Down,
            flows = p.Down / 30_000 + 5, remotes = 3 + (int)(Noise(6007 + i, now / 3600) * 20),
        }).Where(d => d.up + d.down > 0).OrderByDescending(d => d.up + d.down).ToList();

        var inventory = Devices.Select((d, i) =>
        {
            var (down, up) = Rate(i, now);
            return new
            {
                device_key = DeviceKeys[i], name = d.Name, vendor = d.Vendor, tags = d.Tags, online = d.Online,
                rate_bps = d.Online ? (down + up) * 1000 : 0,
                first_seen = now - d.FirstSeenDaysAgo * 86400L,
                last_seen = d.Online ? now - 5 : OfflineSince(i, now),
            };
        }).OrderByDescending(d => d.online).ThenBy(d => d.name).ToList();

        var live = Enumerable.Range(0, Devices.Length).Select(i => Rate(i, now)).ToList();
        var liveDown = live.Sum(r => r.Down) * 1000;
        var liveUp = live.Sum(r => r.Up) * 1000;
        var failover = Noise(7001, now / 900) < 0.04; // now and then the backup carries a quarter hour

        return new
        {
            now, window = key, window_s = seconds, bucket,
            totals = new { up = totalUp, down = totalDown, flows = totalDown / 30_000 + 20, devices = devices.Count, remotes = remotes.Count * 3 },
            devices, orgs, countries, services, points, timeline, remotes, inventory,
            live_bps = liveDown + liveUp, live_up_bps = liveUp, live_down_bps = liveDown,
            recent_flows = Array.Empty<object>(),
            router = new
            {
                ok = true, error = (string?)null, updated = nowAt.UtcDateTime,
                wan = new object[]
                {
                    new { id = 1, name = "Fiber", status = failover ? "Disconnected" : "Connected", led = failover ? "red" : "green", type = "ethernet",
                          uptime = (long?)(failover ? null : 9 * 86400 + now % 86400), down_kbps = failover ? 0 : liveDown / 1000, up_kbps = failover ? 0 : liveUp / 1000 },
                    new { id = 2, name = "LTE backup", status = failover ? "Connected" : "Standby", led = failover ? "green" : "yellow", type = "cellular",
                          uptime = (long?)(failover ? 600 : null), down_kbps = failover ? liveDown / 1000 : 0, up_kbps = failover ? liveUp / 1000 : 0 },
                },
                clients = Devices.Where(d => d.Online).Select(d => new { name = d.Name, type = d.Type, active = true }).ToArray(),
                down_kbps = liveDown / 1000, up_kbps = liveUp / 1000, wan_down_kbps = liveDown / 1000, wan_up_kbps = liveUp / 1000,
            },
        };
    }

    // ---------------------------------------------------------------- one device

    /// <summary>One device's panel, in the real /network/api/device shape, or null for an unknown key.</summary>
    public DeviceDetail? Device(string? key, DateTimeOffset nowAt)
    {
        var i = Array.IndexOf(DeviceKeys, key);
        if (i < 0) return null;
        var d = Devices[i];
        var now = nowAt.ToUnixTimeSeconds();
        DeviceRatePoint Point(long t)
        {
            if (!d.Online && t > OfflineSince(i, now)) return new DeviceRatePoint(t, null, null);
            var (down, up) = Rate(i, t);
            return new DeviceRatePoint(t, Math.Round(down, 1), Math.Round(up, 1));
        }
        var (nowDown, nowUp) = Rate(i, now);
        var conns = Destinations.Select((x, j) => (x, j))
            .OrderByDescending(x => x.x.Weight * (0.5 + Noise(9001 + i * 31 + x.j, now / 600)))
            .Take(d.Online ? 6 : 0)
            .Select(x => new DeviceConnection
            {
                RemoteKey = RemoteKeys[x.j], Org = x.x.Org, Cc = x.x.Cc, City = x.x.City, CountryName = x.x.Country,
                Proto = x.x.Proto, ProtoName = ProtoName(x.x.Proto), Rport = x.x.Port, Service = ServiceName(x.x),
                DownBytes = (long)(d.BaseKbps * 125 * 600 * x.x.Weight / WeightTotal * (1 - d.UpShare) + 4000),
                UpBytes = (long)(d.BaseKbps * 125 * 600 * x.x.Weight / WeightTotal * d.UpShare + 1500),
                Last = now - (long)(Noise(9500 + x.j, now / 60) * 300),
            }).ToList();
        return new DeviceDetail
        {
            DeviceKey = DeviceKeys[i], Name = d.Name, Vendor = d.Vendor, Online = d.Online, ConnType = d.Type,
            Signal = d.Type == "wireless" && d.Online ? -48 - (int)(Noise(9900 + i, now / 30) * 20) : null,
            T = now, SpeedT = d.Online ? now : null,
            DownKbps = d.Online ? Math.Round(nowDown, 1) : 0, UpKbps = d.Online ? Math.Round(nowUp, 1) : 0,
            Live = [.. Enumerable.Range(0, DeviceDetailLimits.LiveSeconds / 5).Select(k => Point(now - DeviceDetailLimits.LiveSeconds + k * 5L))],
            Hour = [.. Enumerable.Range(0, 3600 / DeviceDetailLimits.HourBucket).Select(k => Point(now / 60 * 60 - 3600 + k * (long)DeviceDetailLimits.HourBucket))],
            Day = [.. Enumerable.Range(0, 86400 / DeviceDetailLimits.DayBucket).Select(k => Point(now / 600 * 600 - 86400 + k * (long)DeviceDetailLimits.DayBucket))],
            Connections = conns,
        };
    }

    /// <summary>One fake address per device for the eye button: documentation ranges only.</summary>
    public string? Reveal(string? kind, string? key)
    {
        var i = Array.IndexOf(DeviceKeys, key);
        if (i < 0) return null;
        return kind == "mac"
            ? $"00:00:5E:10:00:{i + 0x10:X2}"
            : $"192.0.2.{20 + i}";
    }

    // ---------------------------------------------------------------- the radio link

    /// <summary>The Link tab, in the real /network/api/link shape: radios A and B, both ends.</summary>
    public object Link(string? window, DateTimeOffset nowAt)
    {
        var now = nowAt.ToUnixTimeSeconds();
        var (name, seconds, bucket) = LinkWindows.FirstOrDefault(w => string.Equals(w.Key, window, StringComparison.OrdinalIgnoreCase)) is { Key: not null } hit ? hit : LinkWindows[2];
        var since = now - seconds;

        LinkEnd Reading(string radio, string end, long t)
        {
            var s = (radio == "a" ? 11 : 13) * 100 + (end == "local" ? 1 : 2);
            var load = Rate(1, t).Down + Rate(3, t).Down;
            var capacity = 290_000 + Noise(s, t / 120) * 40_000;
            return new LinkEnd
            {
                Radio = radio, End = end, T = t, Source = "snmp",
                SignalDbm = Math.Round(-56 - Noise(s + 50, t / 60) * 6, 1), NoiseDbm = Math.Round(-96 + Noise(s + 60, t / 300) * 3, 1),
                LinkScore = Math.Round(86 + Noise(s + 70, t / 600) * 10), CapacityKbps = Math.Round(capacity),
                RxKbps = Math.Round(load * (end == "local" ? 1 : 0.15)), TxKbps = Math.Round(load * (end == "local" ? 0.15 : 1)),
                TxRate = "MCS 9", RxRate = "MCS 9", FrequencyMhz = 5745, ChannelMhz = 40, DistanceM = 420,
                UptimeS = 21 * 86400 + t % 86400, EthMbps = 1000,
            };
        }
        object View(LinkEnd e) => new
        {
            end = e.End, source = e.Source, t = e.T, signal_dbm = e.SignalDbm, noise_dbm = e.NoiseDbm,
            margin_db = e.SignalDbm - e.NoiseDbm, link_score = e.LinkScore, capacity_kbps = e.CapacityKbps,
            rx_kbps = e.RxKbps, tx_kbps = e.TxKbps,
            use_percent = e.RxKbps is { } rx && e.CapacityKbps is > 0 ? Math.Round(rx / e.CapacityKbps.Value * 100, 1) : (double?)null,
            tx_rate = e.TxRate, rx_rate = e.RxRate, frequency_mhz = e.FrequencyMhz, channel_mhz = e.ChannelMhz,
            distance_m = e.DistanceM, uptime_s = e.UptimeS, eth_mbps = e.EthMbps, eth_slow = false,
        };
        object Series(string radio, string end)
        {
            var step = bucket == 0 ? 2 : bucket;
            var first = bucket == 0 ? since : since / step * step;
            var list = new List<object>();
            for (var t = first; t <= now; t += step)
            {
                var r = Reading(radio, end, t);
                list.Add(new { t, signal_dbm = r.SignalDbm, noise_dbm = r.NoiseDbm, capacity_kbps = r.CapacityKbps, rx_kbps = r.RxKbps, tx_kbps = r.TxKbps });
            }
            return list;
        }
        var radios = new[] { "a", "b" }.Select(radio => new
        {
            id = radio, label = $"Radio {radio.ToUpperInvariant()}", ok = true, source = "snmp", error = (string?)null,
            certificate_changed = false, last_ok = (long?)now,
            latest = new[] { View(Reading(radio, "local", now)), View(Reading(radio, "remote", now)) },
            series = new Dictionary<string, object> { ["local"] = Series(radio, "local"), ["remote"] = Series(radio, "remote") },
            info = Info(radio, now),
            mac_reveal = false,
        }).ToList();
        return new { window = name, bucket, configured = true, radios };

        // Invented details for the PTP Link cards. No MAC, as on the real site.
        static RadioInfo Info(string radio, long t)
        {
            var busy = 0.5 + 0.5 * Math.Sin(t % 86400 / 86400.0 * 2 * Math.PI);
            RadioEndInfo End(bool local) => new()
            {
                Model = "Demo PTP 5AC", Firmware = local ? "v8.7.18" : "WA.ar934x.v8.7.18",
                NetworkMode = "bridge", WirelessMode = local ? "ap-ptp" : "sta-ptp",
                TxPowerDbm = local ? 14 : 13, CinrDb = local ? 32 : 30, CpuPercent = Math.Round((local ? 9 : 3) + 8 * busy, 1),
                MemoryPercent = local ? 72 : 63, Security = local ? "WPA2" : null, LatencyMs = local ? 1 : null,
                ChainDbm = local ? [-57, -59] : [-58, -60], ExpectedRxRate = local ? "MCS 9" : null, CableSnrDb = 30,
                TxBytes = 28_000_000_000L + t % 86400 * 9_000, RxBytes = 66_000_000_000L + t % 86400 * 40_000,
                CableLengthM = local ? 41 : 12,
            };
            return new RadioInfo
            {
                Radio = radio, T = t, Ssid = $"DemoLink-{radio.ToUpperInvariant()}",
                AirtimePercent = Math.Round(4 + 20 * busy, 1), Local = End(true), Remote = End(false),
            };
        }
    }

    // ---------------------------------------------------------------- health

    /// <summary>The Health tab, in the real /network/api/checks shape.</summary>
    public HealthView Checks(DateTimeOffset nowAt)
    {
        var now = nowAt.ToUnixTimeSeconds();
        MachineHealth Machine(string name, string method, double baseRtt, double flakiness, int seed)
        {
            var strip = Enumerable.Range(0, 48).Select(k => (double?)(Noise(seed, now / 1800 - 48 + k) < flakiness ? 0.75 : 1.0)).ToList();
            return new MachineHealth
            {
                Name = name, Method = method, Up = true, RttMs = Math.Round(baseRtt + Noise(seed + 1, now / 30) * baseRtt, 1),
                Checked = now - now % 30, Since = now - 3 * 86400 - seed * 3600,
                Uptime24h = Math.Round(100 - strip.Count(v => v < 1) * 0.5, 2), Uptime7d = Math.Round(99.6 + Noise(seed + 2, now / 86400) * 0.4, 2),
                Strip = strip,
            };
        }
        var today = DateOnly.FromDateTime(nowAt.UtcDateTime);
        var periodStart = new DateOnly(today.Year, today.Month, 1);
        var dayFraction = nowAt.UtcDateTime.TimeOfDay.TotalSeconds / 86400;
        var periodDays = today.Day - 1 + dayFraction;
        WanHealthView Wan(int id, string name, string state, string status, double gbPerDay, double? cap, double latency)
        {
            var period = (long)(gbPerDay * periodDays * 1e9);
            var todayBytes = (long)(gbPerDay * dayFraction * 1e9);
            return new WanHealthView
            {
                // In step with the failover timeline below: Fiber back 2 days ago, LTE on standby since.
                Id = id, Name = name, State = state, Status = status, Since = now - 2 * 86400 + (id == 1 ? 320 : 330),
                LatencyMs = Math.Round(latency + Noise(8000 + id, now / 60) * latency * 0.4, 1), LossPercent = Math.Round(Noise(8100 + id, now / 60) * 0.4, 2),
                TodayDownBytes = todayBytes * 9 / 10, TodayUpBytes = todayBytes / 10, PeriodDownBytes = period * 9 / 10, PeriodUpBytes = period / 10,
                PeriodStart = periodStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), CapGb = cap,
                CapUsedPercent = cap is { } c ? Math.Round(period / 1e9 / c * 100, 1) : null,
            };
        }
        return new HealthView
        {
            T = now,
            Machines = [Machine("Home-NAS", "ping", 0.8, 0.02, 101), Machine("Office-PC", "tcp", 1.5, 0.08, 102),
                        Machine("Camera-Recorder", "ping", 1.1, 0.04, 103), Machine("Backup-Box", "tcp", 2.2, 0.03, 104)],
            Tailscale = new TailscaleHealth
            {
                Ok = true, Checked = now - now % 60, Online = 3, Total = 4,
                Peers = [new() { Name = "home-pc", Online = true, Self = true }, new() { Name = "laptop", Online = true },
                         new() { Name = "phone-one", Online = true }, new() { Name = "cabin-pi", Online = false, LastSeen = now - 2 * 86400 }],
            },
            Wans = [Wan(1, "Fiber", "up", "Connected", 38, 1000, 9), Wan(2, "LTE backup", "standby", "Standby", 0.15, 50, 48)],
            WanEvents =
            [
                new() { T = now - 2 * 86400 + 330, Wan = 2, Name = "LTE backup", From = "up", To = "standby" },
                new() { T = now - 2 * 86400 + 320, Wan = 1, Name = "Fiber", From = "down", To = "up", Detail = "back after 5 minutes" },
                new() { T = now - 2 * 86400 + 20, Wan = 2, Name = "LTE backup", From = "standby", To = "up", Detail = "carrying traffic" },
                new() { T = now - 2 * 86400, Wan = 1, Name = "Fiber", From = "up", To = "down", Detail = "no link" },
                new() { T = now - 6 * 86400, Wan = 2, Name = "LTE backup", From = "up", To = "standby" },
            ],
            UsageSource = "rates", CapWarnPercent = 80, CapResetDay = 1,
        };
    }

    // ---------------------------------------------------------------- alerts and status

    private static IEnumerable<(string Id, string Key, string Rule, string Severity, string Title, string? Detail, long Raised, long? Cleared, string? ClearDetail)> AlertRows(long now) =>
    [
        ("d7", "new-device:tablet", AlertRules.NewDevice, "info", "New device: Tablet", "A device the network has not seen before joined the wireless network.", now - 5 * 86400, null, null),
        ("d6", "machine:office-pc", AlertRules.Machine, "warning", "Office-PC is down", "Missed two checks in a row.", now - 26 * 3600, now - 26 * 3600 + 540, "Answering again after 9 minutes."),
        ("d5", "wan-down:1", AlertRules.Wan, "critical", "Fiber is down", "LTE backup is carrying the traffic.", now - 2 * 86400, now - 2 * 86400 + 320, "Fiber is back; LTE backup on standby."),
        ("d4", "radio:a:slow", AlertRules.Radio, "warning", "Radio A port at 100 Mbps", "The radio's Ethernet port came up at 100 Mbps instead of 1000.", now - 4 * 86400, now - 4 * 86400 + 1800, "Back at 1000 Mbps."),
        ("d3", "data-cap:2", AlertRules.DataCap, "warning", "LTE backup at 80% of its cap", "40 of 50 GB used this period.", now - 9 * 86400, now - 8 * 86400, "A new period started."),
        ("d2", "upload:home-nas", AlertRules.Upload, "info", "Unusual upload: Home-NAS", "Sending about six times its usual rate for ten minutes.", now - 12 * 86400, now - 12 * 86400 + 2400, "Back to its usual rate."),
    ];

    /// <summary>The Alerts tab, in the real /network/api/alerts shape. Read-only: the rules cannot be changed here.</summary>
    public object Alerts(DateTimeOffset nowAt)
    {
        var now = nowAt.ToUnixTimeSeconds();
        static string? Iso(long? t) => t is { } v ? DateTimeOffset.FromUnixTimeSeconds(v).UtcDateTime.ToString("O", CultureInfo.InvariantCulture) : null;
        var rows = AlertRows(now).ToList();
        return new
        {
            open = rows.Count(r => r.Cleared is null),
            rules = AlertRules.All.Select(r => new AlertRuleState { Rule = r.Key, Label = r.Label, Description = r.Description, Enabled = true }).ToList(),
            rules_editable = false,
            rules_pending = false,
            pending_changes = 0,
            alerts = rows.Select((a, n) => new
            {
                id = 100 - n, key = a.Key, source = "home", rule = a.Rule, severity = a.Severity, title = a.Title, detail = a.Detail,
                raised = Iso(a.Raised), cleared = Iso(a.Cleared), clear_detail = a.ClearDetail,
                mailed = Iso(a.Raised + 20), mail_note = (string?)null,
                recovery_mailed = a.Cleared is { } c ? Iso(c + 20) : null, recovery_mail_note = (string?)null,
            }),
        };
    }

    /// <summary>The status line, in the real /network/api/status shape.</summary>
    public StatusLine Status(DateTimeOffset nowAt)
    {
        var now = nowAt.ToUnixTimeSeconds();
        return new StatusLine
        {
            Issues = [.. AlertRows(now).Where(a => a.Cleared is null).Select(a => new StatusIssue
                { Key = a.Key, Rule = a.Rule, Severity = a.Severity, Title = a.Title, Detail = a.Detail, Since = a.Raised })],
            LastReport = now - now % 30, LastReportLabel = "last push", Now = now,
        };
    }
}
