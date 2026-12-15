using HomeNetworkMonitor.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>
/// The prune for everything home pushes, after the number of days in Settings (30 by default). Retention is a promise to whoever reads
/// the data later: snapshots older than 30 days go - one push replaces the previous one, so
/// the newest snapshot is what the page reads and the rest is history - with their child
/// rows (WAN, device, org, point and bucket rows) by cascade. Events and rollups older than
/// 30 days go too, and with them the nonce rows (which only need to live as long as the
/// five-minute freshness window) and history requests nobody filled. The address table is
/// upserted, not appended, so a device that leaves simply stops being updated - but a row
/// not updated for 30 days is pruned with the rest, so a device that never comes back does
/// not sit in the table forever. The key is never touched.
/// </summary>
public sealed class NetworkRetention(HnmDbContext db, SiteSettings settings, TimeProvider clock)
{
    /// <summary>The default retention, when Settings has none.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    /// <summary>How long the alert history is kept.</summary>
    public static readonly TimeSpan AlertRetention = TimeSpan.FromDays(365);

    /// <summary>Deletes what has outlived the retention window. Returns the number of rows
    /// removed, counting the snapshot children the cascade takes with it. The key is never
    /// touched.</summary>
    public async Task<int> PruneAsync(CancellationToken ct = default)
    {
        var days = await settings.GetIntAsync(SiteSettings.RetentionDaysKey, ct);
        var cutoff = clock.GetUtcNow().UtcDateTime.Subtract(TimeSpan.FromDays(days));

        // Snapshots first, so the count can include what the cascade removed. Taken_Date is
        // stored UTC by the push endpoint. Compare the raw value: SQL Server datetime has no
        // Kind, and SpecifyKind is not translatable - the in-memory provider used by the tests
        // runs the query locally and would throw on it.
        var oldSnapshots = await db.NetworkSnapshots
            .Where(s => s.Taken_Date < cutoff)
            .ToListAsync(ct);
        foreach (var old in oldSnapshots) db.NetworkSnapshots.Remove(old);
        var snapshots = oldSnapshots.Count;
        var cascadeRows = await db.SaveChangesAsync(ct);

        // Load and remove rather than ExecuteDelete: the in-memory provider (used by the
        // tests) does not support ExecuteDelete, and these tables are small.
        var events = await db.NetworkEvents.Where(e => e.Event_Date < cutoff).ToListAsync(ct);
        db.NetworkEvents.RemoveRange(events);
        var rollups = await db.NetworkRollups.Where(r => r.WindowStart_Date < cutoff).ToListAsync(ct);
        db.NetworkRollups.RemoveRange(rollups);
        var requests = await db.NetworkHistoryRequests.Where(h => h.Requested_Date < cutoff).ToListAsync(ct);
        db.NetworkHistoryRequests.RemoveRange(requests);
        var nonces = await db.NetworkPushNonces.Where(n => n.Seen_Date < cutoff).ToListAsync(ct);
        db.NetworkPushNonces.RemoveRange(nonces);
        // Address rows are upserted, so Updated_Date is the last time home saw the device.
        // A row nobody has refreshed for 30 days is a device that is gone.
        var addresses = await db.NetworkDeviceAddresses
            .Where(a => a.Updated_Date < cutoff)
            .ToListAsync(ct);
        db.NetworkDeviceAddresses.RemoveRange(addresses);
        // Radio link readings carry unix seconds.
        var cutoffUnix = new DateTimeOffset(cutoff, TimeSpan.Zero).ToUnixTimeSeconds();
        var linkSamples = await db.NetworkLinkSamples.Where(l => l.T < cutoffUnix).ToListAsync(ct);
        db.NetworkLinkSamples.RemoveRange(linkSamples);

        // The alert history is kept a year: it is small, and "how often has this happened" is
        // the question it answers.
        var alertCutoff = clock.GetUtcNow().UtcDateTime.Subtract(AlertRetention);
        var alerts = await db.NetworkAlerts.Where(a => a.Raised_Date < alertCutoff).ToListAsync(ct);
        db.NetworkAlerts.RemoveRange(alerts);

        var rest = await db.SaveChangesAsync(ct);
        return snapshots + cascadeRows + events.Count + rollups.Count + requests.Count + nonces.Count + addresses.Count + linkSamples.Count + alerts.Count + rest;
    }
}
