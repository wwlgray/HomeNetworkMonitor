using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;
using HomeNetworkMonitor.Service;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// The devices tab's data: each device's key, tags, live rate and online state, the edit that
/// sets a name and tags by key, and the service's own front-end config reaching the page.
/// Made-up MACs and documentation-range IPs only.
/// </summary>
public class DevicesTabTests : IDisposable
{
    private readonly Store _store = Store.InMemory();
    private readonly DeviceInventory _inventory;
    private readonly GeoIp _geo = new(Path.Combine(Path.GetTempPath(), $"hnm-geo-{Guid.NewGuid():N}"));
    private readonly FakeRouterPoller _poller;
    private List<ClientInfo> _clients = [];

    public DevicesTabTests()
    {
        _inventory = new DeviceInventory(_store);
        _poller = new FakeRouterPoller(_store, _inventory);
        _poller.UseFake(() => new RouterState { Ok = true, Updated = DateTimeOffset.UtcNow, Clients = [.. _clients] });
    }

    public void Dispose()
    {
        _poller.Dispose();
        _geo.Dispose();
        _store.Dispose();
    }

    private static ClientInfo Client(string ip, string mac, string? name, double downKbps = 0, double upKbps = 0) =>
        new() { Ip = ip, Mac = mac, Name = name, DownKbps = downKbps, UpKbps = upKbps, Type = "wireless" };

    private DashboardApi.StatsPayload Stats() =>
        DashboardApi.Stats(_store, _inventory, new LiveState(), _poller, "1h", null);

    [Fact]
    public void Each_device_carries_its_key_tags_and_live_rate_and_never_an_address()
    {
        _clients = [Client("192.0.2.10", "02:00:5E:00:53:01", "Desk-Top", downKbps: 1500, upKbps: 500),
                    Client("192.0.2.11", "02:00:5E:00:53:02", "Phone")];
        _poller.FreezeAfterFirstPoll();
        _poller.WaitForFirstPoll();
        _store.SetDeviceTags("02005E005301", ["office", " Office ", "work"]);

        var payload = Stats();
        var desk = payload.Inventory.Single(d => d.Name == "Desk-Top");

        Assert.Equal(DeviceKeys.For(_store, "02005E005301"), desk.DeviceKey);
        Assert.Equal(["office", "work"], desk.Tags);
        Assert.Equal(2_000_000, desk.RateBps); // 2,000 kbps in bits per second
        Assert.True(desk.Online);
        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        });
        Assert.DoesNotMatch(@"192\.0\.2\.\d+", json);
        Assert.DoesNotMatch(@"(?i)02:?00:?5E:?00:?53:?0[12]", json);
    }

    [Fact]
    public void A_device_that_leaves_the_client_list_is_offline_on_the_next_poll()
    {
        // The poll runs every few seconds and every good poll marks the devices it did not see
        // offline: a device that leaves is on the Offline tab well within two minutes.
        var t0 = DateTimeOffset.UtcNow;
        _inventory.ApplyClients([Client("192.0.2.10", "02:00:5E:00:53:01", "Desk-Top"), Client("192.0.2.11", "02:00:5E:00:53:02", "Phone")], t0);
        Assert.All(Stats().Inventory, d => Assert.True(d.Online));

        _inventory.ApplyClients([Client("192.0.2.10", "02:00:5E:00:53:01", "Desk-Top")], t0.AddSeconds(7));

        var phone = Stats().Inventory.Single(d => d.DeviceKey == DeviceKeys.For(_store, "02005E005302"));
        Assert.False(phone.Online);
        Assert.Equal(t0.ToUnixTimeSeconds(), phone.LastSeen); // the Offline tab sorts on this
    }

    [Fact]
    public void An_edit_by_key_sets_the_name_and_tags_and_an_unknown_key_changes_nothing()
    {
        _inventory.ApplyClients([Client("192.0.2.10", "02:00:5E:00:53:01", null)], DateTimeOffset.UtcNow);
        var key = DeviceKeys.For(_store, "02005E005301");

        Assert.True(DashboardApi.EditDevice(_store, new DashboardApi.DeviceEdit(key, "Den TV", ["media", "den", "MEDIA", ""])));
        var row = _store.Devices().Single();
        Assert.Equal("Den TV", row.Name);
        Assert.Equal(["media", "den"], Store.ParseTags(row.Tags));

        Assert.False(DashboardApi.EditDevice(_store, new DashboardApi.DeviceEdit("0000000000000000", "x", ["y"])));
        Assert.False(DashboardApi.EditDevice(_store, new DashboardApi.DeviceEdit(null, "x", null)));
        Assert.Equal("Den TV", _store.Devices().Single().Name);

        // Clearing: an empty name and no tags.
        Assert.True(DashboardApi.EditDevice(_store, new DashboardApi.DeviceEdit(key, "", [])));
        Assert.Null(_store.Devices().Single().Name);
        Assert.Null(_store.Devices().Single().Tags);
    }

    [Fact]
    public void Tags_are_trimmed_capped_and_free_of_commas()
    {
        var tags = Store.NormalizeTags(["  a,b ", new string('x', 40), "\u0007bell", null, "", "A,B",
                                        "1", "2", "3", "4", "5", "6", "7", "8"]);
        Assert.Equal(Store.MaxTags, tags.Count);
        Assert.Equal("ab", tags[0]);
        Assert.Equal(Store.MaxTagLength, tags[1].Length);
        Assert.Equal("bell", tags[2]);
        Assert.DoesNotContain(tags, t => t.Contains(','));
    }

    [Fact]
    public void The_page_loads_the_services_own_config_not_the_librarys_default()
    {
        var shell = File.ReadAllText(Path.Combine(FindWwwroot(), "dashboard.html"));
        var html = DashboardConfig.PatchShell(shell, null, null, null, null);
        Assert.Contains($"<script src=\"{DashboardConfig.Path}?v={DashboardConfig.AssetVersion}\"></script>", html);
        Assert.DoesNotContain("HomeNetworkMonitor.Dashboard/_dashboard.js", html);

        var config = DashboardConfig.ForLocalService();
        Assert.Contains($"window.HNM.static = \"{DashboardConfig.StaticPrefix}\";", config);
        Assert.Contains("window.HNM.admin = true;", config);
        Assert.Contains("window.HNM.edit = true;", config);
        Assert.DoesNotMatch(@"\d+\.\d+\.\d+\.\d+", Regex.Replace(config, @"lat: [\d.-]+, lon: [\d.-]+", ""));
    }

    private static string FindWwwroot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "HomeNetworkMonitor.Dashboard", "wwwroot");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException();
    }
}
