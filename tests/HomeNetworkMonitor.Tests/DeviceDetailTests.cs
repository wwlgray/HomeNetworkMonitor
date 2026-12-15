using System.Text.Json;
using System.Text.RegularExpressions;
using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;
using HomeNetworkMonitor.Service;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// The device panel: the speed recorder the router poller feeds, the detail one device gets
/// (speed now, Live / 1 hour / 24 hours, current connections), the eye button's one value per
/// click - and the rule that the detail carries no IP and no MAC.
/// </summary>
public class DeviceDetailTests : IDisposable
{
    private readonly Store _store = Store.InMemory();
    private readonly DeviceInventory _inventory;
    private readonly GeoIp _geo = new(Path.Combine(Path.GetTempPath(), $"hnm-geo-{Guid.NewGuid():N}"));
    private readonly TrafficAggregator _traffic;
    private readonly DemoData _demo;
    private readonly FakeRouterPoller _poller;

    public DeviceDetailTests()
    {
        _inventory = new DeviceInventory(_store);
        _traffic = new TrafficAggregator(_store, _geo);
        _demo = new DemoData(_store, _traffic, new LiveState(), _inventory, new EventStore(_store));
        _poller = new FakeRouterPoller(_store, _inventory);
        _poller.UseFake(_demo.Poll);
    }

    public void Dispose()
    {
        _poller.Dispose();
        _demo.Dispose();
        _geo.Dispose();
        _store.Dispose();
        GC.SuppressFinalize(this);
    }

    private void Seed()
    {
        _poller.FreezeAfterFirstPoll();
        _demo.Seed();
        _poller.WaitForFirstPoll();
    }

    private static ClientInfo Client(string mac, double down, double up) =>
        new() { Mac = mac, Ip = "192.168.50.10", DownKbps = down, UpKbps = up, Type = "wireless" };

    // ---------------------------------------------------------------- the recorder

    [Fact]
    public void Each_poll_goes_to_the_live_buffer_and_each_minute_average_to_the_store()
    {
        var rates = new DeviceRates(_store);
        var mac = "AABBCC000001";
        var minute = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000 / 60 * 60);
        rates.Record([Client(mac, 100, 10)], minute.AddSeconds(5));
        rates.Record([Client(mac, 300, 30)], minute.AddSeconds(10));
        Assert.Empty(_store.DeviceRateSeries(mac, 0, 60)); // the minute is not over yet

        rates.Record([Client(mac, 50, 5)], minute.AddSeconds(65)); // the next minute closes it
        var stored = Assert.Single(_store.DeviceRateSeries(mac, 0, 60));
        Assert.Equal((minute.ToUnixTimeSeconds(), 200.0, 20.0), stored);

