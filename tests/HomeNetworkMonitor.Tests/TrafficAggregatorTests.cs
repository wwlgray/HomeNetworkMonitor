using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// Classification and the minute/hour/day aggregation, against a real (in-memory) Store.
/// No GeoIP files: geolocation is decoration and these tests are about the numbers.
/// </summary>
public class TrafficAggregatorTests : IDisposable
{
    private readonly Store _store = Store.InMemory();
    private readonly GeoIp _geo = new(Path.Combine(Path.GetTempPath(), "hnm-geo-tests-" + Guid.NewGuid().ToString("N")));

    public void Dispose()
    {
        _geo.Dispose();
        _store.Dispose();
    }

    private static FlowRecord Record(string src, string dst, int proto = 6, long octets = 100,
        long revOctets = 0, long packets = 1, long revPackets = 0, int sport = 1000, int dport = 443) =>
        new()
        {
            Src = src, Dst = dst, Proto = proto, Octets = octets, RevOctets = revOctets,
            Packets = packets, RevPackets = revPackets, Sport = sport, Dport = dport,
        };

    [Fact]
    public void Classify_local_to_public_counts_up_and_down()
    {
        var result = TrafficAggregator.Classify(Record("192.168.50.23", "93.184.216.34", octets: 500, revOctets: 1500));
        Assert.NotNull(result);
        Assert.Equal("192.168.50.23", result!.Value.Lan);
        Assert.Equal("93.184.216.34", result.Value.Remote);
        Assert.Equal(443, result.Value.RPort);
        Assert.Equal(500, result.Value.Up);
        Assert.Equal(1500, result.Value.Down);
    }

    [Fact]
    public void Classify_public_to_local_flips_the_pair()
    {
        // The exporter saw a public host sending 900 bytes to the device: down from the
        // device's point of view. The remote port is the remote side's port (443) - the
        // device's own port is not in the packet's src/dst pair.
        var result = TrafficAggregator.Classify(Record("93.184.216.34", "192.168.50.23", octets: 900, revOctets: 200, sport: 443, dport: 51234));
        Assert.NotNull(result);
        Assert.Equal("192.168.50.23", result!.Value.Lan);
        Assert.Equal("93.184.216.34", result.Value.Remote);
        Assert.Equal(443, result.Value.RPort);   // the remote side's port
        Assert.Equal(200, result.Value.Up);      // what the device sent (rev octets)
        Assert.Equal(900, result.Value.Down);    // what it received
    }

    [Theory]
    [InlineData("192.168.50.23", "192.168.50.40")] // local to local
    [InlineData("93.184.216.34", "8.8.8.8")]       // public to public
    [InlineData("100.64.0.1", "93.184.216.34")]    // CGNAT src is local -> counts
    public void Classify_rejects_or_accepts(string src, string dst)
    {
        var result = TrafficAggregator.Classify(Record(src, dst));
        if (src == "100.64.0.1") Assert.NotNull(result);
        else Assert.Null(result);
    }

    [Fact]
    public void A_lookup_that_finds_nothing_never_blanks_a_known_place()
    {
        // The aggregator is built first (it reads the known remotes once), then a row lands that
        // it did not know about - the demo's seed, an import. No GeoIP files here, so the lookup
        // for the first flow finds nothing; the row's place and company must survive it.
        var aggregator = new TrafficAggregator(_store, _geo);
        _store.Execute("INSERT INTO remotes (ip, cc, country, city, org) VALUES ('93.184.216.34', 'US', 'United States', 'Ashburn', 'Example Org');");
        aggregator.Add(Record("192.168.50.23", "93.184.216.34"), DateTimeOffset.UtcNow);
        var (cc, org) = _store.Query("SELECT cc, org FROM remotes WHERE ip='93.184.216.34';",
            r => { r.Read(); return (r.GetString(0), r.GetString(1)); });
        Assert.Equal(("US", "Example Org"), (cc, org));
    }

    [Fact]
    public void Non_tcp_udp_ports_fold_to_zero()
    {
        var aggregator = new TrafficAggregator(_store, _geo);
        var now = new DateTimeOffset(2026, 12, 13, 12, 0, 30, TimeSpan.Zero);
        aggregator.Add(Record("192.168.50.23", "93.184.216.34", proto: 1, dport: 8), now);
        aggregator.Flush();
        var (rport, up) = _store.Query(
            "SELECT rport, up FROM traffic WHERE lan='192.168.50.23';",
            r => { r.Read(); return (r.GetInt32(0), r.GetInt64(1)); });
        Assert.Equal(0, rport);
        Assert.Equal(100, up);
    }

