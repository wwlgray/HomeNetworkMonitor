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

    /// <summary>A legacy stand-in as the import writes it: keyed by the IP, with its IP history.</summary>
    private void LegacyDevice(string ip, string? name, DateTimeOffset first, DateTimeOffset last,
                              string? tags = null, string? note = null)
    {
        _store.Execute("""
            INSERT INTO devices (mac, name, first_seen, last_seen, online, tags, note)
            VALUES (@ip, @name, @first, @last, 0, @tags, @note)
            """, ("@ip", ip), ("@name", name), ("@first", first.ToString("O")), ("@last", last.ToString("O")),
            ("@tags", tags), ("@note", note));
        _store.Execute("INSERT INTO device_ips (mac, ip, first_seen, last_seen) VALUES (@ip, @ip, @first, @last)",
            ("@ip", ip), ("@first", first.ToString("O")), ("@last", last.ToString("O")));
    }

    private int DeviceCount() => _store.Query("SELECT COUNT(*) FROM devices;", r => { r.Read(); return (int)r.GetInt64(0); });

    [Fact]
    public void A_legacy_device_is_folded_into_the_mac_the_router_reports_on_its_ip()
    {
        // The import keyed a named device by its IP; the first poll sees a MAC on that IP. The
        // owner's name, tags, note and the earlier first-seen move to the real device, and the
        // stand-in is gone - one device, not two.
        LegacyDevice("192.0.2.10", "Office printer", T0.AddDays(-40), T0.AddDays(-1), tags: "office", note: "upstairs");
        var inventory = new DeviceInventory(_store, SampleOui());

        inventory.ApplyClients([Client("192.0.2.10", "02:00:5E:10:00:01", "PRN-123")], T0);

        var devices = _store.Devices();
        var device = Assert.Single(devices);
        Assert.Equal("02005E100001", device.Mac);
        Assert.Equal("Office printer", device.Name);
        Assert.Equal("office", device.Tags);
        Assert.Equal("upstairs", device.Note);
        Assert.Equal(T0.AddDays(-40), device.FirstSeen);
        Assert.True(device.Online);
        Assert.Equal("Office printer", inventory.NameOf("192.0.2.10"));
        Assert.Equal("02005E100001", _store.DeviceForIp("192.0.2.10"));
        Assert.Single(_store.DeviceIps("02005E100001"));
        Assert.Empty(_store.DeviceIps("192.0.2.10"));
    }

    [Fact]
    public void A_name_the_owner_gave_the_real_device_is_kept_over_the_legacy_one()
    {
        var inventory = new DeviceInventory(_store, SampleOui());
        inventory.ApplyClients([Client("192.0.2.11", "02:00:5E:10:00:02")], T0);
        Assert.True(inventory.SetName("02005E100002", "Den TV"));
        LegacyDevice("192.0.2.11", "Old name", T0.AddDays(-5), T0.AddDays(-2));

        inventory.ApplyClients([Client("192.0.2.11", "02:00:5E:10:00:02")], T0.AddMinutes(1));

        Assert.Equal("Den TV", Assert.Single(_store.Devices()).Name);
    }

    [Fact]
    public void The_startup_pass_folds_every_legacy_device_a_real_device_has_held()
    {
        // Seen before the import (or while the poll was down): the IP history already says which
        // real device held the legacy IP, so the start-up pass merges without waiting for a poll.
        var inventory = new DeviceInventory(_store, SampleOui());
        inventory.ApplyClients([Client("192.0.2.20", "02:00:5E:10:00:03"), Client("192.0.2.21", "02:00:5E:10:00:04")], T0);
        LegacyDevice("192.0.2.20", "Kitchen tablet", T0.AddDays(-10), T0.AddDays(-1));
        LegacyDevice("192.0.2.21", null, T0.AddDays(-9), T0.AddDays(-1));
        LegacyDevice("192.0.2.99", "Gone for good", T0.AddDays(-30), T0.AddDays(-20)); // nobody holds this IP

        Assert.Equal(2, _store.MergeLegacyDevices());
        Assert.Equal(0, _store.MergeLegacyDevices()); // idempotent

        Assert.Equal(3, DeviceCount()); // two real devices plus the unclaimed stand-in
        Assert.Equal("Kitchen tablet", _store.Devices().Single(d => d.Mac == "02005E100003").Name);
        Assert.Contains(_store.Devices(), d => d.Mac == "192.0.2.99");
    }

    [Theory]
    [InlineData("192.0.2.10", true)]
    [InlineData("02005E100001", false)]
    [InlineData("AABBCCDDEEFF", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("2001:db8::1", false)]
    public void Legacy_keys_are_the_ipv4_ones(string? key, bool expected) =>
        Assert.Equal(expected, Store.IsLegacyDeviceKey(key));

    [Fact]
    public void DeviceForIp_prefers_the_real_device_over_a_legacy_stand_in()
    {
        var inventory = new DeviceInventory(_store, SampleOui());
        inventory.ApplyClients([Client("192.0.2.30", "02:00:5E:10:00:05")], T0);
        // A stand-in written later than the sighting (a re-run import) must still lose.
        LegacyDevice("192.0.2.30", null, T0, T0.AddHours(1));
        Assert.Equal("02005E100005", _store.DeviceForIp("192.0.2.30"));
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