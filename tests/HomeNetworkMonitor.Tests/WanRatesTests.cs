using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// Per-WAN rates from the router's interface counters: the arithmetic, the MAC match between a
/// WAN and its interface, and the backend that adds them to a poll. No router, no SNMP: a fake
/// counter source stands in, with documentation-range addresses and made-up MACs.
/// </summary>
public class WanRatesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    private static Dictionary<int, WanCounters> Reading(params (int Wan, ulong In, ulong Out)[] rows) =>
        rows.ToDictionary(r => r.Wan, r => new WanCounters(r.In, r.Out));

    // ---------------------------------------------------------------- the arithmetic

    [Fact]
    public void Two_readings_give_kbps_from_the_octet_deltas()
    {
        var tracker = new WanRateTracker();
        Assert.Empty(tracker.Update(Reading((1, 1_000_000, 500_000)), T0)); // nothing to subtract yet

        // 10 s later: 12,500,000 octets in = 100,000,000 bits = 10,000 kbps; 1,250,000 out = 1,000 kbps.
        var rates = tracker.Update(Reading((1, 13_500_000, 1_750_000)), T0.AddSeconds(10));

        Assert.Equal(10_000, rates[1].DownKbps, 6);
        Assert.Equal(1_000, rates[1].UpKbps, 6);
    }

    [Fact]
    public void A_counter_that_went_backwards_gives_no_rate_and_starts_over()
    {
        var tracker = new WanRateTracker();
        tracker.Update(Reading((1, 9_000_000, 9_000_000)), T0);
        Assert.Empty(tracker.Update(Reading((1, 100, 100)), T0.AddSeconds(5))); // a reboot reset the counters
        var rates = tracker.Update(Reading((1, 1_250_100, 100)), T0.AddSeconds(10));
        Assert.Equal(2_000, rates[1].DownKbps, 6);
        Assert.Equal(0, rates[1].UpKbps, 6);
    }

    [Fact]
    public void A_gap_longer_than_two_minutes_gives_no_rate()
    {
        var tracker = new WanRateTracker();
        tracker.Update(Reading((1, 0, 0)), T0);
        Assert.Empty(tracker.Update(Reading((1, 1_000_000, 0)), T0 + WanRateTracker.MaxGap + TimeSpan.FromSeconds(1)));
    }

    // ---------------------------------------------------------------- matching WANs to interfaces

    [Fact]
    public void The_walk_maps_each_mac_to_its_interface_and_drops_shared_and_empty_ones()
    {
        var walk = new (string, byte[])[]
        {
            ("1.3.6.1.2.1.2.2.1.6.1", []),                                         // loopback: no address
            ("1.3.6.1.2.1.2.2.1.6.2", [0x02, 0x00, 0x5E, 0x00, 0x53, 0x01]),        // WAN 1's port
            ("1.3.6.1.2.1.2.2.1.6.3", [0x02, 0x00, 0x5E, 0x00, 0x53, 0x02]),        // WAN 2's port
            ("1.3.6.1.2.1.2.2.1.6.4", [0x02, 0x00, 0x5E, 0x00, 0x53, 0x09]),        // a bridge...
            ("1.3.6.1.2.1.2.2.1.6.5", [0x02, 0x00, 0x5E, 0x00, 0x53, 0x09]),        // ...and its port share a MAC
            ("1.3.6.1.2.1.2.2.1.6.6", [0, 0, 0, 0, 0, 0]),                          // a tunnel
        };

        var map = WanInterfaceMap.FromIfPhysAddress(walk);

        Assert.Equal(2, map.Count);
        Assert.Equal(2, map["02005E005301"]);
        Assert.Equal(3, map["02005E005302"]);
    }

    [Fact]
    public void Wans_are_matched_by_mac_and_the_rest_are_named()
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["02005E005301"] = 2 };
        var wans = new[]
        {
            new WanStatus { Id = 1, Mac = "02:00:5e:00:53:01" },
            new WanStatus { Id = 2, Mac = "02:00:5E:00:53:77" },
            new WanStatus { Id = 3 },
            new WanStatus { Id = 4, Mac = "02:00:5E:00:53:04", Enable = false },
        };
        var unmatched = new List<string>();

        var matched = WanInterfaceMap.Match(wans, map, unmatched);

        Assert.Equal(new Dictionary<int, int> { [1] = 2 }, matched);
        Assert.Equal(2, unmatched.Count);
        Assert.Contains(unmatched, u => u.StartsWith("WAN 2:") && u.Contains("no interface"));
        Assert.Contains(unmatched, u => u.StartsWith("WAN 3:") && u.Contains("no MAC"));
    }

    [Fact]
    public void The_ip_address_table_maps_each_address_to_its_interface()
    {
        var walk = new (string, int)[]
        {
            ("1.3.6.1.2.1.4.20.1.2.127.0.0.1", 1),
            ("1.3.6.1.2.1.4.20.1.2.192.0.2.1", 4),      // the LAN side
            ("1.3.6.1.2.1.4.20.1.2.198.51.100.23", 7),  // a WAN
            ("1.3.6.1.2.1.4.20.1.2.203.0.113.9", 9),    // another WAN
            ("1.3.6.1.2.1.4.20.1.2.not.an.ip.x", 3),
            ("1.3.6.1.2.1.2.2.1.6.5", 5),               // a different table
        };

        var map = WanInterfaceMap.FromIpAddrTable(walk);

        Assert.Equal(7, map["198.51.100.23"]);
        Assert.Equal(9, map["203.0.113.9"]);
        Assert.Equal(4, map["192.0.2.1"]);
        Assert.Equal(4, map.Count); // loopback, LAN and the two WANs; the bad row and the other table are skipped
        Assert.DoesNotContain(map.Keys, k => k.Contains("not"));
    }

    [Fact]
    public void A_wan_with_no_mac_is_matched_by_its_ip_then_by_its_name()
    {
        // The Peplink reports no MAC for its WANs: Starlink and the cellular WAN are placed by the
        // address each holds, a WAN with no address by an interface carrying its name.
        var byMac = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["02005E005301"] = 2 };
        var byIp = new Dictionary<string, int> { ["198.51.100.23"] = 7, ["203.0.113.9"] = 9 };
        var byName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { ["wan6"] = 12 };
        var wans = new[]
        {
            new WanStatus { Id = 1, Name = "Cable", Mac = "02:00:5E:00:53:01", Ip = "198.51.100.23" }, // MAC wins
            new WanStatus { Id = 2, Name = "Starlink", Ip = "198.51.100.23" },
            new WanStatus { Id = 3, Name = "TMobile", Ip = "203.0.113.9" },
            new WanStatus { Id = 6, Name = "WAN6" },
            new WanStatus { Id = 7, Name = "Spare", Ip = "203.0.113.200" },
        };
        var unmatched = new List<string>();

        var matched = WanInterfaceMap.Match(wans, byMac, unmatched, byIp, byName);

        Assert.Equal(2, matched[1]);
        Assert.Equal(7, matched[2]);
        Assert.Equal(9, matched[3]);
        Assert.Equal(12, matched[6]);
        var reason = Assert.Single(unmatched);
        Assert.StartsWith("WAN 7:", reason);
        Assert.Contains("no interface holds its IP", reason);
    }

    [Fact]
    public void Interface_names_two_interfaces_share_are_not_used()
    {
        var map = WanInterfaceMap.FromIfName([("1.3.6.1.2.1.31.1.1.1.1.3", "eth0"), ("1.3.6.1.2.1.31.1.1.1.1.4", "eth0"), ("1.3.6.1.2.1.31.1.1.1.1.5", "wan1")]);
        Assert.False(map.ContainsKey("eth0"));
        Assert.Equal(5, map["WAN1"]);
    }

    // ---------------------------------------------------------------- the backend

    private sealed class FakeBackend(Func<RouterState> poll) : IRouterBackendOwner
    {
        public string Name => "peplink";
        public Task<RouterState> PollAsync(CancellationToken cancellation = default) => Task.FromResult(poll());
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeCounters : IWanCounterSource
    {
        public Queue<Dictionary<int, WanCounters>> Readings { get; } = new();
        public Exception? Throw;
        public List<string> Unmatched { get; } = [];
        public Task<IReadOnlyDictionary<int, WanCounters>> ReadAsync(IReadOnlyList<WanStatus> wans,
            ICollection<string> unmatched, CancellationToken cancellation)
        {
            if (Throw is not null) throw Throw;
            foreach (var u in Unmatched) unmatched.Add(u);
            return Task.FromResult<IReadOnlyDictionary<int, WanCounters>>(Readings.Dequeue());
        }
        public void Dispose() { }
    }

    private static RouterState TwoWans() => new()
    {
        Ok = true,
        Updated = T0,
        Wan =
        [
            new WanStatus { Id = 1, Name = "WAN 1", Mac = "02:00:5E:00:53:01" },
            new WanStatus { Id = 2, Name = "WAN 2", Mac = "02:00:5E:00:53:02" },
        ],
        DownKbps = 777, UpKbps = 77, WanDownKbps = 777, WanUpKbps = 77, // the clients' live speeds
    };

    [Fact]
    public async Task The_backend_fills_each_wan_and_the_total_becomes_their_sum()
    {
        var now = T0;
        var counters = new FakeCounters();
        counters.Readings.Enqueue(Reading((1, 0, 0), (2, 0, 0)));
        counters.Readings.Enqueue(Reading((1, 12_500_000, 1_250_000), (2, 2_500_000, 250_000)));
        using var backend = new WanRateBackend(new FakeBackend(TwoWans), counters, () => now);

        var first = await backend.PollAsync();
        Assert.Equal(0, first.Wan[0].DownKbps);
        Assert.Equal(777, first.WanDownKbps); // no rates yet: the clients' total stands

        now = T0.AddSeconds(10);
        var second = await backend.PollAsync();

        Assert.Equal(10_000, second.Wan[0].DownKbps, 6);
        Assert.Equal(1_000, second.Wan[0].UpKbps, 6);
        Assert.Equal(2_000, second.Wan[1].DownKbps, 6);
        Assert.Equal(12_000, second.WanDownKbps, 6);
        Assert.Equal(1_200, second.WanUpKbps, 6);
        Assert.Empty(backend.Status.Unmatched);
    }

    [Fact]
    public async Task A_wan_without_a_rate_keeps_the_clients_total_and_is_reported()
    {
        var now = T0;
        var counters = new FakeCounters();
        counters.Unmatched.Add("WAN 2: no interface carries its MAC");
        counters.Readings.Enqueue(Reading((1, 0, 0)));
        counters.Readings.Enqueue(Reading((1, 12_500_000, 0)));
        using var backend = new WanRateBackend(new FakeBackend(TwoWans), counters, () => now);

        await backend.PollAsync();
        now = T0.AddSeconds(10);
        var state = await backend.PollAsync();

        Assert.Equal(10_000, state.Wan[0].DownKbps, 6);
        Assert.Equal(0, state.Wan[1].DownKbps);
        Assert.Equal(777, state.WanDownKbps); // a partial sum would understate the total
        Assert.Equal(["WAN 2: no interface carries its MAC"], backend.Status.Unmatched);
    }

    [Fact]
    public async Task A_counter_source_that_fails_never_fails_the_poll()
    {
        var counters = new FakeCounters { Throw = new TimeoutException("no answer from the router's SNMP agent") };
        using var backend = new WanRateBackend(new FakeBackend(TwoWans), counters);

        var state = await backend.PollAsync();

        Assert.True(state.Ok);
        Assert.Equal(2, state.Wan.Count);
        Assert.Equal(777, state.WanDownKbps);
        Assert.Equal("no answer from the router's SNMP agent", backend.Status.LastError);
    }

    [Fact]
    public async Task A_failed_router_poll_is_passed_through_untouched()
    {
        var counters = new FakeCounters();
        using var backend = new WanRateBackend(new FakeBackend(() => new RouterState { Ok = false, Error = "login failed" }), counters);
        var state = await backend.PollAsync();
        Assert.False(state.Ok);
        Assert.Equal("login failed", state.Error);
    }

    [Fact]
    public void The_wan_mac_is_read_from_the_router_answer()
    {
        var json = System.Text.Json.JsonDocument.Parse("""
            {"stat":"ok","response":{"order":[1],"1":{"name":"WAN 1","mac":"02:00:5E:00:53:01","statusLed":"green"}}}
            """).RootElement;
        Assert.Equal("02:00:5E:00:53:01", Assert.Single(PeplinkClient.ParseWan(json)).Mac);
    }
}