    [Fact]
    public void Same_minute_flows_merge_into_one_row()
    {
        var aggregator = new TrafficAggregator(_store, _geo);
        var baseTime = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        aggregator.Add(Record("192.168.50.23", "93.184.216.34", octets: 100, packets: 2), baseTime);
        aggregator.Add(Record("192.168.50.23", "93.184.216.34", octets: 250, packets: 3), baseTime.AddSeconds(20));
        aggregator.Flush();
        var row = _store.Query(
            "SELECT up, down, pkts, flows FROM traffic;",
            r => { r.Read(); return (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3)); });
        Assert.Equal((350L, 0L, 5L, 2L), row);
    }

    [Fact]
    public void Flush_twice_does_not_double_count()
    {
        var aggregator = new TrafficAggregator(_store, _geo);
        var now = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
        aggregator.Add(Record("192.168.50.23", "93.184.216.34"), now);
        aggregator.Flush();
        aggregator.Flush();
        var up = _store.Query("SELECT up FROM traffic;", r => { r.Read(); return r.GetInt64(0); });
        Assert.Equal(100, up);
    }

    [Fact]
    public void Rollup_folds_old_minutes_into_hours_and_keeps_the_minute_rows()
    {
        var aggregator = new TrafficAggregator(_store, _geo);
        var now = DateTimeOffset.UtcNow;
        // Both minutes are past the hour cutoff (48h) but not the day cutoff (7d), so they fold
        // into traffic_h. The minute rows stay - raw retention is unlimited (the owner's call) -
        // and are marked folded so a later rollup does not sum them again.
        var old = now.AddHours(-72);

        aggregator.Add(Record("192.168.50.23", "93.184.216.34", octets: 100), old);
        aggregator.Add(Record("192.168.50.23", "93.184.216.34", octets: 200), old.AddMinutes(1));
        aggregator.Add(Record("192.168.50.23", "1.1.1.1", octets: 7), now);
        aggregator.Flush();

        aggregator.Rollup(now);

        var kept = _store.Query(
            "SELECT COUNT(*), SUM(folded) FROM traffic WHERE t < @c;",
            r => { r.Read(); return (r.GetInt64(0), r.GetInt64(1)); },
            ("@c", now.AddHours(-48).ToUnixTimeSeconds()));
        Assert.Equal(2, kept.Item1); // the minute rows are kept, not deleted
        Assert.Equal(2, kept.Item2); // ...and both are marked folded

        var unfolded = _store.Query("SELECT COUNT(*) FROM traffic WHERE folded = 0;",
            r => { r.Read(); return r.GetInt64(0); });
        Assert.Equal(1, unfolded); // only the recent minute is still unfolded

        var hourRow = _store.Query(
            "SELECT up, pkts, flows FROM traffic_h WHERE lan='192.168.50.23' AND remote='93.184.216.34';",
            r => { r.Read(); return (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)); });
        Assert.Equal((300L, 2L, 2L), hourRow);

        var noDayYet = _store.Query("SELECT COUNT(*) FROM traffic_d;",
            r => { r.Read(); return r.GetInt64(0); });
        Assert.Equal(0, noDayYet); // the hourly row is not yet 7 days old
    }

    [Fact]
    public void Rollup_folds_old_hours_into_days_and_keeps_the_hour_rows()
    {
        var aggregator = new TrafficAggregator(_store, _geo);
        var now = DateTimeOffset.UtcNow;
        // The minute rows are older than the 7-day daily cutoff, so one Rollup folds them all
        // the way through: traffic -> traffic_h -> traffic_d. Every source row is kept - the
        // hourly rows are marked folded, the minute rows marked folded - nothing is deleted.
        var ancient = now.AddDays(-10);
        aggregator.Add(Record("192.168.50.23", "93.184.216.34", octets: 100), ancient);
        aggregator.Add(Record("192.168.50.23", "93.184.216.34", octets: 200), ancient.AddMinutes(1));
        aggregator.Flush();

        aggregator.Rollup(now);

        var hourRows = _store.Query("SELECT COUNT(*), SUM(folded) FROM traffic_h;",
            r => { r.Read(); return (r.GetInt64(0), r.GetInt64(1)); });
        Assert.Equal(1, hourRows.Item1); // the hourly row is kept
        Assert.Equal(1, hourRows.Item2); // ...and marked folded

        var minuteRows = _store.Query("SELECT COUNT(*), SUM(folded) FROM traffic;",
            r => { r.Read(); return (r.GetInt64(0), r.GetInt64(1)); });
        Assert.Equal(2, minuteRows.Item1); // both minute rows kept
        Assert.Equal(2, minuteRows.Item2); // both marked folded

        var dayRow = _store.Query(
            "SELECT up, pkts, flows FROM traffic_d WHERE lan='192.168.50.23' AND remote='93.184.216.34';",
            r => { r.Read(); return (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)); });
        Assert.Equal((300L, 2L, 2L), dayRow);
    }

    [Fact]
    public void Rollup_is_idempotent()
    {
        var aggregator = new TrafficAggregator(_store, _geo);
        var now = DateTimeOffset.UtcNow;
        aggregator.Add(Record("192.168.50.23", "93.184.216.34", octets: 100), now.AddHours(-72));
        aggregator.Flush();
        // Each fold sums only unfolded rows and marks them, so the second run sums nothing.
        aggregator.Rollup(now);
        aggregator.Rollup(now);
        var up = _store.Query("SELECT up FROM traffic_h;", r => { r.Read(); return r.GetInt64(0); });
        Assert.Equal(100, up); // folded once, not twice
    }

    [Fact]
    public void Remotes_table_gets_one_row_per_new_remote()
    {
        var aggregator = new TrafficAggregator(_store, _geo);
        var now = DateTimeOffset.UtcNow;
        aggregator.Add(Record("192.168.50.23", "93.184.216.34"), now);
        aggregator.Add(Record("192.168.50.23", "93.184.216.34"), now);
        aggregator.Add(Record("192.168.50.23", "1.1.1.1"), now);
        var count = _store.Query("SELECT COUNT(*) FROM remotes;", r => { r.Read(); return r.GetInt64(0); });
        Assert.Equal(2, count);
    }
}