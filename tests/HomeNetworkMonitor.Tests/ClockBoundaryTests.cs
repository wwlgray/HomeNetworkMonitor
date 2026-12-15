using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// A publish run that started at 17:00:00 UTC had two failures that a rerun did not repeat. One
/// cause it could have had: the demo seed read the clock once per step (the seed time, the
/// devices, 30 days of traffic, the events), so a seed that straddled an hour or a day split its
/// data across two "nows". The seed now reads its clock once. These pin that clock a tenth of a
/// second before an hour and before midnight and check every step agrees.
/// </summary>
public class ClockBoundaryTests
{
    public static TheoryData<string> Boundaries => ["2026-12-15T16:59:59.9000000+00:00", "2026-12-15T23:59:59.9000000+00:00"];

    [Theory]
    [MemberData(nameof(Boundaries))]
    public void The_demo_seed_uses_one_moment_for_every_step(string at)
    {
        var pinned = DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture);
        var clock = new SteppingClock(pinned, TimeSpan.FromMilliseconds(60)); // every read is later than the last
        using var store = Store.InMemory();
        using var geo = new GeoIp(Path.Combine(Path.GetTempPath(), $"hnm-geo-{Guid.NewGuid():N}"));
        var inventory = new DeviceInventory(store);
        using var demo = new DemoData(store, new TrafficAggregator(store, geo), new LiveState(), inventory, new EventStore(store), clock);

        demo.Seed();

        Assert.Equal(pinned, demo.SeededAt);
        var seededSec = pinned.ToUnixTimeSeconds();
        // Traffic: 30 days of minutes ending at the seed's own minute, never in the next hour or day.
        var (minT, maxT) = store.Query("SELECT MIN(t), MAX(t) FROM traffic;", r => { r.Read(); return (r.GetInt64(0), r.GetInt64(1)); });
        Assert.True(maxT <= seededSec, $"traffic at {maxT} is after the seed time {seededSec}");
        Assert.Equal(seededSec / 3600, maxT / 3600);
        Assert.True(minT >= seededSec - 30L * 86400 - 60);
        // The hourly fold used the same moment: nothing newer than 48 h before it is folded.
        var foldedMax = store.Query("SELECT COALESCE(MAX(t), 0) FROM traffic WHERE folded = 1;", r => { r.Read(); return r.GetInt64(0); });
        Assert.True(foldedMax < (seededSec - 48 * 3600) / 3600 * 3600, "the fold ran on a later clock than the seed");
        // Events: within the day before the seed, none after it.
        var eventMax = store.Query("SELECT MAX(t) FROM events;", r => { r.Read(); return r.GetInt64(0); });
        Assert.True(eventMax <= seededSec);
        // Devices: nobody was seen after the seed time.
        var lastSeen = store.Query("SELECT MAX(last_seen) FROM devices;", r => { r.Read(); return r.GetString(0); });
        Assert.True(DateTimeOffset.Parse(lastSeen, System.Globalization.CultureInfo.InvariantCulture) <= pinned);
    }

    /// <summary>A clock that moves on by a fixed step at every read, as a busy machine would between
    /// one statement and the next. Reading it more than once in a seed shows up as a later time.</summary>
    private sealed class SteppingClock(DateTimeOffset start, TimeSpan step) : TimeProvider
    {
        private DateTimeOffset _next = start;
        public override DateTimeOffset GetUtcNow() { var now = _next; _next += step; return now; }
    }
}
