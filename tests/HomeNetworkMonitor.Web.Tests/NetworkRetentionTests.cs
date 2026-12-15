using HomeNetworkMonitor.Web.Data;
using HomeNetworkMonitor.Web.Services;
using Microsoft.EntityFrameworkCore;

namespace HomeNetworkMonitor.Web.Tests;

/// <summary>
/// The 30-day prune: what it removes, what it keeps, and the address rows - upserted,
/// not appended, so the rule is "not updated for 30 days", not "older than 30 days".
/// </summary>
public class NetworkRetentionTests : IDisposable
{
    private readonly HnmDbContext db = TestDb.Create(nameof(NetworkRetentionTests));
    private static readonly DateTime Now = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);

    public void Dispose() => db.Dispose();

    private NetworkRetention RetentionAt(DateTime now) =>
        new(db, new HomeNetworkMonitor.Web.Services.SiteSettings(db, new FakeTimeProvider(now)), new FakeTimeProvider(now));

    private sealed class FakeTimeProvider(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now, TimeSpan.Zero);
    }

    private void Seed(string tag)
    {
        db.NetworkSnapshots.Add(new NetworkSnapshot
        {
            Taken_Date = Now.AddDays(-40),
            WindowSeconds = 30,
            Router = "none",
            DeviceRows = [new NetworkSnapshotDevice { DeviceKey = "aaaaaaaaaaaaaaaa", Name = "old-" + tag }],
        });
        db.NetworkSnapshots.Add(new NetworkSnapshot
        {
            Taken_Date = Now.AddDays(-1),
            WindowSeconds = 30,
            Router = "none",
            DeviceRows = [new NetworkSnapshotDevice { DeviceKey = "bbbbbbbbbbbbbbbb", Name = "new-" + tag }],
        });
        db.NetworkEvents.Add(new NetworkEvent { Event_Date = Now.AddDays(-40), Kind = "fw" });
        db.NetworkEvents.Add(new NetworkEvent { Event_Date = Now.AddDays(-1), Kind = "fw" });
        db.NetworkRollups.Add(new NetworkRollup { WindowStart_Date = Now.AddDays(-40), Source = "rollup", Cre_Date = Now });
        db.NetworkRollups.Add(new NetworkRollup { WindowStart_Date = Now.AddDays(-1), Source = "rollup", Cre_Date = Now });
        db.NetworkHistoryRequests.Add(new NetworkHistoryRequest { RequestId = "old-" + tag, From_Date = Now.AddDays(-40), To_Date = Now.AddDays(-39), Requested_Date = Now.AddDays(-40) });
        db.NetworkHistoryRequests.Add(new NetworkHistoryRequest { RequestId = "new-" + tag, From_Date = Now.AddDays(-1), To_Date = Now.AddHours(-23), Requested_Date = Now.AddDays(-1) });
        db.NetworkPushNonces.Add(new NetworkPushNonce { Nonce = "old-" + tag, Seen_Date = Now.AddDays(-40) });
        db.NetworkPushNonces.Add(new NetworkPushNonce { Nonce = "new-" + tag, Seen_Date = Now.AddDays(-1) });
        // Address rows: one refreshed today, one not touched for 40 days.
        db.NetworkDeviceAddresses.Add(new NetworkDeviceAddresses { DeviceKey = "cccccccccccccccc", Ip = "192.168.50.10", Mac = "AA:BB:CC:00:00:10", Updated_Date = Now });
        db.NetworkDeviceAddresses.Add(new NetworkDeviceAddresses { DeviceKey = "dddddddddddddddd", Ip = "192.168.50.11", Mac = "AA:BB:CC:00:00:11", Updated_Date = Now.AddDays(-40) });
        db.SaveChanges();
    }

    [Fact]
    public async Task Everything_older_than_30_days_goes_and_the_new_stays()
    {
        Seed("retention");
        var removed = await RetentionAt(Now).PruneAsync();

        Assert.Equal(1, await db.NetworkSnapshots.CountAsync()); // the old one went, the new stays
        var survivor = await db.NetworkSnapshots.Include(s => s.DeviceRows).SingleAsync();
        Assert.Single(survivor.DeviceRows); // the old snapshot's child rows went with it by cascade
        Assert.Equal(1, await db.NetworkEvents.CountAsync());
        Assert.Equal(1, await db.NetworkRollups.CountAsync());
        Assert.Equal(1, await db.NetworkHistoryRequests.CountAsync());
        Assert.Equal(1, await db.NetworkPushNonces.CountAsync());
        Assert.True(removed > 0);
    }

    [Fact]
    public async Task An_address_row_not_updated_for_30_days_is_pruned()
    {
        Seed("addresses");
        await RetentionAt(Now).PruneAsync();

        var remaining = await db.NetworkDeviceAddresses.AsNoTracking().ToListAsync();
        Assert.Single(remaining);
        Assert.Equal("cccccccccccccccc", remaining[0].DeviceKey); // refreshed today: kept
    }

    [Fact]
    public async Task A_fresh_address_row_survives_the_prune()
    {
        Seed("fresh");
        // The row was updated today; a prune at the same instant must keep it.
        await RetentionAt(Now).PruneAsync();
        Assert.Equal(1, await db.NetworkDeviceAddresses.CountAsync());
    }

    [Fact]
    public async Task The_key_row_is_never_touched()
    {
        db.NetworkPushKeys.Add(new NetworkPushKey { Name = "Home", PublicKeyPem = "x", Mod_Date = Now.AddDays(-100), Mod_User = "test" });
        await db.SaveChangesAsync();
        await RetentionAt(Now).PruneAsync();
        Assert.Single(await db.NetworkPushKeys.ToListAsync());
    }
}