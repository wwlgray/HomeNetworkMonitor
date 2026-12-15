using System.Text.Json;
using System.Text.Json.Serialization;
using HomeNetworkMonitor.Web.Data;
using HomeNetworkMonitor.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace HomeNetworkMonitor.Web.Controllers;

/// <summary>
/// The network page, served from the tables home pushes into. The site never calls home:
/// everything here is read out of <see cref="HnmDbContext"/>. Signed-in only - the site has one
/// account, the admin - because the data includes home's location and every device on the network. The page HTML and its
/// scripts never carry an IP or a MAC; those come from <see cref="Reveal"/>, one value per
/// click. It answers at /network, and at /network/live, the address it had before the old
/// relay page was retired, so bookmarks keep working.
/// </summary>
[Authorize]
[TypeFilter(typeof(NetworkDatabaseFilter))]
[Route("network")]
[Route("network/live")]
public sealed class NetworkLiveController(HnmDbContext db, SiteSettings settings) : Controller
{
    /// <summary>The address the page's scripts call: /network/state, /network/api/stats and so
    /// on. /network/live answers the same paths.</summary>
    public const string BasePath = "/network";

    /// <summary>True for the page's script endpoints under /network or /network/live (state,
    /// stats, api/stats, api/link, api/device, reveal, history): an expired or missing session
    /// there must answer 401, not the sign-in redirect. The page itself (/network or
    /// /network/live, with or without the trailing slash) is a top-level navigation and keeps
    /// the redirect. Program.cs's cookie wiring calls this, and so does the test harness, so
    /// both use the same rule.</summary>
    public static bool IsLiveApiPath(Microsoft.AspNetCore.Http.PathString path)
    {
        if (!path.StartsWithSegments("/network", StringComparison.OrdinalIgnoreCase, out var rest)) return false;
        if (rest.StartsWithSegments("/live", StringComparison.OrdinalIgnoreCase, out var liveRest)) rest = liveRest;
        return rest.HasValue && rest.Value != "/";
    }

    /// <summary>The reveal endpoint's rate-limit policy, shared with Program.cs.</summary>
    public const string RevealRateLimitPolicy = "network-reveal";

    /// <summary>Older than this and the page says the picture is stale.</summary>
    private static readonly TimeSpan OfflineAfter = TimeSpan.FromSeconds(120);

    /// <summary>How far back the dashboard's window selector can go.</summary>
    private static readonly TimeSpan MaxWindow = TimeSpan.FromDays(30);

    /// <summary>What the window buttons mean, in seconds. The front end sends one of these
    /// keys; anything else gets the default day.</summary>
    private static readonly (string Key, TimeSpan Span)[] Windows =
    [
        ("1h", TimeSpan.FromHours(1)),
        ("6h", TimeSpan.FromHours(6)),
        ("24h", TimeSpan.FromDays(1)),
        ("7d", TimeSpan.FromDays(7)),
        ("30d", TimeSpan.FromDays(30)),
    ];