        var live = rates.Live(mac, 0);
        Assert.Equal([100.0, 300.0, 50.0], live.Select(p => p.DownKbps!.Value));
    }

    [Fact]
    public void The_live_buffer_keeps_five_minutes_and_a_device_with_no_mac_is_ignored()
    {
        var rates = new DeviceRates(_store);
        var t0 = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        rates.Record([Client("AABBCC000001", 1, 1), Client("not-a-mac", 5, 5)], t0);
        rates.Record([Client("AABBCC000001", 2, 2)], t0.AddSeconds(DeviceDetailLimits.LiveSeconds + 1));
        Assert.Equal([2.0], rates.Live("AABBCC000001", 0).Select(p => p.DownKbps!.Value));
    }

    [Fact]
    public void A_series_has_one_point_per_bucket_and_a_null_where_there_was_no_reading()
    {
        var rates = new DeviceRates(_store);
        var mac = "AABBCC000002";
        var now = 1_800_000_000L / 600 * 600;
        _store.AddDeviceRates(now - 1200, [(mac, 400, 40)]);
        _store.AddDeviceRates(now - 1140, [(mac, 200, 20)]);
        var series = rates.Series(mac, now, 3600, 600);
        Assert.Equal(7, series.Count); // an hour of ten-minute buckets, both ends included
        Assert.Equal(300, series.Single(p => p.T == now - 1200).DownKbps);
        Assert.Null(series.Single(p => p.T == now - 600).DownKbps);
    }

    [Fact]
    public void Old_speeds_are_pruned_after_the_retention()
    {
        var mac = "AABBCC000003";
        var now = 1_800_000_000L;
        _store.AddDeviceRates(now - (long)Store.DeviceRateRetention.TotalSeconds - 60, [(mac, 1, 1)]);
        _store.AddDeviceRates(now - 60, [(mac, 2, 2)]);
        Assert.Equal(1, _store.PruneDeviceRates(now - (long)Store.DeviceRateRetention.TotalSeconds));
        Assert.Single(_store.DeviceRateSeries(mac, 0, 60));
    }

    // ---------------------------------------------------------------- the detail

    [Fact]
    public void A_device_key_gets_its_speed_charts_and_connections()
    {
        Seed();
        _demo.SeedDeviceRates(DateTimeOffset.UtcNow);
        var mac = DemoData.DemoMac(0);
        var key = DeviceKeys.For(_store, mac);
        var detail = DeviceDetailApi.Build(_store, _inventory, _poller, key, DateTimeOffset.UtcNow)!;

        Assert.Equal(key, detail.DeviceKey);
        Assert.False(string.IsNullOrWhiteSpace(detail.Name));
        Assert.True(detail.Online);
        Assert.NotNull(detail.SpeedT); // on the router's client list
        var client = _poller.Last.Clients.Single(c => c.Mac == mac);
        Assert.Equal(client.DownKbps, detail.DownKbps);
        Assert.Equal(client.UpKbps, detail.UpKbps);
        Assert.NotEmpty(detail.Live); // the first poll went to the recorder
        Assert.Equal(61, detail.Hour.Count);
        Assert.Equal(145, detail.Day.Count);
        Assert.Contains(detail.Day, p => p.DownKbps is > 0);
        Assert.NotEmpty(detail.Connections);
        Assert.All(detail.Connections, c =>
        {
            Assert.Matches("^[0-9a-f]{16}$", c.RemoteKey);
            Assert.True(c.UpBytes + c.DownBytes > 0);
        });
        // Busiest first.
        var totals = detail.Connections.Select(c => c.UpBytes + c.DownBytes).ToList();
        Assert.Equal(totals.OrderByDescending(x => x), totals);
    }

    [Fact]
    public void The_detail_json_holds_no_ip_and_no_mac()
    {
        Seed();
        var key = DeviceKeys.For(_store, DemoData.DemoMac(0));
        var json = JsonSerializer.Serialize(DeviceDetailApi.Build(_store, _inventory, _poller, key, DateTimeOffset.UtcNow),
            PushPayloadJson.Options);
        Assert.DoesNotMatch(new Regex(@"\b192\.168\.50\.\d+\b"), json);
        Assert.DoesNotMatch(new Regex(@"(?i)\baabbcc0000[0-9a-f]{2}\b"), json);
        // The demo's remote hosts are on public ranges; none of them may appear.
        Assert.DoesNotMatch(new Regex(@"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b"), json);
        Assert.DoesNotContain("\"ip\"", json);
        Assert.DoesNotContain("\"mac\"", json);
    }

    [Fact]
    public void Another_devices_traffic_on_a_reused_address_is_not_this_devices()
    {
        Seed();
        // Device 1's address is handed to a newcomer: its traffic is the newcomer's now.
        var newcomer = "AABBCC0000F0";
        _store.TouchDevice(newcomer, DemoData.DemoIp(1), DateTimeOffset.UtcNow.AddMinutes(1));
        var old = DeviceDetailApi.Build(_store, _inventory, _poller, DeviceKeys.For(_store, DemoData.DemoMac(1)), DateTimeOffset.UtcNow)!;
        Assert.Empty(old.Connections);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0123456789abcdef")] // well formed, but no device has it
    [InlineData("0123456789ABCDEF")] // keys are lower case
    [InlineData("../../etc/passwd")]
    public void An_unknown_or_malformed_key_gets_nothing(string? key)
    {
        Seed();
        Assert.Null(DeviceDetailApi.Build(_store, _inventory, _poller, key, DateTimeOffset.UtcNow));
        Assert.Null(DeviceDetailApi.Reveal(_store, "ip", key));
    }

    [Fact]
    public void The_eye_gives_one_value_per_ask()
    {
        Seed();
        var key = DeviceKeys.For(_store, DemoData.DemoMac(2));
        Assert.Equal(DemoData.DemoIp(2), DeviceDetailApi.Reveal(_store, "ip", key));
        Assert.Equal("AA:BB:CC:00:00:02", DeviceDetailApi.Reveal(_store, "mac", key));
        Assert.Null(DeviceDetailApi.Reveal(_store, "everything", key));
    }
}
