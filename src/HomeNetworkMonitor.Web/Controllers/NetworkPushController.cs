using System.Text.Json;
using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Web.Data;
using HomeNetworkMonitor.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace HomeNetworkMonitor.Web.Controllers;

/// <summary>
/// Where home pushes its data. Home can only call out (Starlink CGNAT), so the site never
/// calls home: home signs an envelope (ECDSA P-256, timestamp, nonce) and POSTs it here.
/// The site holds only the PUBLIC key, so it can verify but never forge. Anything that fails
/// verification - malformed, stale, replayed, wrongly signed, or signed by a key the site
/// does not hold - gets a 401 and nothing is written. A verified push is stored, and the
/// answer carries the history requests home has not filled yet, because home only ever
/// sends and a request can only reach it inside an answer.
/// </summary>
[AllowAnonymous]
[IgnoreAntiforgeryToken]
public sealed class NetworkPushController(HnmDbContext db, SiteSettings settings) : Controller
{
    /// <summary>The canonical push path. Not under /api: the live host answers every /api/*
    /// request itself, with a 500, before the site sees it.</summary>
    public const string PushPath = "/network/push";

    /// <summary>The first path the endpoint had. Kept so a local run or an older home build
    /// still reaches it; the live host never lets it through.</summary>
    public const string LegacyPushPath = "/api/network/push";

    /// <summary>True for either push path. The push is anonymous by design, so it never meets
    /// the sign-in challenge; Program.cs's cookie wiring still answers 401 here, not the login
    /// redirect, so a program calling it can never be handed an HTML page.</summary>
    public static bool IsPushPath(Microsoft.AspNetCore.Http.PathString path) =>
        path.Equals(PushPath, StringComparison.OrdinalIgnoreCase)
        || path.Equals(LegacyPushPath, StringComparison.OrdinalIgnoreCase);

    /// <summary>The rate-limit policy name, shared with Program.cs.</summary>
    public const string RateLimitPolicy = "network-push";

    private const string KeyName = "Home";

    [HttpPost("network/push"), HttpPost("api/network/push"), EnableRateLimiting(RateLimitPolicy), RequestSizeLimit(PushKinds.MaxPushBytes)]
    public async Task<IActionResult> Push(CancellationToken ct)
    {
        // The signature covers the exact bytes received, so the body is read once as raw
        // bytes. Parsing before verification would let a malformed body through unverified.
        byte[] raw;
        try
        {
            raw = await ReadBodyAsync(ct);
        }
        catch (BadHttpRequestException ex)
        {
            // Over the size limit is a 413, and says so: home splits its backfill to fit
            // PushKinds.MaxPushBytes, and a bare 400 here once hid that it had not.
            return ex.StatusCode == StatusCodes.Status413PayloadTooLarge ? StatusCode(StatusCodes.Status413PayloadTooLarge) : BadRequest();
        }

        var publicKey = await db.NetworkPushKeys
            .Where(k => k.Name == KeyName)
            .Select(k => k.PublicKeyPem)
            .FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(publicKey)) return Unauthorized();