    /// <summary>The page itself. Administrators only, like every action on this controller;
    /// the view carries no data - it is the shell, the inline window.HNM copy and the
    /// offline banner, and everything else comes from the endpoints below.</summary>
    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-cache, no-store";
        ViewData["SiteTitle"] = await settings.GetAsync(SiteSettings.TitleKey, ct);
        // The map's home point, for this signed-in page only (a meta tag js/site-config.js reads).
        ViewData["HomeLocation"] = (await SiteHomeLocation.EffectiveAsync(db, ct)).Location;
        return View();
    }

    /// <summary>The newest snapshot, plus whether it is fresh. This is what the page's
    /// offline banner and "as of" time read. Address-free by construction: the snapshot
    /// carries none, and this never touches the address table.</summary>
    [HttpGet("state")]
    public async Task<IActionResult> State(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-cache, no-store";
        var newest = await db.NetworkSnapshots
            .Include(s => s.Wan)
            .Include(s => s.DeviceRows)
            .Include(s => s.Orgs)
            .Include(s => s.Points)
            .Include(s => s.Timeline)
            .OrderByDescending(s => s.SnapshotID_PK)
            .FirstOrDefaultAsync(ct);
        // The history button's status line: how many requests home has not answered yet,
        // and when it last answered one.
        var historyPending = await db.NetworkHistoryRequests.CountAsync(h => h.Filled_Date == null, ct);
        var lastFilled = await db.NetworkHistoryRequests.Where(h => h.Filled_Date != null)
            .MaxAsync(h => (DateTime?)h.Filled_Date, ct);
        DateTime? lastFilledUtc = lastFilled is null ? null : DateTime.SpecifyKind(lastFilled.Value, DateTimeKind.Utc);
        if (newest is null)
        {
            return Json(new LiveState { AsOf = null, Offline = true, HistoryPending = historyPending, HistoryLastFilled = lastFilledUtc });
        }
        // Taken_Date is stored UTC (the push endpoint writes UtcNow); Kind Unspecified is
        // the default for values read back out of SQL Server, so pin it before comparing.
        // AsOf goes out pinned too, so it serializes with a Z and the browser's "N min ago"
        // is not off by the viewer's UTC offset.
        var takenUtc = DateTime.SpecifyKind(newest.Taken_Date, DateTimeKind.Utc);
        var age = DateTime.UtcNow - takenUtc;
        return Json(new LiveState
        {
            AsOf = takenUtc,
            Offline = age > OfflineAfter,
            HistoryPending = historyPending,
            HistoryLastFilled = lastFilledUtc,
            Router = newest.Router,
            RouterOk = newest.RouterOk,
            RouterError = newest.RouterError,
            WanDownKbps = newest.WanDownKbps,
            WanUpKbps = newest.WanUpKbps,
            LiveUpBps = newest.LiveUpBps,
            LiveDownBps = newest.LiveDownBps,
            UpBytes = newest.UpBytes,
            DownBytes = newest.DownBytes,
            Flows = newest.Flows,
            DeviceCount = newest.DeviceCount,
            Remotes = newest.RemoteCount,
            Blocked = newest.BlockedCount,
            Wan = newest.Wan.Select(w => new LiveWan
            {
                Id = w.WanId,
                Name = w.Name,
                Status = w.Status,
                Led = w.Led,
                // The WAN's own address is public - it is already on the page at home -
                // so it crosses. It is not a LAN address.
                Ip = w.Ip,
                DownKbps = w.DownKbps,
                UpKbps = w.UpKbps,
            }).ToList(),
            Devices = newest.DeviceRows.Select(d => new LiveDevice
            {
                DeviceKey = d.DeviceKey,
                Name = d.Name,
                UpBytes = d.UpBytes,
                DownBytes = d.DownBytes,
                Flows = d.Flows,
                Remotes = d.Remotes,
                Online = d.Online,
            }).ToList(),
            Orgs = newest.Orgs.Select(o => new LiveOrg
            {
                Org = o.Org,
                Country = o.Country,
                UpBytes = o.UpBytes,
                DownBytes = o.DownBytes,
                Flows = o.Flows,
                Remotes = o.Remotes,
            }).ToList(),
            Points = newest.Points.Select(p => new LivePoint
            {
                Lat = p.Lat,
                Lon = p.Lon,
                Country = p.Country,
                City = p.City,
                Org = p.Org,
                UpBytes = p.UpBytes,
                DownBytes = p.DownBytes,
                Remotes = p.Remotes,
            }).ToList(),
            Timeline = newest.Timeline.Select(b => new LiveBucket
            {
                T = b.T,
                UpBytes = b.UpBytes,
                DownBytes = b.DownBytes,
            }).ToList(),
        });
    }

    /// <summary>The charts' data for the window the buttons ask for ("1h", "6h", "24h",
    /// "7d", "30d"; anything else gets the default day): the rollups inside the range,
    /// oldest first, with their per-device and per-company rows. Address-free by
    /// construction: rollups carry none, and this never touches the address table.</summary>
    [HttpGet("stats")]
    public async Task<IActionResult> Stats(string? window, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-cache, no-store";
        var key = (window ?? "24h").ToLowerInvariant();
        // An unknown key gets the default day. FirstOrDefault on the tuple array would hand
        // back a zero span (an empty chart), so check the match explicitly.
        if (!Windows.Any(w => w.Key == key)) key = "24h";
        var span = Windows.First(w => w.Key == key).Span;
        var since = DateTime.UtcNow - span;

        var rollups = await db.NetworkRollups
            .Where(r => r.WindowStart_Date >= since)
            .OrderBy(r => r.WindowStart_Date)
            .Include(r => r.DeviceRows)
            .Include(r => r.Orgs)
            .ToListAsync(ct);

        // One curve point per rollup window: the chart's x axis is the window start, its
        // bars are the window's bytes.
        var timeline = rollups.Select(r => new LiveBucket
        {
            T = new DateTimeOffset(DateTime.SpecifyKind(r.WindowStart_Date, DateTimeKind.Utc)).ToUnixTimeSeconds(),
            UpBytes = r.UpBytes,
            DownBytes = r.DownBytes,
        }).ToList();

        // Devices and companies, summed across the window so the panels are one list.
        // Devices group by the device key, not the name: two devices can share a name
        // (a phone and a tablet both called "iPhone"), and the eye button needs one
        // key per row. Rows pushed before the key existed group by name instead.
        var devices = rollups.SelectMany(r => r.DeviceRows)
            .GroupBy(d => d.DeviceKey ?? "name:" + d.Name)
            .Select(g => new LiveDevice
            {
                DeviceKey = g.Key.StartsWith("name:", StringComparison.Ordinal) ? null : g.Key,
                Name = g.Key.StartsWith("name:", StringComparison.Ordinal) ? g.Key[5..] : g.Select(d => d.Name).FirstOrDefault(),
                UpBytes = g.Sum(d => d.UpBytes),
                DownBytes = g.Sum(d => d.DownBytes),
                Flows = g.Sum(d => d.Flows),
                Remotes = g.Sum(d => d.Remotes),
            })
            .OrderByDescending(d => d.UpBytes + d.DownBytes)
            .ToList();
        var orgs = rollups.SelectMany(r => r.Orgs).GroupBy(o => o.Org)
            .Select(g => new LiveOrg
            {
                Org = g.Key,
                Country = g.Select(o => o.Country).Distinct().Count() == 1 ? g.Select(o => o.Country).First() : null,
                UpBytes = g.Sum(o => o.UpBytes),
                DownBytes = g.Sum(o => o.DownBytes),
                Flows = g.Sum(o => o.Flows),
                Remotes = g.Sum(o => o.Remotes),
            })
            .OrderByDescending(o => o.UpBytes + o.DownBytes)
            .ToList();

        return Json(new LiveStats { Window = key, Since = since, Timeline = timeline, Devices = devices, Orgs = orgs });
    }

    /// <summary>The home service's /api/stats shape, built from what home pushed, so the
    /// dashboard front end (the RCL's dashboard.js, with HNM.api = "/network/live") runs
    /// here unchanged. The newest snapshot gives the live picture (router, WANs, rates, map
    /// points, who is online); the rollups give the window's history (timeline, devices,
    /// companies, countries), with the snapshot's per-minute buckets covering the stretch
    /// after the last rollup. Services, remote hosts and map points are summed over the
    /// window's rollups the same way (the snapshot's own rows when no rollup falls inside
    /// it). Remote hosts are company, place and ports under an opaque key - home never
    /// sends their address. Address-free by construction: device rows carry the opaque
    /// device key only, and this never touches the address table.</summary>
    [HttpGet("api/stats")]
    public async Task<IActionResult> DashboardStats(string? window, CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-cache, no-store";
        var key = (window ?? "24h").ToLowerInvariant();
        if (!Windows.Any(w => w.Key == key)) key = "24h";
        var span = Windows.First(w => w.Key == key).Span;
        var nowUtc = DateTime.UtcNow;
        var since = nowUtc - span;
        static long Unix(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds();

        var snap = await db.NetworkSnapshots.AsNoTracking()
            .Include(s => s.Wan).Include(s => s.DeviceRows).Include(s => s.Orgs)
            .Include(s => s.Points).Include(s => s.Timeline)
            .Include(s => s.Services).Include(s => s.Remotes)
            .AsSplitQuery()
            .OrderByDescending(s => s.SnapshotID_PK)
            .FirstOrDefaultAsync(ct);
        var rollups = await db.NetworkRollups.AsNoTracking()
            .Where(r => r.WindowStart_Date >= since)
            .OrderBy(r => r.WindowStart_Date)
            .Include(r => r.DeviceRows).Include(r => r.Orgs)
            .Include(r => r.Points).Include(r => r.Services).Include(r => r.Remotes)
            .AsSplitQuery()
            .ToListAsync(ct);

        // Timeline: one point per rollup, then the snapshot's minute buckets after the last
        // rollup ends (or across the whole window when no rollup falls inside it).
        var timeline = rollups.Select(r => new { t = Unix(r.WindowStart_Date), up = r.UpBytes, down = r.DownBytes }).ToList();
        var coveredUntil = rollups.Count == 0 ? Unix(since)
            : rollups.Max(r => Unix(r.WindowStart_Date) + r.WindowSeconds);
        var bucket = rollups.Count > 0 ? rollups[0].WindowSeconds : 60;
        if (snap is not null)
        {
            // Folded into the rollups' bucket size, so an hourly chart does not end in a run
            // of one-minute points that read as a collapse.
            timeline.AddRange(snap.Timeline.Where(b => b.T >= coveredUntil && b.T >= Unix(since))
                .GroupBy(b => b.T / bucket * bucket)
                .OrderBy(g => g.Key)
                .Select(g => new { t = g.Key, up = g.Sum(b => b.UpBytes), down = g.Sum(b => b.DownBytes) }));
        }

        // Devices and companies over the window. A window too short for any rollup falls
        // back to the snapshot's own rows, so the panels are never empty while home is up.
        var useSnapshotRows = rollups.Count == 0 && snap is not null;
        var devices = useSnapshotRows
            ? snap!.DeviceRows.Select(d => (Key: d.DeviceKey, Name: d.Name, UpBytes: d.UpBytes, DownBytes: d.DownBytes, Flows: d.Flows, Remotes: d.Remotes)).ToList()
            : rollups.SelectMany(r => r.DeviceRows)
                .GroupBy(d => d.DeviceKey ?? "name:" + d.Name)
                .Select(g => (Key: g.First().DeviceKey, Name: g.First().Name, UpBytes: g.Sum(d => d.UpBytes), DownBytes: g.Sum(d => d.DownBytes), Flows: g.Sum(d => d.Flows), Remotes: g.Max(d => d.Remotes)))
                .ToList();
        var orgs = useSnapshotRows
            ? snap!.Orgs.Select(o => (Org: o.Org, Country: o.Country, CountryName: o.CountryName, Asn: o.Asn, UpBytes: o.UpBytes, DownBytes: o.DownBytes, Flows: o.Flows, Remotes: o.Remotes)).ToList()
            : rollups.SelectMany(r => r.Orgs).GroupBy(o => o.Org)
                .Select(g => (Org: g.Key, Country: g.Select(o => o.Country).FirstOrDefault(c => c != null),
                    CountryName: g.Select(o => o.CountryName).FirstOrDefault(c => c != null), Asn: g.Select(o => o.Asn).FirstOrDefault(a => a != null),
                    UpBytes: g.Sum(o => o.UpBytes), DownBytes: g.Sum(o => o.DownBytes), Flows: g.Sum(o => o.Flows), Remotes: g.Max(o => o.Remotes)))
                .ToList();

        // Services, map points and remote hosts over the window, the same way: summed across
        // the rollups, or the snapshot's own rows when no rollup falls inside the window.
        var serviceRows = useSnapshotRows ? snap!.Services.Cast<NetworkServiceRow>() : rollups.SelectMany(r => r.Services);
        var services = serviceRows.GroupBy(s => (s.Proto, s.Rport))
            .Select(g => new
            {
                proto = g.Key.Proto, rport = g.Key.Rport,
                service = g.Select(s => s.Service).FirstOrDefault(n => n != null) ?? "",
                proto_name = g.Select(s => s.ProtoName).FirstOrDefault(n => n != null) ?? g.Key.Proto.ToString(System.Globalization.CultureInfo.InvariantCulture),
                up = g.Sum(s => s.UpBytes), down = g.Sum(s => s.DownBytes), flows = g.Sum(s => s.Flows),
                devices = g.Max(s => s.Devices),
            })
            .OrderByDescending(s => s.up + s.down).Take(15).ToList();
        var pointRows = useSnapshotRows || rollups.All(r => r.Points.Count == 0)
            ? (snap?.Points ?? []).Select(p => (p.Lat, p.Lon, p.City, p.Country, p.CountryName, p.Org, p.UpBytes, p.DownBytes, p.Remotes))
            : rollups.SelectMany(r => r.Points).Select(p => (p.Lat, p.Lon, p.City, p.Country, p.CountryName, p.Org, p.UpBytes, p.DownBytes, p.Remotes));
        var points = pointRows.GroupBy(p => (p.Lat, p.Lon))
            .Select(g => new
            {
                lat = g.Key.Lat, lon = g.Key.Lon,
                city = g.Select(p => p.City).FirstOrDefault(c => c != null),
                country = g.Select(p => p.CountryName).FirstOrDefault(c => c != null),
                cc = g.Select(p => p.Country).FirstOrDefault(c => c != null),
                up = g.Sum(p => p.UpBytes), down = g.Sum(p => p.DownBytes), remotes = g.Max(p => p.Remotes),
                orgs = g.Where(p => p.Org != null).GroupBy(p => p.Org!).OrderByDescending(o => o.Sum(p => p.UpBytes + p.DownBytes))
                    .Select(o => o.Key).Take(4).ToArray(),
            })
            .OrderByDescending(p => p.up + p.down).Take(300).ToList();
        var remoteRows = useSnapshotRows ? snap!.Remotes.Cast<NetworkRemoteRow>() : rollups.SelectMany(r => r.Remotes);
        var remotes = remoteRows.GroupBy(r => r.RemoteKey)
            .Select(g => new
            {
                org = g.Select(r => r.Org).FirstOrDefault(v => v != null),
                cc = g.Select(r => r.Country).FirstOrDefault(v => v != null),
                city = g.Select(r => r.City).FirstOrDefault(v => v != null),
                country = g.Select(r => r.CountryName).FirstOrDefault(v => v != null),
                up = g.Sum(r => r.UpBytes), down = g.Sum(r => r.DownBytes),
                last = g.Max(r => r.LastSeen) is long t ? DateTimeOffset.FromUnixTimeSeconds(t) : (DateTimeOffset?)null,
                ports = g.SelectMany(r => (r.Ports ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
                    .Select(p => int.TryParse(p, out var n) ? n : 0).Where(n => n > 0).Distinct().Take(6).ToArray(),
            })
            .OrderByDescending(r => r.up + r.down).Take(40).ToList();

        // Inventory: every device key seen in the last 30 days, online if the newest fresh
        // snapshot says so. First and last seen come from the rollups (and the snapshot).
        var monthAgo = nowUtc - MaxWindow;
        // A plain join, not SelectMany over the navigation: that one needs SQL APPLY, which
        // SQLite does not have, and the whole dashboard answered 500 there.
        var seen = await (
                from d in db.Set<NetworkRollupDevice>().AsNoTracking()
                join r in db.NetworkRollups.AsNoTracking() on d.RollupID equals r.RollupID_PK
                where r.WindowStart_Date >= monthAgo && d.DeviceKey != null
                select new { Key = d.DeviceKey!, d.Name, r.WindowStart_Date })
            .GroupBy(x => x.Key)
            .Select(g => new
            {
                Key = g.Key,
                Name = g.Max(x => x.Name),
                First = g.Min(x => x.WindowStart_Date),
                Last = g.Max(x => x.WindowStart_Date),
            })
            .ToListAsync(ct);
        var fresh = snap is not null && nowUtc - DateTime.SpecifyKind(snap.Taken_Date, DateTimeKind.Utc) <= OfflineAfter;
        var onlineKeys = fresh
            ? snap!.DeviceRows.Where(d => d.Online == true && d.DeviceKey != null).Select(d => d.DeviceKey!).ToHashSet()
            : [];
        // Vendor, tags and live speed come from the newest snapshot's row for the device.
        var described = (snap?.DeviceRows ?? []).Where(d => d.DeviceKey != null)
            .GroupBy(d => d.DeviceKey!).ToDictionary(g => g.Key, g => g.First());
        string? VendorOf(string key) => described.TryGetValue(key, out var d) ? d.Vendor : null;
        string[] TagsOf(string key) => described.TryGetValue(key, out var d) && d.Tags is { Length: > 0 } t
            ? t.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        double RateOf(string key) => onlineKeys.Contains(key) && described.TryGetValue(key, out var d) ? d.RateBps ?? 0 : 0;
        // First seen is home's inventory value when the snapshot carries it. Without it the
        // earliest rollup is the best the site has (a lower bound inside 30 days), and a device
        // with neither has an unknown first sighting - never "now": a quiet device that has sat on
        // the network for weeks would otherwise show as new on every refresh.
        long? HomeFirstSeen(string key) => described.TryGetValue(key, out var d) ? d.FirstSeenUnix : null;
        var inventory = seen.Select(s => new
            {
                device_key = s.Key,
                name = s.Name,
                vendor = VendorOf(s.Key),
                tags = TagsOf(s.Key),
                online = onlineKeys.Contains(s.Key),
                rate_bps = RateOf(s.Key),
                first_seen = (long?)(HomeFirstSeen(s.Key) ?? Unix(s.First)),
                last_seen = onlineKeys.Contains(s.Key) ? Unix(snap!.Taken_Date) : Unix(s.Last.AddHours(1)),
            })
            .Concat((snap?.DeviceRows ?? []).Where(d => d.DeviceKey != null && seen.All(s => s.Key != d.DeviceKey))
                .Select(d => new
                {
                    device_key = d.DeviceKey!,
                    name = d.Name,
                    vendor = VendorOf(d.DeviceKey!),
                    tags = TagsOf(d.DeviceKey!),
                    online = onlineKeys.Contains(d.DeviceKey!),
                    rate_bps = RateOf(d.DeviceKey!),
                    first_seen = HomeFirstSeen(d.DeviceKey!),
                    last_seen = Unix(snap!.Taken_Date),
                }))
            .OrderByDescending(d => d.online).ThenBy(d => d.name)
            .ToList();

        var payload = new
        {
            now = Unix(nowUtc),
            window = key,
            window_s = (int)span.TotalSeconds,
            bucket,
            totals = new
            {
                up = timeline.Sum(p => p.up),
                down = timeline.Sum(p => p.down),
                flows = useSnapshotRows ? snap!.Flows : rollups.Sum(r => r.Flows),
                devices = devices.Count,
                remotes = useSnapshotRows ? snap!.RemoteCount : rollups.Select(r => r.RemoteCount).DefaultIfEmpty().Max(),
            },
            devices = devices.OrderByDescending(d => d.UpBytes + d.DownBytes)
                .Select(d => new { device_key = d.Key, name = d.Name, up = d.UpBytes, down = d.DownBytes, flows = d.Flows, remotes = d.Remotes }),
            orgs = orgs.OrderByDescending(o => o.UpBytes + o.DownBytes).Take(20)
                .Select(o => new { org = o.Org, asn = o.Asn, cc = o.Country, ncc = o.Country is null ? 0 : 1, up = o.UpBytes, down = o.DownBytes, remotes = o.Remotes, flows = o.Flows }),
            countries = orgs.Where(o => o.Country != null).GroupBy(o => o.Country!)
                .Select(g => new { cc = g.Key, country = g.Select(o => o.CountryName).FirstOrDefault(n => n != null), up = g.Sum(o => o.UpBytes), down = g.Sum(o => o.DownBytes), remotes = g.Sum(o => o.Remotes) })
                .OrderByDescending(c => c.up + c.down),
            services,
            points,
            timeline,
            remotes,
            inventory,
            live_bps = fresh ? snap!.LiveUpBps + snap.LiveDownBps : 0,
            live_up_bps = fresh ? snap!.LiveUpBps : 0,
            live_down_bps = fresh ? snap!.LiveDownBps : 0,
            recent_flows = Array.Empty<object>(),
            router = snap is null ? null : new
            {
                ok = snap.RouterOk,
                error = snap.RouterError,
                updated = DateTime.SpecifyKind(snap.Taken_Date, DateTimeKind.Utc),
                wan = snap.Wan.OrderBy(w => w.WanId).Select(w => new
                {
                    // A stale snapshot's WAN state is history, not news: grey dot, and the
                    // status says it is the last one home reported.
                    id = w.WanId, name = w.Name,
                    status = fresh ? w.Status : $"last known: {w.Status}",
                    led = fresh ? w.Led : "gray",
                    type = w.Type,
                    uptime = fresh ? w.Uptime : null,
                    down_kbps = fresh ? w.DownKbps : 0, up_kbps = fresh ? w.UpKbps : 0,
                }),
                // Who is online, by name only: the "Devices online" card counts these. The
                // snapshot does not say wired or wireless, so no type is claimed.
                clients = fresh
                    ? snap.DeviceRows.Where(d => d.Online == true).Select(d => new { name = d.Name, type = d.ConnType, active = true }).ToArray()
                    : [],
                down_kbps = fresh ? snap.WanDownKbps : 0,
                up_kbps = fresh ? snap.WanUpKbps : 0,
                wan_down_kbps = fresh ? snap.WanDownKbps : 0,
                wan_up_kbps = fresh ? snap.WanUpKbps : 0,
            },
        };
        return new JsonResult(payload, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        });
    }

    /// <summary>The link tab's windows and the bucket each is drawn in - the same as home's. Live
    /// (bucket 0) is the near-live readings home sends while someone watches.</summary>
    private static readonly (string Name, int Seconds, int Bucket)[] LinkWindows =
        [("live", NetworkLinkLive.LiveSeconds, 0), ("1h", 3600, 300), ("24h", 86400, 600), ("7d", 604800, 3600), ("30d", 2592000, 10800)];

    /// <summary>A radio whose newest reading is older than this shows as not answering. Home
    /// pushes the link every five minutes.</summary>
    private static readonly TimeSpan LinkStaleAfter = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The Link tab's data, in home's /api/link shape, built from the readings home pushed:
    /// each radio that has reported, its newest reading of both ends and a series for the
    /// window. A radio is "Radio A" or "Radio B" - no host name, no address. With no readings
    /// the answer says configured = false and the shared front end keeps the tab hidden.
    /// </summary>
    [HttpGet("api/link")]
    public async Task<IActionResult> Link(string? window, CancellationToken ct, string? viewing = null)
    {
        Response.Headers.CacheControl = "no-cache, no-store";
        // The tab says it is open: the next push answers carry the flag, and home sends the link
        // every two seconds while it stays up.
        if (viewing == "1") NetworkLinkLive.MarkViewed(DateTimeOffset.UtcNow);
        var (name, seconds, bucket) = LinkWindows.FirstOrDefault(w => string.Equals(w.Name, window, StringComparison.OrdinalIgnoreCase)) is { Name: not null } hit
            ? hit : LinkWindows[2];
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var since = now - seconds;
        var rows = await db.NetworkLinkSamples.AsNoTracking().Where(l => l.T >= since).ToListAsync(ct);
        // The newest reading of each end, even when it is older than the window.
        var latest = await db.NetworkLinkSamples.AsNoTracking()
            .GroupBy(l => new { l.Radio, l.EndName })
            .Select(g => g.OrderByDescending(l => l.T).First())
            .ToListAsync(ct);
        // A near-live reading newer than the stored one wins: it is seconds old while watched.
        foreach (var radio in new[] { "a", "b" })
            foreach (var end in new[] { "local", "remote" })
            {
                if (NetworkLinkLive.Since(radio, end, 0) is not { Count: > 0 } liveEnds) continue;
                var newest = liveEnds[^1];
                var stored = latest.FirstOrDefault(l => l.Radio == radio && l.EndName == end);
                if (stored is not null && stored.T >= newest.T) continue;
                if (stored is not null) latest.Remove(stored);
                latest.Add(FromLive(newest));
            }

        static double? Avg(IEnumerable<double?> values) { var v = values.Where(x => x.HasValue).Select(x => x!.Value).ToList(); return v.Count == 0 ? null : v.Average(); }
        object View(NetworkLinkSample e) => new
        {
            end = e.EndName, source = e.Source, t = e.T,
            signal_dbm = e.SignalDbm, noise_dbm = e.NoiseDbm,
            margin_db = e.SignalDbm is { } sig && e.NoiseDbm is { } noise ? sig - noise : (double?)null,
            link_score = e.LinkScore, capacity_kbps = e.CapacityKbps, rx_kbps = e.RxKbps, tx_kbps = e.TxKbps,
            use_percent = e.RxKbps is { } rx && e.CapacityKbps is > 0 ? Math.Round(rx / e.CapacityKbps.Value * 100, 1) : (double?)null,
            tx_rate = e.TxRate, rx_rate = e.RxRate, frequency_mhz = e.FrequencyMhz, channel_mhz = e.ChannelMhz,
            distance_m = e.DistanceM, uptime_s = e.UptimeS, eth_mbps = e.EthMbps,
            eth_slow = e.EthMbps is > 0 and <= 100,
        };
        object Series(string radio, string end) => bucket == 0
            ? NetworkLinkLive.Since(radio, end, since).Select(e => new
            {
                t = e.T, signal_dbm = e.SignalDbm, noise_dbm = e.NoiseDbm,
                capacity_kbps = e.CapacityKbps, rx_kbps = e.RxKbps, tx_kbps = e.TxKbps,
            }).ToList()
            : (object)rows.Where(l => l.Radio == radio && l.EndName == end)
            .GroupBy(l => l.T / bucket * bucket).OrderBy(g => g.Key)
            .Select(g => new
            {
                t = g.Key, signal_dbm = Avg(g.Select(l => l.SignalDbm)), noise_dbm = Avg(g.Select(l => l.NoiseDbm)),
                capacity_kbps = Avg(g.Select(l => l.CapacityKbps)), rx_kbps = Avg(g.Select(l => l.RxKbps)), tx_kbps = Avg(g.Select(l => l.TxKbps)),
            })
            .ToList();

        var radios = latest.Select(l => l.Radio).Distinct().Order().Select(radio =>
        {
            var ends = latest.Where(l => l.Radio == radio).OrderBy(l => l.EndName == "local" ? 0 : 1).ToList();
            var newest = ends.Max(l => l.T);
            var ok = now - newest <= (long)LinkStaleAfter.TotalSeconds;
            return new
            {
                id = radio,
                label = $"Radio {radio.ToUpperInvariant()}",
                ok,
                source = ends.Select(l => l.Source).FirstOrDefault(v => v != null),
                error = ok ? null : "Home has not reported this radio for over 15 minutes.",
                certificate_changed = false,
                last_ok = (long?)newest,
                latest = ends.Select(View).ToList(),
                series = new Dictionary<string, object> { ["local"] = Series(radio, "local"), ["remote"] = Series(radio, "remote") },
                // The PTP Link cards' details, as home last sent them; never a MAC on the site.
                info = NetworkLinkLive.InfoOf(radio),
                mac_reveal = false,
            };
        }).ToList();

        return Json(new { window = name, bucket, configured = radios.Count > 0, radios });
    }

    /// <summary>
    /// The device panel, in home's /api/device shape: the newest detail home pushed for this
    /// device (speed now, Live / 1 hour / 24 hours, current connections), with the time it
    /// arrived. Asking puts the device on the watch list: the next push answers name it, and home
    /// sends its detail every few seconds while the panel keeps asking. Until the first one lands
    /// the answer is {pending: true}. Address-free: the device goes by its opaque key, remote
    /// hosts by their remote key, and this never touches the address table.
    /// </summary>
    [HttpGet("api/device")]
    public IActionResult Device(string? key)
    {
        Response.Headers.CacheControl = "no-cache, no-store";
        if (!HomeNetworkMonitor.Core.DeviceDetailLimits.IsDeviceKey(key)) return BadRequest();
        var now = DateTimeOffset.UtcNow;
        NetworkDeviceLive.MarkViewed(key!, now);
        if (NetworkDeviceLive.Get(key!) is not { } hit) return Json(new { pending = true, device_key = key });
        // The detail's own JSON (snake_case by attribute), plus when it arrived.
        var node = System.Text.Json.Nodes.JsonNode.Parse(HomeNetworkMonitor.Core.PushPayloadJson.Write(hit.Detail))!.AsObject();
        node["received_at"] = hit.At.UtcDateTime.ToString("O");
        return Content(node.ToJsonString(), "application/json");
    }

    /// <summary>The alert history, newest first: what is open now, and the last
    /// <paramref name="take"/> raises with when they cleared and whether they were mailed.
    /// Names only - an alert never carries a LAN address or a MAC.</summary>
    [HttpGet("api/alerts")]
    public async Task<IActionResult> Alerts(CancellationToken ct, int take = 100)
    {
        Response.Headers.CacheControl = "no-cache, no-store";
        take = Math.Clamp(take, 1, 500);
        var rows = await db.NetworkAlerts.AsNoTracking()
            .OrderByDescending(a => a.Raised_Date).ThenByDescending(a => a.NetworkAlertID_PK)
            .Take(take).ToListAsync(ct);
        static string? Utc(DateTime? d) => d is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc).ToString("O") : null;
        return Json(new
        {
            open = rows.Count(a => a.Cleared_Date == null),
            // The rules are home's: as home last reported them, changed here through home.
            rules = NetworkAlertRules.Rules ?? [],
            rules_editable = true,
            rules_pending = NetworkAlertRules.Rules is null,
            pending_changes = NetworkAlertRules.PendingCount,
            alerts = rows.Select(a => new
            {
                id = a.NetworkAlertID_PK, key = a.AlertKey, source = a.Source, rule = a.RuleName, severity = a.Severity,
                title = a.Title, detail = a.Detail, raised = Utc(a.Raised_Date), cleared = Utc(a.Cleared_Date),
                clear_detail = a.ClearDetail,
                mailed = Utc(a.RaiseEmail_Date), mail_note = a.RaiseEmailNote,
                recovery_mailed = Utc(a.ClearEmail_Date), recovery_mail_note = a.ClearEmailNote,
            }),
        });
    }

    /// <summary>The Health tab (the shared js/health.js): the newest view home pushed - key
    /// machines and Tailscale devices by name, the WANs, their data use and failover timeline -
    /// with when it arrived. Names only. Until home has pushed one: pending.</summary>
    [HttpGet("api/checks")]
    public IActionResult Checks()
    {
        Response.Headers.CacheControl = "no-cache, no-store";
        if (NetworkHealthLive.Get() is not { } hit) return Json(new { pending = true });
        var node = System.Text.Json.Nodes.JsonNode.Parse(HomeNetworkMonitor.Core.PushPayloadJson.Write(hit.View))!.AsObject();
        node["received_at"] = hit.At.UtcDateTime.ToString("O");
        return Content(node.ToJsonString(), "application/json");
    }

    /// <summary>A rule turned off or on, or snoozed, from the Alerts tab. Home owns the rules, so
    /// the change is queued and goes home with the next push answer; home's next alerts push shows
    /// it applied.</summary>
    [HttpPost("api/alerts/rules"), ValidateAntiForgeryToken, RequestSizeLimit(1024)]
    public IActionResult AlertRule([FromBody] HomeNetworkMonitor.Core.AlertRuleChange? change)
    {
        if (change is null || !NetworkAlertRules.Enqueue(change)) return BadRequest();
        return Json(new { ok = true, pending = true });
    }

    /// <summary>The status line at the top of the page (the shared js/status.js): the open
    /// alerts, the worst first and the newest first within a severity, and when the last verified
    /// push arrived. Same shape as home's /api/status. Names only.</summary>
    [HttpGet("api/status")]
    public async Task<IActionResult> Status(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-cache, no-store";
        var open = await db.NetworkAlerts.AsNoTracking().Where(a => a.Cleared_Date == null)
            .OrderByDescending(a => a.Raised_Date).Take(50).ToListAsync(ct);
        var lastPush = await db.NetworkPushNonces.MaxAsync(n => (DateTime?)n.Seen_Date, ct);
        static long Unix(DateTime d) => new DateTimeOffset(DateTime.SpecifyKind(d, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var line = new HomeNetworkMonitor.Core.StatusLine
        {
            Issues = [.. open.OrderBy(a => StatusRank(a.Severity)).Select(a => new HomeNetworkMonitor.Core.StatusIssue
            {
                Key = a.AlertKey, Rule = a.RuleName, Severity = a.Severity, Title = a.Title, Detail = a.Detail,
                Since = Unix(a.Raised_Date),
            })],
            LastReport = lastPush is { } p ? Unix(p) : null,
            LastReportLabel = "last push",
            Now = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        return Content(JsonSerializer.Serialize(line, HomeNetworkMonitor.Core.PushPayloadJson.Options), "application/json");
    }

    /// <summary>Worst first: critical, then warning, then anything else.</summary>
    internal static int StatusRank(string? severity) => severity switch { "critical" => 0, "warning" => 1, _ => 2 };

    private static NetworkLinkSample FromLive(HomeNetworkMonitor.Core.LinkEnd e) => new()
    {
        Radio = e.Radio, EndName = e.End, T = e.T, Source = e.Source,
        SignalDbm = e.SignalDbm, NoiseDbm = e.NoiseDbm, LinkScore = e.LinkScore,
        CapacityKbps = e.CapacityKbps, RxKbps = e.RxKbps, TxKbps = e.TxKbps,
        TxRate = e.TxRate, RxRate = e.RxRate, FrequencyMhz = e.FrequencyMhz, ChannelMhz = e.ChannelMhz,
        DistanceM = e.DistanceM, UptimeS = e.UptimeS, EthMbps = e.EthMbps,
    };

    /// <summary>One IP or MAC, per click. The page never carries them; this is the only
    /// way they leave the site, and only to the admin - the controller is [Authorize], and the
    /// admin is the site's only account. One value per call: the caller asks for the ip or the
    /// mac of one device, by its device key (the opaque per-install key home derives
    /// from the MAC - the key itself gives nothing away, and the MAC never rides the
    /// snapshot to be stolen here), and gets exactly that one value back. The address
    /// rows live in NetworkDeviceAddresses, which nothing else on the site reads.
    /// Rate-limited: an administrator clicks, a scraper walks.</summary>
    [HttpGet("reveal")]
    [EnableRateLimiting(RevealRateLimitPolicy)]
    public async Task<IActionResult> Reveal(string? kind, string? device, CancellationToken ct)
    {
        if (kind is not ("ip" or "mac") || string.IsNullOrWhiteSpace(device)) return BadRequest();
        var key = device.Trim().ToLowerInvariant();
        var row = await db.NetworkDeviceAddresses
            .FirstOrDefaultAsync(a => a.DeviceKey == key, ct);
        if (row is null) return NotFound();
        var value = kind == "ip" ? row.Ip : row.Mac;
        return Json(new { kind, device = key, value });
    }

    /// <summary>A request for an older range. The row waits for home: the push endpoint
    /// carries pending requests back to it, and home answers with a history rollup.</summary>
    [HttpPost("history"), ValidateAntiForgeryToken, RequestSizeLimit(4096)]
    public async Task<IActionResult> RequestHistory([FromForm] string? from, [FromForm] string? to, CancellationToken ct)
    {
        if (!DateTime.TryParse(from, out var fromDate) || !DateTime.TryParse(to, out var toDate)
            || fromDate >= toDate || toDate > DateTime.UtcNow
            || toDate - fromDate > MaxWindow)
        {
            return BadRequest();
        }
        db.NetworkHistoryRequests.Add(new NetworkHistoryRequest
        {
            RequestId = Guid.NewGuid().ToString(),
            From_Date = DateTime.SpecifyKind(fromDate, DateTimeKind.Utc),
            To_Date = DateTime.SpecifyKind(toDate, DateTimeKind.Utc),
            Requested_Date = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(ct);
        return Ok();
    }

    public sealed class LiveState
    {
        [JsonPropertyName("as_of")] public DateTime? AsOf { get; set; }
        [JsonPropertyName("offline")] public bool Offline { get; set; }
        [JsonPropertyName("history_pending")] public int HistoryPending { get; set; }
        [JsonPropertyName("history_last_filled")] public DateTime? HistoryLastFilled { get; set; }
        [JsonPropertyName("router")] public string? Router { get; set; }
        [JsonPropertyName("router_ok")] public bool RouterOk { get; set; }
        [JsonPropertyName("router_error")] public string? RouterError { get; set; }
        [JsonPropertyName("wan_down_kbps")] public double WanDownKbps { get; set; }
        [JsonPropertyName("wan_up_kbps")] public double WanUpKbps { get; set; }
        [JsonPropertyName("live_up_bps")] public double LiveUpBps { get; set; }
        [JsonPropertyName("live_down_bps")] public double LiveDownBps { get; set; }
        [JsonPropertyName("up_bytes")] public long UpBytes { get; set; }
        [JsonPropertyName("down_bytes")] public long DownBytes { get; set; }
        [JsonPropertyName("flows")] public long Flows { get; set; }
        [JsonPropertyName("devices")] public int DeviceCount { get; set; }
        [JsonPropertyName("remotes")] public int Remotes { get; set; }
        [JsonPropertyName("blocked")] public int Blocked { get; set; }
        [JsonPropertyName("wan")] public List<LiveWan> Wan { get; set; } = [];
        [JsonPropertyName("device_rows")] public List<LiveDevice> Devices { get; set; } = [];
        [JsonPropertyName("orgs")] public List<LiveOrg> Orgs { get; set; } = [];
        [JsonPropertyName("points")] public List<LivePoint> Points { get; set; } = [];
        [JsonPropertyName("timeline")] public List<LiveBucket> Timeline { get; set; } = [];
    }

    /// <summary>What the charts' window buttons ask for, and what they get back.</summary>
    public sealed class LiveStats
    {
        [JsonPropertyName("window")] public string Window { get; set; } = "24h";
        [JsonPropertyName("since")] public DateTime Since { get; set; }
        [JsonPropertyName("timeline")] public List<LiveBucket> Timeline { get; set; } = [];
        [JsonPropertyName("devices")] public List<LiveDevice> Devices { get; set; } = [];
        [JsonPropertyName("orgs")] public List<LiveOrg> Orgs { get; set; } = [];
    }

    /// <summary>One WAN row. Its address is the WAN's own - public, it crosses.</summary>
    public sealed class LiveWan
    {
        [JsonPropertyName("id")] public int Id { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("led")] public string? Led { get; set; }
        [JsonPropertyName("ip")] public string? Ip { get; set; }
        [JsonPropertyName("down_kbps")] public double DownKbps { get; set; }
        [JsonPropertyName("up_kbps")] public double UpKbps { get; set; }
    }

    /// <summary>One device row. Named and keyed, never addressed - its IP and MAC come
    /// from Reveal, one per click, looked up by the device key.</summary>
    public sealed class LiveDevice
    {
        /// <summary>The device's opaque per-install key (16 lowercase hex characters),
        /// or null for rows pushed before the key existed. What the eye button sends
        /// Reveal with.</summary>
        [JsonPropertyName("device_key")] public string? DeviceKey { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("up_bytes")] public long UpBytes { get; set; }
        [JsonPropertyName("down_bytes")] public long DownBytes { get; set; }
        [JsonPropertyName("flows")] public long Flows { get; set; }
        [JsonPropertyName("remotes")] public int Remotes { get; set; }
        [JsonPropertyName("online")] public bool? Online { get; set; }
    }

    /// <summary>One company row.</summary>
    public sealed class LiveOrg
    {
        [JsonPropertyName("org")] public string Org { get; set; } = "";
        [JsonPropertyName("country")] public string? Country { get; set; }
        [JsonPropertyName("up_bytes")] public long UpBytes { get; set; }
        [JsonPropertyName("down_bytes")] public long DownBytes { get; set; }
        [JsonPropertyName("flows")] public long Flows { get; set; }
        [JsonPropertyName("remotes")] public int Remotes { get; set; }
    }

    /// <summary>One map pin, rounded at home.</summary>
    public sealed class LivePoint
    {
        [JsonPropertyName("lat")] public double Lat { get; set; }
        [JsonPropertyName("lon")] public double Lon { get; set; }
        [JsonPropertyName("country")] public string? Country { get; set; }
        [JsonPropertyName("city")] public string? City { get; set; }
        [JsonPropertyName("org")] public string? Org { get; set; }
        [JsonPropertyName("up_bytes")] public long UpBytes { get; set; }
        [JsonPropertyName("down_bytes")] public long DownBytes { get; set; }
        [JsonPropertyName("remotes")] public int Remotes { get; set; }
    }

    /// <summary>One point of the traffic curve.</summary>
    public sealed class LiveBucket
    {
        /// <summary>Unix seconds.</summary>
        [JsonPropertyName("t")] public long T { get; set; }
        [JsonPropertyName("up_bytes")] public long UpBytes { get; set; }
        [JsonPropertyName("down_bytes")] public long DownBytes { get; set; }
    }
}