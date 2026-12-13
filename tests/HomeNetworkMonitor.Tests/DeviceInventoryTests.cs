using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// The MAC-keyed inventory: sightings, IP history, online/offline, the owner's names, and the
/// vendor from the OUI list. Against a real in-memory Store.
/// </summary>
public class DeviceInventoryTests : IDisposable
{
    private readonly Store _store = Store.InMemory();
    private static readonly DateTimeOffset T0 = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    public void Dispose() => _store.Dispose();

    private static ClientInfo Client(string ip, string? mac, string? name = null) =>
        new() { Ip = ip, Mac = mac, Name = name };

    private static OuiLookup SampleOui() => new(new Dictionary<string, string>
    {
        ["001B63"] = "Apple, Inc.",
        ["B827EB"] = "Raspberry Pi Foundation",
    });

    [Fact]
    public void A_sighting_creates_the_device_and_its_ip_history()
    {
        var inventory = new DeviceInventory(_store, SampleOui());
        inventory.ApplyClients([Client("192.168.50.10", "00:1B:63:AA:BB:CC", "Desktop-PC")], T0);

        var devices = _store.Devices();
        var device = Assert.Single(devices);
        Assert.Equal("001B63AABBCC", device.Mac);
        Assert.True(device.Online);
        Assert.Equal(T0, device.FirstSeen);
        Assert.Equal(T0, device.LastSeen);
        Assert.Equal("Apple, Inc.", device.Vendor);
        // The router's name is not stored: only the owner's names persist.
        Assert.Null(device.Name);

        var ips = _store.DeviceIps("001B63AABBCC");
        var ip = Assert.Single(ips);
        Assert.Equal("192.168.50.10", ip.Ip);
    }

    [Fact]
    public void A_second_sighting_moves_last_seen_and_keeps_first_seen()
    {
        var inventory = new DeviceInventory(_store, SampleOui());
        inventory.ApplyClients([Client("192.168.50.10", "00:1B:63:AA:BB:CC")], T0);
        inventory.ApplyClients([Client("192.168.50.11", "00:1B:63:AA:BB:CC")], T0.AddHours(5));

        var device = Assert.Single(_store.Devices());
        Assert.Equal(T0, device.FirstSeen);
        Assert.Equal(T0.AddHours(5), device.LastSeen);
        var ips = _store.DeviceIps("001B63AABBCC");
        Assert.Equal(2, ips.Count);
        Assert.Equal("192.168.50.10", ips[0].Ip);
        Assert.Equal("192.168.50.11", ips[1].Ip);
    }

    [Fact]
    public void A_device_the_router_stops_reporting_goes_offline()
    {
        var inventory = new DeviceInventory(_store, SampleOui());
        inventory.ApplyClients(
        [
            Client("192.168.50.10", "00:1B:63:AA:BB:CC"),
            Client("192.168.50.11", "B8:27:EB:00:00:01"),
        ], T0);
        // Next poll: only the first device is there.
        inventory.ApplyClients([Client("192.168.50.10", "00:1B:63:AA:BB:CC")], T0.AddMinutes(15));

        var devices = _store.Devices();
        Assert.Equal(2, devices.Count);
        Assert.True(devices.Single(d => d.Mac == "001B63AABBCC").Online);
        Assert.False(devices.Single(d => d.Mac == "B827EB000001").Online);
    }

    [Fact]
    public void The_owner_name_is_stored_and_wins_over_the_router_name()
    {
        var inventory = new DeviceInventory(_store, SampleOui());
        inventory.ApplyClients([Client("192.168.50.10", "00:1B:63:AA:BB:CC", "Desktop-PC")], T0);
        Assert.True(inventory.SetName("001B63AABBCC", "My Desktop"));
        Assert.Equal("My Desktop", inventory.NameOf("192.168.50.10"));
        Assert.Equal("My Desktop", inventory.ManualName("001B63AABBCC"));
    }

    [Fact]
    public void Clearing_the_owner_name_falls_back_to_the_router_name()
    {
        var inventory = new DeviceInventory(_store, SampleOui());
        inventory.ApplyClients([Client("192.168.50.10", "00:1B:63:AA:BB:CC", "Desktop-PC")], T0);
        inventory.SetName("001B63AABBCC", "My Desktop");
        inventory.SetName("001B63AABBCC", null);
        Assert.Equal("Desktop-PC", inventory.NameOf("192.168.50.10"));
    }

    [Fact]
    public void A_shared_router_name_is_never_shown()
    {
        var inventory = new DeviceInventory(_store, SampleOui());
        inventory.ApplyClients(
        [
            Client("192.168.50.20", "00:1B:63:AA:BB:CC", "Repeater"),
            Client("192.168.50.21", "00:1B:63:AA:BB:DD", "Repeater"),
        ], T0);
        Assert.Null(inventory.NameOf("192.168.50.20"));
        Assert.Null(inventory.NameOf("192.168.50.21"));
        // The owner can still name one of them by hand.
        inventory.SetName("001B63AABBCC", "Hall Repeater");
        Assert.Equal("Hall Repeater", inventory.NameOf("192.168.50.20"));
        Assert.Null(inventory.NameOf("192.168.50.21"));
    }

    [Fact]
    public void A_client_without_a_mac_is_ignored()
    {
        // No MAC means no device row and no IP history - but the trusted-name map is still built
        // from the poll, so a unique name for a MAC-less client may still be shown (the Python
        // collector's name_of did the same: client_names came from the poll, not the devices).
        var inventory = new DeviceInventory(_store, SampleOui());
        inventory.ApplyClients([Client("192.168.50.10", null, "Ghost")], T0);
        Assert.Empty(_store.Devices());
        Assert.Empty(_store.DeviceIps("000000000000"));
        Assert.Equal("Ghost", inventory.NameOf("192.168.50.10"));
    }

    [Fact]
    public void NormalizeMac_accepts_the_common_formats_and_rejects_the_rest()
    {
        Assert.Equal("001B63AABBCC", DeviceInventory.NormalizeMac("00:1B:63:AA:BB:CC"));
        Assert.Equal("001B63AABBCC", DeviceInventory.NormalizeMac("00-1b-63-aa-bb-cc"));
        Assert.Equal("001B63AABBCC", DeviceInventory.NormalizeMac("001b63aabbcc"));
        Assert.Null(DeviceInventory.NormalizeMac(null));
        Assert.Null(DeviceInventory.NormalizeMac(""));
        Assert.Null(DeviceInventory.NormalizeMac("00:1B:63"));
        Assert.Null(DeviceInventory.NormalizeMac("zz:1B:63:AA:BB:CC"));
    }

    [Fact]
    public void DeviceForIp_finds_the_device_that_had_the_ip_most_recently()
    {
        var inventory = new DeviceInventory(_store, SampleOui());
        inventory.ApplyClients(
        [
            Client("192.168.50.10", "00:1B:63:AA:BB:CC"),
            Client("192.168.50.11", "B8:27:EB:00:00:01"),
        ], T0);
        Assert.Equal("001B63AABBCC", _store.DeviceForIp("192.168.50.10"));
        Assert.Equal("B827EB000001", _store.DeviceForIp("192.168.50.11"));
        Assert.Null(_store.DeviceForIp("192.168.50.99"));
        Assert.Null(_store.DeviceForIp(null));
    }
}