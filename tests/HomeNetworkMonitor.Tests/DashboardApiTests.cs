using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;
using HomeNetworkMonitor.Service;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// The dashboard API: the window/bucket math, the stats payload's shape, and the one hard rule -
/// the payload carries NO IPs and NO MACs. The eye-button endpoint is the only place addresses
/// are handed out, and its answer is signed.
/// </summary>
public class DashboardApiTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"hnm-dash-{Guid.NewGuid():N}.db");
    private readonly List<Store> _open = [];

    private Store Open()
    {
        var store = new Store(_path);
        _open.Add(store);
        return store;
    }

    public void Dispose()
    {
        foreach (var store in _open) store.Dispose();
        _open.Clear();
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            TryDelete(file);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { /* still held; the next run's Open() replaces it */ }
    }

    // ---------------------------------------------------------------- windows and buckets

    [Theory]
    [InlineData("15m", 900)]
    [InlineData("1h", 3600)]
    [InlineData("6h", 21600)]
    [InlineData("24h", 86400)]
    [InlineData("7d", 604800)]
    [InlineData("30d", 2592000)]
    [InlineData("24H", 86400)] // case-insensitive
    public void Known_windows_map_to_their_seconds(string window, int expected) =>
        Assert.Equal(expected, DashboardApi.WindowSeconds(window));

    [Theory]
    [InlineData("")]
    [InlineData("2h")]
    [InlineData("13x")]
    [InlineData("90d")]
    public void An_unknown_window_falls_back_to_one_hour(string window) =>
        Assert.Equal(3600, DashboardApi.WindowSeconds(window));

    [Theory]
    [InlineData(900, 60)]      // 15m -> a minute
    [InlineData(3600, 60)]     // 1h -> a minute (3600/60 = 60)
    [InlineData(21600, 360)]   // 6h -> 6 minutes
    [InlineData(86400, 1440)]  // 24h -> 24 minutes
    [InlineData(604800, 10080)] // 7d -> 2.8h
    [InlineData(2592000, 43200)] // 30d -> 12h
    public void Buckets_follow_the_python_collector_rule(int windowSeconds, int expected) =>
        Assert.Equal(expected, DashboardApi.BucketSeconds(windowSeconds));

    [Fact]
    public void A_window_longer_than_two_days_never_goes_finer_than_an_hour()
    {
        Assert.Equal(3600, DashboardApi.BucketSeconds(172801)); // just over two days: 2881 floored to 3600
        Assert.Equal(43200, DashboardApi.BucketSeconds(2592000)); // 30d -> 12h, already coarser than an hour
    }

    // ---------------------------------------------------------------- the stats payload

    private sealed class Harness : IDisposable
    {
        public Store Store { get; }
        public DeviceInventory Inventory { get; }
        public LiveState Live { get; } = new();
        public TrafficAggregator Traffic { get; }
        public GeoIp Geo { get; }
        public DemoData Demo { get; }
        public FakeRouterPoller Poller { get; }

        public Harness()
        {
            Store = Store.InMemory();
            Inventory = new DeviceInventory(Store);
            Geo = new GeoIp(Path.Combine(Path.GetTempPath(), $"hnm-geo-{Guid.NewGuid():N}"));
            Traffic = new TrafficAggregator(Store, Geo);
            Demo = new DemoData(Store, Traffic, Live, Inventory, new EventStore(Store));
            Poller = new FakeRouterPoller(Store, Inventory);
            Poller.UseFake(Demo.Poll);
        }

        public void Dispose()
        {
            Poller.Dispose();
            Demo.Dispose();
            Geo.Dispose();
            Store.Dispose();
        }
    }

    private static Harness Seed()
    {
        var harness = new Harness();
        harness.Demo.Seed();
        harness.Demo.AddLiveFlow();
        harness.Demo.AddLiveFlow();
        return harness;
    }

    /// <summary>Serialises a payload exactly as /api/stats does: web defaults plus the explicit
    /// snake_case policy, so a test sees the same JSON the browser does.</summary>
    private static string SerialiseAsStats(object payload) =>
        JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        });

    [Fact]
    public void Stats_fills_the_panels_from_seeded_data()
    {
        using var h = Seed();
        var payload = DashboardApi.Stats(h.Store, h.Inventory, h.Live, h.Poller, "24h", null);

        Assert.True(payload.WindowSeconds == 86400);
        Assert.Equal(1440, payload.Bucket);
        Assert.True(payload.Totals.Down > 0, "seeded traffic has download bytes");
        Assert.True(payload.Totals.Up > 0, "seeded traffic has upload bytes");
        Assert.True(payload.Totals.Devices > 0);
        Assert.True(payload.Totals.Remotes > 0);
        Assert.NotEmpty(payload.Devices);
        Assert.NotEmpty(payload.Orgs);
        Assert.NotEmpty(payload.Countries);
        Assert.NotEmpty(payload.Services);
        Assert.NotEmpty(payload.Points);
        Assert.NotEmpty(payload.Timeline);
        Assert.NotEmpty(payload.Remotes);
        Assert.NotEmpty(payload.Inventory);
    }

    [Fact]
    public void Every_reported_client_is_online_and_the_gone_devices_are_returning()
    {
        using var h = Seed();
        // One whole poll, then no more: WaitForFirstPoll returns after the poll's inventory fold,
        // not just after Last is set - waiting on Last.Wan raced the fold (and gave up after ten
        // seconds), which failed under load with fewer than ten devices online.
        h.Poller.FreezeAfterFirstPoll();
        h.Poller.WaitForFirstPoll();
        var payload = DashboardApi.Stats(h.Store, h.Inventory, h.Live, h.Poller, "24h", null);

        // The poller reports ten clients; every one of them must read online, and the two
        // seed-only devices (never reported) must be the only offline ones.
        var online = payload.Inventory.Count(d => d.Online);
        var offline = payload.Inventory.Count(d => !d.Online);
        Assert.Equal(10, online);
        Assert.Equal(2, offline);

        // Returning = seen again 1-7 days ago, first seen more than 7 days ago.
        var now = DateTimeOffset.UtcNow;
        var returning = payload.Inventory.Count(d =>
        {
            var last = DateTimeOffset.FromUnixTimeSeconds(d.LastSeen);
            var first = DateTimeOffset.FromUnixTimeSeconds(d.FirstSeen);
            return now - last >= TimeSpan.FromDays(1) && now - last < TimeSpan.FromDays(7)
                && now - first > TimeSpan.FromDays(7);
        });
        Assert.Equal(2, returning);
    }

    [Fact]
    public void Device_rows_carry_names_only_the_ip_is_used_for_lookup_then_dropped()
    {
        using var h = Seed();
        var payload = DashboardApi.Stats(h.Store, h.Inventory, h.Live, h.Poller, "24h", null);

        // The demo devices are keyed by fake MACs; the payload must name them, never address them.
        Assert.All(payload.Devices, d => Assert.False(string.IsNullOrWhiteSpace(d.Name)));
        Assert.All(payload.Devices, d => Assert.DoesNotContain("192.168", d.Name ?? ""));
        Assert.All(payload.RecentFlows, f => Assert.DoesNotContain("192.168", f.Name ?? ""));
    }

    [Fact]
    public void The_payload_json_holds_no_ip_and_no_mac_anywhere()
    {
        using var h = Seed();
        var payload = DashboardApi.Stats(h.Store, h.Inventory, h.Live, h.Poller, "24h", null);
        // Serialised exactly as /api/stats serialises it, so the check sees the real contract.
        var json = SerialiseAsStats(payload);

        // No dotted-quad that is not a version-like or a count. The demo's fake addresses live on
        // 192.168.50.x and 73.211.14.88; a MAC looks like AABBCC0000xx.
        Assert.DoesNotMatch(new Regex(@"\b192\.168\.50\.\d+\b"), json);
        Assert.DoesNotMatch(new Regex(@"\b73\.211\.14\.88\b"), json);
        Assert.DoesNotMatch(new Regex(@"\b[A-F0-9]{12}\b"), json);
        Assert.DoesNotContain("\"mac\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"ip\"", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_serialised_payload_uses_the_snake_case_names_the_front_end_reads()
    {
        using var h = Seed();
        var payload = DashboardApi.Stats(h.Store, h.Inventory, h.Live, h.Poller, "24h", null);
        var json = SerialiseAsStats(payload);

        // The front end reads these exact names. A camelCase slip here is the bug the dashboard
        // had: undefined fields, Invalid Dates, a flat live rate.
        Assert.Contains("\"live_down_bps\"", json);
        Assert.Contains("\"live_up_bps\"", json);
        Assert.Contains("\"window_s\"", json);
        Assert.Contains("\"first_seen\"", json);
        Assert.Contains("\"last_seen\"", json);
        Assert.Contains("\"proto_name\"", json);
        Assert.Contains("\"down_kbps\"", json);
        Assert.Contains("\"up_kbps\"", json);
    }

    [Fact]
    public void The_lan_filter_narrows_the_payload_to_one_device()
    {
        using var h = Seed();
        var all = DashboardApi.Stats(h.Store, h.Inventory, h.Live, h.Poller, "24h", null);
        var lan = all.Devices[0].Name;
        var filtered = DashboardApi.Stats(h.Store, h.Inventory, h.Live, h.Poller, "24h", "192.168.50.10");

        Assert.Equal("192.168.50.10", filtered.Lan);
        Assert.True(filtered.Totals.Down <= all.Totals.Down);
        Assert.True(filtered.Totals.Devices <= all.Totals.Devices);
        Assert.All(filtered.Devices, d => Assert.Equal(lan, d.Name));
    }

    [Fact]
    public void The_router_view_carries_status_and_clients_but_no_addresses()
    {
        using var h = Seed();
        // One whole poll, then no more: WaitForFirstPoll returns after the poll's inventory fold,
        // not just after Last is set - waiting on Last.Wan raced the fold (and gave up after ten
        // seconds), which failed under load with fewer than ten devices online.
        h.Poller.FreezeAfterFirstPoll();
        h.Poller.WaitForFirstPoll();
        var payload = DashboardApi.Stats(h.Store, h.Inventory, h.Live, h.Poller, "24h", null);

        Assert.NotNull(payload.Router);
        Assert.NotEmpty(payload.Router.Wan);
        Assert.NotEmpty(payload.Router.Clients);
        var json = JsonSerializer.Serialize(payload.Router, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotMatch(new Regex(@"\b\d{1,3}(\.\d{1,3}){3}\b"), json);
        Assert.DoesNotMatch(new Regex(@"\b[A-F0-9]{12}\b"), json);
    }

    [Fact]
    public void The_total_WAN_rate_is_what_the_poller_reported()
    {
        using var h = Seed();
        // Freeze the poller after its first poll and wait on the poll itself - no sleeping, and
        // the snapshot the payload is built from cannot be re-ticked mid-read.
        h.Poller.FreezeAfterFirstPoll();
        h.Poller.WaitForFirstPoll();

        var state = h.Poller.Last;
        var payload = DashboardApi.Stats(h.Store, h.Inventory, h.Live, h.Poller, "24h", null);

        var rt = payload.Router;
        Assert.NotNull(rt);
        // The Total card carries exactly the WAN rate the poller reported - not a re-sum of the
        // per-WAN list. The demo fills the rate; a real Peplink poll fills it with the sum of
        // the clients' live speeds, because the API reports no per-WAN rate.
        Assert.Equal(state.WanDownKbps, rt.WanDownKbps, 3);
        Assert.Equal(state.WanUpKbps, rt.WanUpKbps, 3);
        Assert.True(rt.WanDownKbps > 0, "the demo reports a WAN rate");
        // The per-WAN cards carry exactly what the poller reported.
        Assert.Equal(state.Wan[0].DownKbps, rt.Wan[0].DownKbps);
    }

    // ---------------------------------------------------------------- the eye-button endpoint

    [Fact]
    public void The_eye_endpoint_hands_out_macs_and_ips_and_is_signed()
    {
        using var h = Seed();
        var key = DashboardApi.IpEndpointKey.ReplaceForTests([1, 2, 3, 4]);
        try
        {
            var context = new DefaultHttpContext();
            var result = DashboardApi.MapIpEndpoint(h.Store, context);
            var body = ReadJsonBody(result);

            Assert.NotEmpty(body);
            Assert.True(DashboardApi.VerifyIpResponse(body, context.Response.Headers["X-Ip-Signature"].ToString()));
            // The answer carries the addresses - that is the whole point of the endpoint.
            var json = Encoding.UTF8.GetString(body);
            Assert.Contains("\"mac\"", json);
            Assert.Contains("\"ip\"", json);
        }
        finally
        {
            DashboardApi.IpEndpointKey.ReplaceForTests(key);
        }
    }

    [Fact]
    public void A_tampered_answer_fails_the_signature_check()
    {
        using var h = Seed();
        var key = DashboardApi.IpEndpointKey.ReplaceForTests([9, 9, 9, 9]);
        try
        {
            var context = new DefaultHttpContext();
            var body = ReadJsonBody(DashboardApi.MapIpEndpoint(h.Store, context));
            var signature = context.Response.Headers["X-Ip-Signature"].ToString();

            var tampered = JsonSerializer.Deserialize<JsonElement>(body);
            var list = tampered.EnumerateArray().ToList();
            list[0] = JsonSerializer.SerializeToElement(new { mac = "DEADBEEFDEAD", name = "x", ips = Array.Empty<object>() });
            var changed = JsonSerializer.SerializeToUtf8Bytes(list);

            Assert.False(DashboardApi.VerifyIpResponse(changed, signature));
        }
        finally
        {
            DashboardApi.IpEndpointKey.ReplaceForTests(key);
        }
    }

    private static byte[] ReadJsonBody(IResult result)
    {
        var context = new DefaultHttpContext();
        // Results.Json needs a request-services provider to resolve the JSON result executor,
        // which in turn needs logging.
        context.RequestServices = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IHttpContextAccessor, HttpContextAccessor>()
            .BuildServiceProvider();
        context.Response.Body = new MemoryStream();
        result.ExecuteAsync(context).GetAwaiter().GetResult();
        context.Response.Body.Flush();
        return ((MemoryStream)context.Response.Body).ToArray();
    }
}