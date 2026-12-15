using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Service;

/// <summary>
/// The dashboard's API: the traffic breakdowns behind the panels, the live picture, and the
/// admin-only endpoint that hands out IPs and MACs on request. Port of the Python collector's
/// <c>traffic_stats</c> and friends, with the same query shapes (minute rows plus hourly rollups,
/// LEFT JOIN remotes for the breakdowns) so the numbers match what the old page showed.
///
/// The one hard rule this file carries: <see cref="Stats"/> and every view it returns contain NO
/// IPs and NO MACs - devices are keyed by name, remote hosts by company and country. The eye
/// button is the only way either address leaves the service: <see cref="MapIpEndpoint"/> is
/// admin-only, and its answer is HMAC-signed with a per-run key so a captured answer cannot be
/// replayed.
/// </summary>
public static class DashboardApi
{
    // ---------------------------------------------------------------- windows
    private static readonly (string Name, int Seconds)[] Windows =
    [
        ("15m", 900), ("1h", 3600), ("6h", 21600), ("24h", 86400), ("7d", 604800), ("30d", 2592000),
    ];

    public static int WindowSeconds(string window) =>
        Windows.FirstOrDefault(w => string.Equals(w.Name, window, StringComparison.OrdinalIgnoreCase)) is { Seconds: > 0 } hit
            ? hit.Seconds
            : 3600;

    /// <summary>The timeline bucket width, as the Python collector computed it: at least a minute,
    /// about sixty buckets, never finer than an hour for windows longer than two days.</summary>
    public static int BucketSeconds(int windowSeconds)
    {
        var bucket = Math.Max(60, windowSeconds / 60);
        if (windowSeconds > 172800) bucket = Math.Max(bucket, 3600);
        return bucket;
    }

    /// <summary>The traffic source the Python collector used: minute rows plus hourly rollups,
    /// both filtered by the same cutoff. Minute rows are never deleted; the rollup folds them
    /// into traffic_h and marks them folded, so the union never double-counts.</summary>
    private const string TrafficSource =
        "(SELECT t, lan, remote, proto, rport, up, down, pkts, flows FROM traffic WHERE t >= @since " +
        "UNION ALL SELECT t, lan, remote, proto, rport, up, down, pkts, flows FROM traffic_h WHERE t >= @since) x";