        // Envelope shape: kind, timestamp, nonce, signature. Verified before anything is
        // parsed into a payload, so a forged body is refused without being interpreted.
        PushEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<PushEnvelope>(raw, PushEnvelope.Json);
        }
        catch (JsonException)
        {
            return Unauthorized();
        }
        if (envelope is null || string.IsNullOrWhiteSpace(envelope.Kind)
            || string.IsNullOrWhiteSpace(envelope.Nonce) || string.IsNullOrWhiteSpace(envelope.Signature))
        {
            return Unauthorized();
        }

        if (!PushVerifier.IsFresh(envelope.Timestamp, DateTimeOffset.UtcNow)) return Unauthorized();
        if (!PushVerifier.VerifySignature(publicKey, raw, envelope.Signature)) return Unauthorized();

        // The kind decides which payload the reader parses; an unknown kind is refused
        // before anything is stored, so the nonce is not spent on a push the site cannot
        // read.
        if (envelope.Kind is not (PushKinds.Snapshot or PushKinds.Rollup or PushKinds.Events
                or PushKinds.Addresses or PushKinds.History or PushKinds.Backfill or PushKinds.Link
                or PushKinds.Device or PushKinds.Health or PushKinds.Alerts))
            return Unauthorized();

        // Replay check: the nonce is claimed atomically. A duplicate insert means the nonce
        // was already seen - refuse, and write nothing else.
        if (!await ClaimNonceAsync(envelope.Nonce, ct)) return Unauthorized();

        try
        {
            switch (envelope.Kind)
            {
                case PushKinds.Snapshot:
                    await StoreSnapshotAsync(envelope.Payload, ct);
                    break;
                case PushKinds.Rollup:
                case PushKinds.History:
                    await StoreRollupAsync(envelope.Payload, envelope.Kind, ct);
                    break;
                case PushKinds.Backfill:
                    await StoreBackfillAsync(envelope.Payload, ct);
                    break;
                case PushKinds.Link:
                    await StoreLinkAsync(envelope.Payload, ct);
                    break;
                case PushKinds.Device:
                    StoreDevice(envelope.Payload);
                    break;
                case PushKinds.Alerts:
                    await HomeNetworkMonitor.Web.Services.NetworkAlerts.ApplyHomeAsync(db,
                        PushPayloadJson.Read<AlertsPush>(envelope.Payload) ?? throw new JsonException("alerts payload did not parse"),
                        DateTime.UtcNow, ct);
                    break;
                case PushKinds.Health:
                    HomeNetworkMonitor.Web.Services.NetworkHealthLive.Set(
                        PushPayloadJson.Read<HealthView>(envelope.Payload) ?? throw new JsonException("health payload did not parse"),
                        DateTimeOffset.UtcNow);
                    break;
                case PushKinds.Events:
                    await StoreEventsAsync(envelope.Payload, ct);
                    break;
                case PushKinds.Addresses:
                    await StoreAddressesAsync(envelope.Payload, ct);
                    break;
            }
        }
        catch (JsonException)
        {
            // The envelope verified but the payload did not parse. The nonce is spent;
            // the push is refused rather than half-stored.
            return Unauthorized();
        }

        // A periodic rollup is the moment to look for holes: on first connect the whole month
        // is one, and a stretch home was offline is another. The site asks; home answers with
        // backfill batches on its next push.
        if (envelope.Kind == PushKinds.Rollup) await FileHistoryForGapAsync(ct);

        return Json(new PushResponse
        {
            HistoryRequests = await PendingHistoryAsync(ct),
            AcceptsBackfill = true,
            AcceptsLink = true,
            LinkViewerActive = HomeNetworkMonitor.Web.Services.NetworkLinkLive.ViewerActive(DateTimeOffset.UtcNow),
            AcceptsDevice = true,
            DeviceViewers = HomeNetworkMonitor.Web.Services.NetworkDeviceLive.Viewers(DateTimeOffset.UtcNow),
            AcceptsHealth = true,
            AcceptsAlerts = true,
            AlertRuleChanges = HomeNetworkMonitor.Web.Services.NetworkAlertRules.Drain(),
        });
    }

    // ---------------------------------------------------------------- snapshot

    private async Task StoreSnapshotAsync(string payloadJson, CancellationToken ct)
    {
        var push = PushPayloadJson.Read<SnapshotPush>(payloadJson)
            ?? throw new JsonException("snapshot payload did not parse");

        // One push replaces the previous picture: the old row and its children go, the new
        // one lands. The page reads the newest row, so there is only ever one.
        var old = await db.NetworkSnapshots.OrderByDescending(s => s.SnapshotID_PK).FirstOrDefaultAsync(ct);
        if (old is not null) db.NetworkSnapshots.Remove(old);

        var snapshot = new NetworkSnapshot
        {
            Taken_Date = push.TakenAt.UtcDateTime,
            WindowSeconds = push.WindowSeconds,
            Router = push.Router,
            RouterOk = push.RouterOk,
            RouterError = Truncate(push.RouterError, 400),
            WanDownKbps = push.Router_.DownKbps,
            WanUpKbps = push.Router_.UpKbps,
            LiveUpBps = push.LiveUpBps,
            LiveDownBps = push.LiveDownBps,
            UpBytes = push.Totals.UpBytes,
            DownBytes = push.Totals.DownBytes,
            Flows = push.Totals.Flows,
            DeviceCount = push.Totals.Devices,
            RemoteCount = push.Totals.Remotes,
            BlockedCount = push.Totals.Blocked,
            Wan = [.. push.Router_.Wan.Select(w => new NetworkSnapshotWan
            {
                WanId = w.Id,
                Name = Truncate(w.Name, 100),
                Status = Truncate(w.Status, 40),
                Led = Truncate(w.Led, 20),
                // The WAN's own address is public and already on the page; it is not a LAN
                // address, so it crosses.
                Ip = w.Ip,
                // This WAN's own live rate, from home's reading of the router's interface
                // counters; zero when the router gives none, and the card shows a dash.
                DownKbps = w.DownKbps,
                UpKbps = w.UpKbps,
                Type = Truncate(w.Type, 40),
                Uptime = w.Uptime,
            })],
            DeviceRows = [.. push.Devices.Select(d => new NetworkSnapshotDevice
            {
                DeviceKey = Truncate(d.DeviceKey, 16),
                Name = Truncate(d.Name, 200),
                UpBytes = d.UpBytes,
                DownBytes = d.DownBytes,
                Flows = d.Flows,
                Remotes = d.Remotes,
                Online = d.Online,
                Vendor = Truncate(d.Vendor, 200),
                Tags = d.Tags is { Count: > 0 } ? Truncate(string.Join(",", d.Tags), 400) : null,
                RateBps = d.RateBps,
                ConnType = Truncate(d.ConnType, 20),
                FirstSeenUnix = d.FirstSeen is > 0 ? d.FirstSeen : null,
            })],
            Orgs = [.. push.Orgs.Select(o => new NetworkSnapshotOrg
            {
                Org = Truncate(o.Org, 200)!,
                Country = Truncate(o.Country, 2),
                Asn = o.Asn,
                CountryName = Truncate(o.CountryName, 100),
                UpBytes = o.UpBytes,
                DownBytes = o.DownBytes,
                Flows = o.Flows,
                Remotes = o.Remotes,
            })],
            Points = [.. push.Points.Select(p => new NetworkSnapshotPoint
            {
                Lat = p.Lat,
                Lon = p.Lon,
                Country = p.Country,
                City = Truncate(p.City, 100),
                CountryName = Truncate(p.CountryName, 100),
                Org = Truncate(p.Org, 200),
                UpBytes = p.UpBytes,
                DownBytes = p.DownBytes,
                Remotes = p.Remotes,
            })],
            Timeline = [.. push.Timeline.Select(b => new NetworkSnapshotBucket
            {
                T = b.T,
                UpBytes = b.UpBytes,
                DownBytes = b.DownBytes,
            })],
            Services = [.. push.Services.Select(ToRow<NetworkSnapshotService>)],
            Remotes = [.. ValidRemotes(push.Remotes).Select(ToRow<NetworkSnapshotRemote>)],
        };
        db.NetworkSnapshots.Add(snapshot);
        await db.SaveChangesAsync(ct);
        // Home's location for the map's home point: stored when it changed, cleared when unset at home.
        await SiteHomeLocation.ApplyPushedAsync(db, push.Home, DateTime.UtcNow, ct);
    }

    // ---------------------------------------------------------------- rollup / history

    private async Task StoreRollupAsync(string payloadJson, string kind, CancellationToken ct)
    {
        var push = PushPayloadJson.Read<RollupPush>(payloadJson)
            ?? throw new JsonException("rollup payload did not parse");
        await StoreRollupAsync(push, kind, request: null, ct);
    }

    /// <summary>Stores one window. <paramref name="request"/> is the history request a
    /// backfill batch answers; a single history push finds its request by range.</summary>
    private async Task StoreRollupAsync(RollupPush push, string kind, NetworkHistoryRequest? request, CancellationToken ct)
    {

        // The window is unique per source, so a repeated push of the same window updates the
        // stored one rather than duplicating it. A history answer is stored under the
        // "history" source even though the periodic rollup uses "rollup", so the two never
        // collide.
        var existing = await db.NetworkRollups
            .Include(r => r.DeviceRows)
            .Include(r => r.Orgs)
            .Include(r => r.Points)
            .Include(r => r.Services)
            .Include(r => r.Remotes)
            .AsSplitQuery()
            .FirstOrDefaultAsync(r => r.WindowStart_Date == push.WindowStart.UtcDateTime && r.Source == kind, ct);

        var rollup = existing ?? new NetworkRollup
        {
            WindowStart_Date = push.WindowStart.UtcDateTime,
            Source = kind,
            Cre_Date = DateTime.UtcNow,
        };

        rollup.WindowSeconds = push.WindowSeconds;
        rollup.UpBytes = push.Totals.UpBytes;
        rollup.DownBytes = push.Totals.DownBytes;
        rollup.Flows = push.Totals.Flows;
        rollup.DeviceCount = push.Totals.Devices;
        rollup.RemoteCount = push.Totals.Remotes;
        rollup.BlockedCount = push.Totals.Blocked;

        if (request is not null)
        {
            rollup.HistoryRequestID = request.HistoryRequestID_PK;
        }
        // A history answer closes the request it answers: the range is now on the site.
        else if (kind == PushKinds.History)
        {
            var answered = await db.NetworkHistoryRequests
                .Where(h => h.Filled_Date == null && h.From_Date <= rollup.WindowStart_Date && h.To_Date >= rollup.WindowStart_Date.AddSeconds(push.WindowSeconds))
                .OrderBy(h => h.HistoryRequestID_PK)
                .FirstOrDefaultAsync(ct);
            if (answered is not null)
            {
                rollup.HistoryRequestID = answered.HistoryRequestID_PK;
                answered.Filled_Date = DateTime.UtcNow;
            }
        }

        rollup.DeviceRows.Clear();
        rollup.DeviceRows.AddRange(push.Devices.Select(d => new NetworkRollupDevice
        {
            DeviceKey = Truncate(d.DeviceKey, 16),
            Name = Truncate(d.Name, 200),
            UpBytes = d.UpBytes,
            DownBytes = d.DownBytes,
            Flows = d.Flows,
            Remotes = d.Remotes,
        }));
        rollup.Orgs.Clear();
        rollup.Orgs.AddRange(push.Orgs.Select(o => new NetworkRollupOrg
        {
            Org = Truncate(o.Org, 200)!,
            Country = Truncate(o.Country, 2),
            Asn = o.Asn,
            CountryName = Truncate(o.CountryName, 100),
            UpBytes = o.UpBytes,
            DownBytes = o.DownBytes,
            Flows = o.Flows,
            Remotes = o.Remotes,
        }));
        rollup.Points.Clear();
        rollup.Points.AddRange(push.Points.Select(p => new NetworkRollupPoint
        {
            Lat = p.Lat,
            Lon = p.Lon,
            Country = Truncate(p.Country, 2),
            City = Truncate(p.City, 100),
            CountryName = Truncate(p.CountryName, 100),
            Org = Truncate(p.Org, 200),
            UpBytes = p.UpBytes,
            DownBytes = p.DownBytes,
            Remotes = p.Remotes,
        }));
        rollup.Services.Clear();
        rollup.Services.AddRange(push.Services.Select(ToRow<NetworkRollupService>));
        rollup.Remotes.Clear();
        rollup.Remotes.AddRange(ValidRemotes(push.Remotes).Select(ToRow<NetworkRollupRemote>));

        if (existing is null) db.NetworkRollups.Add(rollup);
        await db.SaveChangesAsync(ct);
    }

    // ---------------------------------------------------------------- backfill

    /// <summary>One chunk of a history request's answer: hourly windows stored under the
    /// "history" source, keyed by their start, so a chunk sent twice changes nothing. The
    /// request is filled only by the chunk marked final. A batch for a request the site does
    /// not know (pruned, or never filed) is still stored: it is history either way.</summary>
    private async Task StoreBackfillAsync(string payloadJson, CancellationToken ct)
    {
        var push = PushPayloadJson.Read<BackfillPush>(payloadJson)
            ?? throw new JsonException("backfill payload did not parse");
        var request = await db.NetworkHistoryRequests.FirstOrDefaultAsync(h => h.RequestId == push.RequestId, ct);
        foreach (var rollup in push.Rollups.Take(PushKinds.BackfillWindowsPerPush))
            await StoreRollupAsync(rollup, PushKinds.History, request, ct);
        if (push.Final && request is not null && request.Filled_Date is null)
        {
            request.Filled_Date = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>How far back the site asks for, at the default 30-day retention: the retention,
    /// less a margin so a window the prune is about to take is not asked for again. The live
    /// reach follows the retention in Settings (<see cref="Reach"/>), capped at 30 days - the
    /// longest window the dashboard shows.</summary>
    public static readonly TimeSpan BackfillReach = TimeSpan.FromDays(30) - TimeSpan.FromHours(2);

    /// <summary>The backfill reach for a retention of <paramref name="retentionDays"/> days.</summary>
    public static TimeSpan Reach(int retentionDays) => TimeSpan.FromDays(Math.Min(30, retentionDays)) - TimeSpan.FromHours(2);

    /// <summary>A hole shorter than this is not worth a request: rollups land every five
    /// minutes, and one late push is not a gap.</summary>
    public static readonly TimeSpan MinimumGap = TimeSpan.FromHours(1);

    /// <summary>
    /// Files one history request for the oldest hole in the site's month of rollups - on
    /// first connect, the whole month before the first rollup. One request at a time: none
    /// is filed while one is pending, and at most one an hour, so a range home cannot fill
    /// is never asked for in a loop.
    /// </summary>
    private async Task FileHistoryForGapAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (await db.NetworkHistoryRequests.AnyAsync(h => h.Filled_Date == null, ct)) return;
        var lastFiled = await db.NetworkHistoryRequests.MaxAsync(h => (DateTime?)h.Requested_Date, ct);
        if (lastFiled is { } filed && now - filed < TimeSpan.FromHours(1)) return;

        var from = now - Reach(await settings.GetIntAsync(SiteSettings.RetentionDaysKey, ct));
        var windows = await db.NetworkRollups
            .Where(r => r.WindowStart_Date >= from.AddDays(-1))
            .Select(r => new { r.WindowStart_Date, r.WindowSeconds })
            .ToListAsync(ct);
        var gap = FirstGap(windows.Select(w => (w.WindowStart_Date, w.WindowStart_Date.AddSeconds(w.WindowSeconds))), from, now);
        if (gap is not { } g) return;
        db.NetworkHistoryRequests.Add(new NetworkHistoryRequest
        {
            RequestId = Guid.NewGuid().ToString(),
            From_Date = g.From,
            To_Date = g.To,
            Requested_Date = now,
        });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The oldest stretch of at least <see cref="MinimumGap"/> between
    /// <paramref name="from"/> and <paramref name="to"/> that no window covers, or null.</summary>
    public static (DateTime From, DateTime To)? FirstGap(IEnumerable<(DateTime Start, DateTime End)> windows, DateTime from, DateTime to)
    {
        var cursor = from;
        foreach (var (start, end) in windows.OrderBy(w => w.Start))
        {
            if (end <= cursor) continue;
            if (start - cursor >= MinimumGap) return (cursor, start);
            if (end > cursor) cursor = end;
        }
        return to - cursor >= MinimumGap ? (cursor, to) : null;
    }

    // ---------------------------------------------------------------- radio link

    /// <summary>The radio link's newest reading of each end. Only radios "a"/"b" and ends
    /// "local"/"remote" are kept - the payload has no other way to name a radio - and a
    /// reading already stored (same radio, end and time) is not stored again.</summary>
    private async Task StoreLinkAsync(string payloadJson, CancellationToken ct)
    {
        var push = PushPayloadJson.Read<LinkPush>(payloadJson)
            ?? throw new JsonException("link payload did not parse");
        var ends = push.Ends
            .Where(e => e.Radio is "a" or "b" && e.End is "local" or "remote" && e.T > 0)
            .GroupBy(e => (e.Radio, e.End, e.T)).Select(g => g.Last())
            .ToList();
        // The radios' details ride along: memory only, for the PTP Link cards.
        HomeNetworkMonitor.Web.Services.NetworkLinkLive.AddInfo(push.Info);
        // A near-live reading (someone is watching the Link tab) is a view, not history: it is
        // kept in memory for the Live chart, and the five-minute pushes stay the record.
        if (push.Live)
        {
            HomeNetworkMonitor.Web.Services.NetworkLinkLive.Add(ends, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            return;
        }
        foreach (var e in ends)
        {
            if (await db.NetworkLinkSamples.AnyAsync(l => l.Radio == e.Radio && l.EndName == e.End && l.T == e.T, ct)) continue;
            db.NetworkLinkSamples.Add(new NetworkLinkSample
            {
                Radio = e.Radio, EndName = e.End, T = e.T, Source = Truncate(e.Source, 20),
                SignalDbm = e.SignalDbm, NoiseDbm = e.NoiseDbm, LinkScore = e.LinkScore,
                CapacityKbps = e.CapacityKbps, RxKbps = e.RxKbps, TxKbps = e.TxKbps,
                TxRate = Truncate(e.TxRate, 40), RxRate = Truncate(e.RxRate, 40),
                FrequencyMhz = e.FrequencyMhz, ChannelMhz = e.ChannelMhz, DistanceM = e.DistanceM,
                UptimeS = e.UptimeS, EthMbps = e.EthMbps,
            });
        }
        await db.SaveChangesAsync(ct);
    }

    // ---------------------------------------------------------------- device panel

    /// <summary>The detail of the devices someone has the panel open on. A view, not history:
    /// kept in memory for the panel and never written to the database. Each list is capped, so
    /// a push cannot grow the site's memory without bound, and only devices on the watch list
    /// are kept.</summary>
    private static void StoreDevice(string payloadJson)
    {
        var push = PushPayloadJson.Read<DevicePush>(payloadJson)
            ?? throw new JsonException("device payload did not parse");
        static IReadOnlyList<DeviceRatePoint> Cap(IReadOnlyList<DeviceRatePoint>? points) => [.. (points ?? []).Take(400)];
        var details = push.Devices.Select(d => d with
        {
            Name = Truncate(d.Name, 200),
            Vendor = Truncate(d.Vendor, 200),
            ConnType = Truncate(d.ConnType, 20),
            Live = Cap(d.Live),
            Hour = Cap(d.Hour),
            Day = Cap(d.Day),
            Connections = [.. (d.Connections ?? []).Where(c => c.RemoteKey is { Length: > 0 and <= 16 })
                .Take(DeviceDetailLimits.MaxConnections)
                .Select(c => c with
                {
                    Org = Truncate(c.Org, 200), Cc = Truncate(c.Cc, 2), City = Truncate(c.City, 100),
                    CountryName = Truncate(c.CountryName, 100), ProtoName = Truncate(c.ProtoName, 20),
                    Service = Truncate(c.Service, 60),
                })],
        });
        HomeNetworkMonitor.Web.Services.NetworkDeviceLive.Add(details, DateTimeOffset.UtcNow);
    }

    // ---------------------------------------------------------------- events

    private async Task StoreEventsAsync(string payloadJson, CancellationToken ct)
    {
        var push = PushPayloadJson.Read<EventsPush>(payloadJson)
            ?? throw new JsonException("events payload did not parse");

        foreach (var e in push.Events)
        {
            db.NetworkEvents.Add(new NetworkEvent
            {
                Event_Date = e.When.UtcDateTime,
                Kind = Truncate(e.Kind, 40)!,
                Severity = e.Severity,
                Action = Truncate(e.Action, 20),
                Direction = Truncate(e.Direction, 20),
                Conn = Truncate(e.Conn, 100),
                Proto = e.Proto,
                Spt = e.Spt,
                Dpt = e.Dpt,
                Country = e.Country,
                Org = Truncate(e.Org, 200),
                Message = Truncate(e.Message, 500),
            });
        }
        await db.SaveChangesAsync(ct);
    }

    // ---------------------------------------------------------------- addresses

    /// <summary>Upserts the device inventory's addresses: one row per device_key (the
    /// opaque per-install key home derives from the MAC), with the IP the device holds
    /// now and its MAC. This is the one payload that carries addresses - the design says
    /// home sends the site everything a remote viewer needs - and the rows are read only
    /// through the admin-only reveal endpoint, one value per call. The live page never
    /// reads this table.</summary>
    private async Task StoreAddressesAsync(string payloadJson, CancellationToken ct)
    {
        var push = PushPayloadJson.Read<AddressesPush>(payloadJson)
            ?? throw new JsonException("addresses payload did not parse");

        // One row per device_key, and only rows the table can hold. Two rows for one key (an
        // older home build sent one per IP) would break the unique key and refuse the whole
        // push with a 500, every time - the table stayed empty. The last row for a key wins,
        // and a malformed row is dropped rather than taking the rest down with it.
        var incoming = push.Devices
            .Where(d => d.DeviceKey is { Length: 16 }
                && !string.IsNullOrWhiteSpace(d.Ip) && d.Ip.Length <= 45
                && !string.IsNullOrWhiteSpace(d.Mac) && d.Mac.Length <= 17)
            .GroupBy(d => d.DeviceKey, StringComparer.Ordinal)
            .Select(g => g.Last())
            .ToList();

        var deviceKeys = incoming.Select(d => d.DeviceKey).ToList();
        var existing = await db.NetworkDeviceAddresses
            .Where(a => deviceKeys.Contains(a.DeviceKey))
            .ToListAsync(ct);

        foreach (var d in incoming)
        {
            var row = existing.FirstOrDefault(a => a.DeviceKey == d.DeviceKey);
            if (row is null)
            {
                db.NetworkDeviceAddresses.Add(new NetworkDeviceAddresses
                {
                    DeviceKey = d.DeviceKey,
                    Ip = d.Ip,
                    Mac = d.Mac,
                    Updated_Date = DateTime.UtcNow,
                });
            }
            else
            {
                row.Ip = d.Ip;
                row.Mac = d.Mac;
                row.Updated_Date = DateTime.UtcNow;
            }
        }
        await db.SaveChangesAsync(ct);
    }

    // ---------------------------------------------------------------- history requests

    /// <summary>The requests home has not filled yet, oldest first. This is the only way a
    /// request reaches home: home only ever sends, so it can only be told inside an answer.</summary>
    private async Task<List<HistoryRequest>> PendingHistoryAsync(CancellationToken ct) =>
        await db.NetworkHistoryRequests
            .Where(h => h.Filled_Date == null)
            .OrderBy(h => h.HistoryRequestID_PK)
            .Select(h => new HistoryRequest
            {
                Id = h.RequestId,
                From = new DateTimeOffset(DateTime.SpecifyKind(h.From_Date, DateTimeKind.Utc)),
                To = new DateTimeOffset(DateTime.SpecifyKind(h.To_Date, DateTimeKind.Utc)),
            })
            .ToListAsync(ct);

    // ---------------------------------------------------------------- helpers

    /// <summary>Claims a nonce: inserts it, and reports whether the insert was the first.
    /// The insert is a single statement, so two pushes carrying the same nonce cannot both
    /// claim it - the second hits the primary key and the push is refused with a 401.
    /// Raw SQL throws the provider's own exception (SqlException, SqliteException), never
    /// EF's DbUpdateException - catching only that once turned every replay into a 500.</summary>
    private async Task<bool> ClaimNonceAsync(string nonce, CancellationToken ct)
    {
        if (nonce.Length > 64) return false;
        var seen = DateTime.UtcNow;
        try
        {
            if (db.Database.IsSqlServer())
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"INSERT INTO dbo.NetworkPushNonce (Nonce, Seen_Date) VALUES ({nonce}, {seen})", ct);
            else
            {
                // EF writes SQLite dates as text in this exact shape; the rest of the site
                // compares against it.
                var text = seen.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", System.Globalization.CultureInfo.InvariantCulture);
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"INSERT INTO NetworkPushNonce (Nonce, Seen_Date) VALUES ({nonce}, {text})", ct);
            }
            return true;
        }
        catch (System.Data.Common.DbException ex) when (IsDuplicateKey(ex))
        {
            return false; // the nonce was already in the table: a replay
        }
    }

    /// <summary>A primary-key or unique violation: SQL Server 2627/2601, SQLite constraint 19.</summary>
    internal static bool IsDuplicateKey(System.Data.Common.DbException ex) => ex switch
    {
        Microsoft.Data.SqlClient.SqlException sql => sql.Number is 2627 or 2601,
        Microsoft.Data.Sqlite.SqliteException lite => lite.SqliteErrorCode == 19,
        _ => false,
    };

    private async Task<byte[]> ReadBodyAsync(CancellationToken ct)
    {
        using var memory = new MemoryStream();
        await Request.Body.CopyToAsync(memory, ct);
        return memory.ToArray();
    }

    private static T ToRow<T>(PushService s) where T : NetworkServiceRow, new() => new()
    {
        Proto = s.Proto,
        Rport = s.Rport,
        Service = Truncate(s.Service, 60),
        ProtoName = Truncate(s.ProtoName, 20),
        UpBytes = s.UpBytes,
        DownBytes = s.DownBytes,
        Flows = s.Flows,
        Devices = s.Devices,
    };

    /// <summary>Remote rows the table can hold: an opaque key of the right shape. A row
    /// without one is dropped rather than refusing the whole push.</summary>
    private static IEnumerable<PushRemote> ValidRemotes(IEnumerable<PushRemote> remotes) =>
        remotes.Where(r => r.RemoteKey is { Length: > 0 and <= 16 });

    private static T ToRow<T>(PushRemote r) where T : NetworkRemoteRow, new() => new()
    {
        RemoteKey = r.RemoteKey,
        Org = Truncate(r.Org, 200),
        Country = Truncate(r.Cc, 2),
        City = Truncate(r.City, 100),
        CountryName = Truncate(r.CountryName, 100),
        UpBytes = r.UpBytes,
        DownBytes = r.DownBytes,
        LastSeen = r.Last,
        Ports = r.Ports.Count == 0 ? null : Truncate(string.Join(",", r.Ports.Take(12)), 100),
    };

    private static string? Truncate(string? value, int maximum) =>
        value is not null && value.Length > maximum ? value[..maximum] : value;
}