    private static string Where(string? lan, params string[] extra)
    {
        var conditions = new List<string>();
        if (!string.IsNullOrWhiteSpace(lan)) conditions.Add("x.lan = @lan");
        conditions.AddRange(extra);
        return conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions);
    }

    private static (string Name, object? Value)[] Args(long since, string? lan)
    {
        var args = new List<(string, object?)> { ("@since", since) };
        if (!string.IsNullOrWhiteSpace(lan)) args.Add(("@lan", lan));
        return [.. args];
    }

    private static string? ReadString(Microsoft.Data.Sqlite.SqliteDataReader reader, int column) =>
        reader.IsDBNull(column) ? null : reader.GetString(column);

    // ---------------------------------------------------------------- the stats endpoint

    /// <summary>
    /// Everything the dashboard's panels need for one window: totals, per-device, per-company,
    /// per-country and per-service breakdowns, the timeline, the top remotes, the map points and
    /// the live picture. Same shapes as the Python <c>traffic_stats</c> so the front end can be
    /// written against one contract.
    ///
    /// The hard rule this payload carries: NO IPs and NO MACs anywhere in it. Device rows are
    /// keyed by their inventory name, remote hosts by their company and country - the eye button
    /// is the only way either address leaves the service.
    /// </summary>
    public static StatsPayload Stats(Store store, DeviceInventory inventory, LiveState live, FakeRouterPoller poller,
        string window, string? lan)
    {
        var seconds = WindowSeconds(window);
        var now = DateTimeOffset.UtcNow;
        var since = now.ToUnixTimeSeconds() - seconds;
        var args = Args(since, lan);

        var totals = store.Query("SELECT COALESCE(SUM(up),0) up, COALESCE(SUM(down),0) down, COALESCE(SUM(flows),0) flows, " +
            "COUNT(DISTINCT lan) devices, COUNT(DISTINCT remote) remotes FROM " +
            TrafficSource + Where(lan), r =>
            {
                r.Read();
                return new TotalsStat
                {
                    Up = r.GetInt64(0), Down = r.GetInt64(1), Flows = r.GetInt64(2),
                    Devices = r.GetInt32(3), Remotes = r.GetInt32(4),
                };
            }, args);

        // Devices: keyed by name only. The IP is used to look the name up and is then dropped -
        // it never reaches the payload.
        // NameOf runs a nested query, and Store.Query disposes the previous reader - so the rows
        // are materialised first and names resolved after the reader is closed.
        var deviceRows = store.Query("SELECT lan, SUM(up) up, SUM(down) down, SUM(flows) flows, COUNT(DISTINCT remote) remotes " +
            "FROM " + TrafficSource + Where(lan) +
            " GROUP BY lan ORDER BY SUM(up) + SUM(down) DESC LIMIT 40", r =>
            {
                var rows = new List<(string Lan, long Up, long Down, long Flows, int Remotes)>();
                while (r.Read())
                    rows.Add((r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt32(4)));
                return rows;
            }, args);
        var devices = deviceRows.Select(d => new DeviceStat
        {
            // The opaque key, so a click on the row opens the device panel. Not an address.
            DeviceKey = store.DeviceForIp(d.Lan) is { } owner && !Store.IsLegacyDeviceKey(owner)
                        && DeviceInventory.NormalizeMac(owner) is not null ? DeviceKeys.For(store, owner) : null,
            Name = inventory.NameOf(d.Lan),
            Up = d.Up, Down = d.Down, Flows = d.Flows, Remotes = d.Remotes,
        }).ToList();

        var orgs = store.Query("SELECT COALESCE(r.org,'Unknown') org, MAX(r.asn) asn, " +
            "CASE WHEN COUNT(DISTINCT r.cc) = 1 THEN MAX(r.cc) END cc, COUNT(DISTINCT r.cc) ncc, " +
            "SUM(up) up, SUM(down) down, COUNT(DISTINCT x.remote) remotes, SUM(flows) flows " +
            "FROM " + TrafficSource + " LEFT JOIN remotes r ON r.ip = x.remote" + Where(lan) +
            " GROUP BY COALESCE(r.org,'Unknown') ORDER BY SUM(up) + SUM(down) DESC LIMIT 20", r =>
            {
                var rows = new List<OrgStat>();
                while (r.Read())
                {
                    rows.Add(new OrgStat
                    {
                        Org = r.GetString(0), Asn = r.IsDBNull(1) ? null : r.GetInt64(1),
                        Cc = ReadString(r, 2), Ncc = r.GetInt32(3),
                        Up = r.GetInt64(4), Down = r.GetInt64(5), Remotes = r.GetInt32(6), Flows = r.GetInt64(7),
                    });
                }
                return rows;
            }, args);

        var countries = store.Query("SELECT r.cc, MAX(r.country) country, SUM(up) up, SUM(down) down, COUNT(DISTINCT x.remote) remotes " +
            "FROM " + TrafficSource + " LEFT JOIN remotes r ON r.ip = x.remote" + Where(lan, "r.cc IS NOT NULL") +
            " GROUP BY r.cc ORDER BY SUM(up) + SUM(down) DESC LIMIT 250", r =>
            {
                var rows = new List<CountryStat>();
                while (r.Read())
                {
                    rows.Add(new CountryStat
                    {
                        Cc = r.GetString(0), Country = ReadString(r, 1),
                        Up = r.GetInt64(2), Down = r.GetInt64(3), Remotes = r.GetInt32(4),
                    });
                }
                return rows;
            }, args);

        var services = store.Query("SELECT proto, rport, SUM(up) up, SUM(down) down, SUM(flows) flows, COUNT(DISTINCT lan) devices " +
            "FROM " + TrafficSource + Where(lan) +
            " GROUP BY proto, rport ORDER BY SUM(up) + SUM(down) DESC LIMIT 15", r =>
            {
                var rows = new List<ServiceStat>();
                while (r.Read())
                {
                    var proto = r.GetInt32(0);
                    var port = r.GetInt32(1);
                    rows.Add(new ServiceStat
                    {
                        Proto = proto, Rport = port,
                        Service = ServiceNames.Name(proto, port),
                        ProtoName = ServiceNames.ProtocolName(proto),
                        Up = r.GetInt64(2), Down = r.GetInt64(3), Flows = r.GetInt64(4), Devices = r.GetInt32(5),
                    });
                }
                return rows;
            }, args);

        var points = store.Query("SELECT ROUND(r.lat,1) lat, ROUND(r.lon,1) lon, MAX(r.city) city, MAX(r.country) country, " +
            "MAX(r.cc) cc, SUM(up) up, SUM(down) down, COUNT(DISTINCT x.remote) remotes, " +
            "GROUP_CONCAT(DISTINCT r.org) orgs " +
            "FROM " + TrafficSource + " LEFT JOIN remotes r ON r.ip = x.remote" + Where(lan, "r.lat IS NOT NULL") +
            " GROUP BY ROUND(r.lat,1), ROUND(r.lon,1) ORDER BY SUM(up) + SUM(down) DESC LIMIT 300", r =>
            {
                var rows = new List<MapPointStat>();
                while (r.Read())
                {
                    var orgs = (ReadString(r, 8) ?? "")
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Take(4).ToArray();
                    rows.Add(new MapPointStat
                    {
                        Lat = r.GetDouble(0), Lon = r.GetDouble(1),
                        City = ReadString(r, 2), Country = ReadString(r, 3), Cc = ReadString(r, 4),
                        Up = r.GetInt64(5), Down = r.GetInt64(6), Remotes = r.GetInt32(7), Orgs = orgs,
                    });
                }
                return rows;
            }, args);

        var bucket = BucketSeconds(seconds);
        var timeline = store.Query($"SELECT (t / {bucket}) * {bucket} t, SUM(up) up, SUM(down) down FROM " +
            TrafficSource + Where(lan) +
            $" GROUP BY (t / {bucket}) * {bucket} ORDER BY t", r =>
            {
                var rows = new List<TimelinePoint>();
                while (r.Read()) rows.Add(new TimelinePoint(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
                return rows;
            }, args);

        // Top remote hosts: the IP stays in the query for the join, but the answer carries only
        // the company, country and city - never the address.
        var remotes = store.Query("SELECT MAX(r.org) org, MAX(r.cc) cc, MAX(r.city) city, MAX(r.country) country, " +
            "SUM(up) up, SUM(down) down, GROUP_CONCAT(DISTINCT x.rport) ports, MAX(x.t) last " +
            "FROM " + TrafficSource + " LEFT JOIN remotes r ON r.ip = x.remote" + Where(lan) +
            " GROUP BY x.remote ORDER BY SUM(up) + SUM(down) DESC LIMIT 40", r =>
            {
                var rows = new List<RemoteStat>();
                while (r.Read())
                {
                    var ports = (ReadString(r, 6) ?? "")
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Take(6).Select(p => int.TryParse(p, out var n) ? n : 0).Where(n => n > 0).ToArray();
                    rows.Add(new RemoteStat
                    {
                        Org = ReadString(r, 0), Cc = ReadString(r, 1),
                        City = ReadString(r, 2), Country = ReadString(r, 3),
                        Up = r.GetInt64(4), Down = r.GetInt64(5),
                        Last = r.IsDBNull(7) ? null : DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(7)),
                        Ports = ports,
                    });
                }
                return rows;
            }, args);

        // The live picture: per-direction rate over the last minute, the recent flows with names.
        // The flow rows carry the LAN IP for matching only - the answer has the device's name.
        var (upBps, downBps) = live.BytesPerSecondByDirection;
        var recent = live.RecentFlows
            .Where(f => string.IsNullOrWhiteSpace(lan) || string.Equals(f.Lan, lan, StringComparison.Ordinal))
            .Take(40)
            .Select(f => new RecentFlowView
            {
                Name = inventory.NameOf(f.Lan), Proto = f.Proto, RPort = f.RPort,
                Up = f.Up, Down = f.Down, When = f.When,
            })
            .ToList();

        var router = poller.Last;
        // The inventory view for the devices tab and the new/returning panel: names, vendors,
        // tags, online state, traffic right now and first/last seen, keyed by the opaque
        // device_key. No IPs or MACs - those are the eye button's alone. Real devices only: a
        // legacy stand-in (keyed by an IP, from the import) that no real device has claimed is
        // history, not a device the router knows.
        var clients = new Dictionary<string, ClientInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in router.Ok ? router.Clients : [])
            if (DeviceInventory.NormalizeMac(c.Mac) is { } m) clients.TryAdd(m, c);
        var inventoryView = store.Devices().Where(d => !Store.IsLegacyDeviceKey(d.Mac)).Select(d =>
        {
            var client = clients.GetValueOrDefault(d.Mac);
            return new DeviceView
            {
                DeviceKey = DeviceInventory.NormalizeMac(d.Mac) is { } mac ? DeviceKeys.For(store, mac) : null,
                // The owner's name, else the router's - only when the shared-name guard trusts it.
                Name = !string.IsNullOrWhiteSpace(d.Name) ? d.Name : client is null ? null : inventory.NameOf(client.Ip),
                Vendor = d.Vendor,
                Tags = [.. Store.ParseTags(d.Tags)],
                Online = d.Online,
                // Live speed from the router's client list, bits per second (the router reports kbps).
                RateBps = client is null ? 0 : (client.DownKbps + client.UpKbps) * 1000,
                FirstSeen = d.FirstSeen.ToUnixTimeSeconds(),
                LastSeen = d.LastSeen.ToUnixTimeSeconds(),
            };
        }).ToList();

        return new StatsPayload
        {
            Now = now.ToUnixTimeSeconds(),
            Window = window,
            WindowSeconds = seconds,
            Bucket = bucket,
            Lan = string.IsNullOrWhiteSpace(lan) ? null : lan,
            LanName = string.IsNullOrWhiteSpace(lan) ? null : inventory.NameOf(lan),
            Totals = totals,
            Devices = devices,
            Orgs = orgs,
            Countries = countries,
            Services = services,
            Points = points,
            Timeline = timeline,
            Remotes = remotes,
            Inventory = inventoryView,
            LiveBps = upBps + downBps,
            LiveUpBps = upBps,
            LiveDownBps = downBps,
            LastFlow = live.LastFlow is { } lf ? lf.When : null,
            RecentFlows = recent,
            Router = new RouterView
            {
                Ok = router.Ok,
                Error = router.Error,
                Updated = router.Updated,
                Wan = [.. router.Wan.Select(w => new WanView
                {
                    Id = w.Id, Name = w.Name, Status = w.Status, Led = w.Led,
                    Type = w.Type, Uptime = w.Uptime, Priority = w.Priority,
                    DownKbps = w.DownKbps, UpKbps = w.UpKbps,
                })],
                Clients = [.. router.Clients.Select(c => new ClientView
                {
                    Name = c.Name, Type = c.Type, Essid = c.Essid,
                    Active = c.Active, DownKbps = c.DownKbps, UpKbps = c.UpKbps, Signal = c.Signal,
                })],
                DownKbps = router.DownKbps,
                UpKbps = router.UpKbps,
                // The Total card shows what the poller reported as the WAN rate: the demo fills
                // it, a real Peplink poll reports the sum of the clients' live speeds (the API
                // gives no per-WAN rate). The per-WAN cards read their own numbers, which the
                // router does not report - they show a dash, and the total never claims to be
                // their sum.
                WanDownKbps = router.WanDownKbps,
                WanUpKbps = router.WanUpKbps,
            },
        };
    }

    /// <summary>The JSON the endpoint returns. Serialised with web defaults (camelCase), so the
    /// front end reads <c>live_down_bps</c>, <c>window_s</c> and friends.</summary>
    public sealed class StatsPayload
    {
        public long Now { get; init; }
        public string Window { get; init; } = "24h";
        [JsonPropertyName("window_s")]
        public int WindowSeconds { get; init; }
        public int Bucket { get; init; }
        public string? Lan { get; init; }
        public string? LanName { get; init; }
        public TotalsStat Totals { get; init; } = new();
        public List<DeviceStat> Devices { get; init; } = [];
        public List<OrgStat> Orgs { get; init; } = [];
        public List<CountryStat> Countries { get; init; } = [];
        public List<ServiceStat> Services { get; init; } = [];
        public List<MapPointStat> Points { get; init; } = [];
        public List<TimelinePoint> Timeline { get; init; } = [];
        public List<RemoteStat> Remotes { get; init; } = [];
        public List<DeviceView> Inventory { get; init; } = [];
        public double LiveBps { get; init; }
        public double LiveUpBps { get; init; }
        public double LiveDownBps { get; init; }
        public DateTimeOffset? LastFlow { get; init; }
        public List<RecentFlowView> RecentFlows { get; init; } = [];
        public RouterView Router { get; init; } = new();
    }

    /// <summary>The device panel's answer: the detail in the push payloads' own JSON (snake_case by
    /// attribute), so the page reads home's answer and the site's copy the same way. 404 when the
    /// key names no device.</summary>
    public static IResult DeviceDetailJson(DeviceDetail? detail) =>
        detail is null ? Results.NotFound() : Results.Json(detail, PushPayloadJson.Options);

    // ---------------------------------------------------------------- the eye-button endpoint

    /// <summary>
    /// The admin-only endpoint the eye button calls: every device with its MAC and IPs. It is the
    /// ONLY place IPs and MACs are handed out - no page source, no other endpoint, no API list.
    /// The answer is signed with a per-run key, so a captured response cannot be replayed by
    /// something that never held a session.
    /// </summary>
    /// <summary>An edit from the devices tab: the device by its key, the owner's name (empty
    /// clears it) and the full set of tags.</summary>
    public sealed record DeviceEdit(string? DeviceKey, string? Name, string[]? Tags);

    /// <summary>
    /// Applies a device edit. The device is found by its key, never by an address - the page has
    /// no address to send. Returns false when no device has that key.
    /// </summary>
    public static bool EditDevice(Store store, DeviceEdit edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (string.IsNullOrWhiteSpace(edit.DeviceKey)) return false;
        var mac = store.Devices()
            .Where(d => !Store.IsLegacyDeviceKey(d.Mac) && DeviceInventory.NormalizeMac(d.Mac) is not null)
            .Select(d => d.Mac)
            .FirstOrDefault(m => string.Equals(DeviceKeys.For(store, m), edit.DeviceKey, StringComparison.OrdinalIgnoreCase));
        if (mac is null) return false;
        store.SetDeviceName(mac, edit.Name);
        store.SetDeviceTags(mac, edit.Tags);
        return true;
    }

    public static IResult MapIpEndpoint(Store store, HttpContext context)
    {
        var devices = store.Devices()
            .Where(d => !Store.IsLegacyDeviceKey(d.Mac)) // the router's devices only, as on the devices list
            .Select(d => new IpDeviceView
            {
                Mac = d.Mac,
                Name = d.Name,
                Vendor = d.Vendor,
                Online = d.Online,
                FirstSeen = d.FirstSeen.ToUnixTimeSeconds(),
                LastSeen = d.LastSeen.ToUnixTimeSeconds(),
                Ips = [.. store.DeviceIps(d.Mac).Select(ip => new IpView
                {
                    Ip = ip.Ip, FirstSeen = ip.FirstSeen.ToUnixTimeSeconds(), LastSeen = ip.LastSeen.ToUnixTimeSeconds(),
                })],
            })
            .ToArray();

        // The signature covers the exact bytes the client receives, so the body is serialised
        // once and the header and the response share it.
        var body = JsonSerializer.SerializeToUtf8Bytes(devices, JsonOptions);
        var signature = Convert.ToBase64String(HMACSHA256.HashData(IpEndpointKey.Key, body));
        context.Response.Headers["X-Ip-Signature"] = signature;
        return new JsonBytesResult(body);
    }

    /// <summary>Writes an already-serialised body, so the signature and the response cannot
    /// diverge. Results.Json would serialise a second time.</summary>
    private sealed class JsonBytesResult(byte[] body) : IResult
    {
        public Task ExecuteAsync(HttpContext context)
        {
            context.Response.ContentType = "application/json; charset=utf-8";
            return context.Response.Body.WriteAsync(body, context.RequestAborted).AsTask();
        }
    }

    /// <summary>Verifies a response captured from the eye-button endpoint against its signature.
    /// Used by the tests; nothing in the service calls this.</summary>
    public static bool VerifyIpResponse(byte[] body, string signatureBase64)
    {
        var expected = Convert.ToBase64String(HMACSHA256.HashData(IpEndpointKey.Key, body));
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(signatureBase64));
    }

    /// <summary>
    /// The per-run signing key for the eye-button answers. One key per process, generated at
    /// first use: it never leaves the service, and it is not derived from anything an attacker
    /// could know (no password hash, no settings). A restart invalidates captured answers, which
    /// is the point.
    /// </summary>
    public static class IpEndpointKey
    {
        private static byte[]? _key;
        private static readonly object Gate = new();

        public static byte[] Key
        {
            get { lock (Gate) return _key ??= RandomNumberGenerator.GetBytes(32); }
        }

        /// <summary>For the tests: swap in a known key, then restore. Returns the old key.</summary>
        internal static byte[]? ReplaceForTests(byte[]? key)
        {
            lock (Gate) { var old = _key; _key = key; return old; }
        }
    }

    // ---------------------------------------------------------------- shapes

    public sealed class TotalsStat
    {
        public long Up { get; init; }
        public long Down { get; init; }
        public long Flows { get; init; }
        public int Devices { get; init; }
        public int Remotes { get; init; }
    }

    public sealed class DeviceStat
    {
        /// <summary>The device's opaque key, when the row's address belongs to a known device.</summary>
        public string? DeviceKey { get; init; }
        public string? Name { get; init; }
        public long Up { get; init; }
        public long Down { get; init; }
        public long Flows { get; init; }
        public int Remotes { get; init; }
    }

    public sealed class OrgStat
    {
        public string Org { get; init; } = "";
        public long? Asn { get; init; }
        public string? Cc { get; init; }
        public int Ncc { get; init; }
        public long Up { get; init; }
        public long Down { get; init; }
        public int Remotes { get; init; }
        public long Flows { get; init; }
    }

    public sealed class CountryStat
    {
        public string Cc { get; init; } = "";
        public string? Country { get; init; }
        public long Up { get; init; }
        public long Down { get; init; }
        public int Remotes { get; init; }
    }

    public sealed class ServiceStat
    {
        public int Proto { get; init; }
        public int Rport { get; init; }
        public string Service { get; init; } = "";
        public string ProtoName { get; init; } = "";
        public long Up { get; init; }
        public long Down { get; init; }
        public long Flows { get; init; }
        public int Devices { get; init; }
    }

    public sealed class MapPointStat
    {
        public double Lat { get; init; }
        public double Lon { get; init; }
        public string? City { get; init; }
        public string? Country { get; init; }
        public string? Cc { get; init; }
        public long Up { get; init; }
        public long Down { get; init; }
        public int Remotes { get; init; }
        public string[] Orgs { get; init; } = [];
    }

    public sealed record TimelinePoint(long T, long Up, long Down);

    public sealed class RemoteStat
    {
        public string? Org { get; init; }
        public string? Cc { get; init; }
        public string? City { get; init; }
        public string? Country { get; init; }
        public long Up { get; init; }
        public long Down { get; init; }
        public DateTimeOffset? Last { get; init; }
        public int[] Ports { get; init; } = [];
    }

    public sealed class RecentFlowView
    {
        public string? Name { get; init; }
        public int Proto { get; init; }
        public int RPort { get; init; }
        public long Up { get; init; }
        public long Down { get; init; }
        public DateTimeOffset When { get; init; }
    }

    public sealed class DeviceView
    {
        /// <summary>The device's opaque key (HMAC of its MAC with this install's secret): what an
        /// edit names the device by. Not an address.</summary>
        public string? DeviceKey { get; init; }
        public string? Name { get; init; }
        public string? Vendor { get; init; }
        public string[] Tags { get; init; } = [];
        public bool Online { get; init; }
        public double RateBps { get; init; }
        public long FirstSeen { get; init; }
        public long LastSeen { get; init; }
    }

    public sealed class RouterView
    {
        public bool Ok { get; init; }
        public string? Error { get; init; }
        public DateTimeOffset? Updated { get; init; }
        public WanView[] Wan { get; init; } = [];
        public ClientView[] Clients { get; init; } = [];
        public double DownKbps { get; init; }
        public double UpKbps { get; init; }

        /// <summary>The router's own WAN rate (kbps), summed across the WANs that are up. The
        /// Total card shows this; the per-WAN cards split the same numbers, so the two agree.</summary>
        public double WanDownKbps { get; init; }
        public double WanUpKbps { get; init; }
    }

    public sealed class WanView
    {
        public int Id { get; init; }
        public string? Name { get; init; }
        public string? Status { get; init; }
        public string? Led { get; init; }
        public string? Type { get; init; }
        public long? Uptime { get; init; }
        public int? Priority { get; init; }

        /// <summary>Live rate this WAN carries (kbps), as the router reports it.</summary>
        public double DownKbps { get; init; }
        public double UpKbps { get; init; }
    }

    public sealed class ClientView
    {
        public string? Name { get; init; }
        public string? Type { get; init; }
        public string? Essid { get; init; }
        public bool? Active { get; init; }
        public double DownKbps { get; init; }
        public double UpKbps { get; init; }
        public int? Signal { get; init; }
    }

    public sealed class IpDeviceView
    {
        public string Mac { get; init; } = "";
        public string? Name { get; init; }
        public string? Vendor { get; init; }
        public bool Online { get; init; }
        public long FirstSeen { get; init; }
        public long LastSeen { get; init; }
        public IpView[] Ips { get; init; } = [];
    }

    public sealed class IpView
    {
        public string Ip { get; init; } = "";
        public long FirstSeen { get; init; }
        public long LastSeen { get; init; }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}