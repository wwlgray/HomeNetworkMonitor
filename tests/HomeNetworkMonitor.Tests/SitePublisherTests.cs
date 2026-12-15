using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;
using HomeNetworkMonitor.Service;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// The website publisher: what it sends, what it must never send, and what happens when the site
/// is down, the URL is wrong, or the site asks for history. Against a real in-memory Store with
/// the demo fixtures, and a fake HTTP handler standing in for the site - no network anywhere.
/// </summary>
public class SitePublisherTests : IDisposable
{
    private readonly Store _store = Store.InMemory();
    private readonly FakeSite _site = new();
    private readonly DeviceInventory _inventory;
    private readonly LiveState _live = new();
    private readonly GeoIp _geo;
    private readonly TrafficAggregator _traffic;
    private readonly EventStore _events;
    private readonly DemoData _demo;
    private readonly FakeRouterPoller _poller;

    public SitePublisherTests()
    {
        _inventory = new DeviceInventory(_store);
        _geo = new GeoIp(Path.Combine(Path.GetTempPath(), $"hnm-geo-{Guid.NewGuid():N}"));
        _traffic = new TrafficAggregator(_store, _geo);
        _events = new EventStore(_store);
        _demo = new DemoData(_store, _traffic, _live, _inventory, _events);
        _poller = new FakeRouterPoller(_store, _inventory);
        _poller.UseFake(_demo.Poll);
    }

    public void Dispose()
    {
        _poller.Dispose();
        _demo.Dispose();
        _geo.Dispose();
        _store.Dispose();
    }

    /// <summary>A publisher with its own fake site. The poller is frozen after its first poll so
    /// the router state the payload is built from never moves under the test.</summary>
    private SitePublisher Publisher() =>
        new(_store, new IngestHost(_store, _geo, _live), _inventory, _poller, new HttpClient(_site));

    private void Seed()
    {
        // Freeze before the seed so the poller's fold cannot race the seed's own ApplyClients.
        _poller.FreezeAfterFirstPoll();
        _demo.Seed();
        _poller.WaitForFirstPoll();
        _seeded = true;
    }

    private bool _seeded;

    /// <summary>A publisher wired to the fixture. When the fixture has been seeded, the publisher
    /// is told: the demo's events are a backlog, and the first tick should push them without
    /// waiting out the batch interval against a clock the publisher cannot see.</summary>
    private SitePublisher SeededPublisher()
    {
        var publisher = Publisher();
        if (_seeded) publisher.NoteEventsSeededForTest();
        return publisher;
    }

    /// <summary>A store with no traffic history and an events table holding exactly the rows a
    /// test wants. The demo seed is the wrong shape for these tests: 30 days of traffic at
    /// minute resolution cannot be reasoned about, and its 42 events at random times cannot.</summary>
    private static Store FreshStore() => Store.InMemory();

    private static SyslogEntry Entry(string kind = "fw", DateTimeOffset? when = null, string? dst = null,
        string? action = null, string? conn = null, string? direction = null, string? proto = null,
        int? spt = null, int? dpt = null, string? message = null, int? severity = null) =>
        new()
        {
            Kind = kind, ReceivedAt = when ?? DateTimeOffset.UtcNow, Severity = severity,
            Action = action, Direction = direction, Conn = conn, Src = "192.168.50.10", Dst = dst,
            Proto = proto, Spt = spt, Dpt = dpt, Message = message,
        };

    // ---------------------------------------------------------------- URL normalisation

    [Theory]
    [InlineData("https://example.com", "https://example.com/network/push")]
    [InlineData("https://example.com/", "https://example.com/network/push")]
    [InlineData("https://example.com/network/push", "https://example.com/network/push")]
    [InlineData("https://example.com/api/network/push", "https://example.com/network/push")] // the old endpoint moves to the new one
    [InlineData("HTTPS://Example.com", "https://example.com/network/push")]
    [InlineData("https://example.com:8443", "https://example.com:8443/network/push")]
    [InlineData("https://example.com/site", "https://example.com/site/network/push")]
    public void A_site_url_normalises_to_the_push_endpoint(string url, string expected)
    {
        Assert.True(SitePublisher.TrySiteUrl(url, out var endpoint));
        Assert.Equal(expected, endpoint);
    }

    [Theory]
    [InlineData("http://example.com")]   // not https: the signature proves who sent it, not that nobody read it
    [InlineData("example.com")]          // not absolute
    [InlineData("https://user:pass@example.com")] // credentials in a URL are a mistake
    [InlineData("ftp://example.com")]
    public void A_url_that_is_not_https_is_refused(string url)
    {
        Assert.False(SitePublisher.TrySiteUrl(url, out _));
    }

    // ---------------------------------------------------------------- rollup windows

    [Fact]
    public void Rollup_windows_land_on_five_minute_boundaries_and_cover_the_range()
    {
        var from = DateTimeOffset.FromUnixTimeSeconds(0).AddSeconds(60);  // 00:01
        var to = DateTimeOffset.FromUnixTimeSeconds(0).AddSeconds(660);   // 00:11
        var windows = SitePublisher.RollupWindowsFor(from, to);

        // 00:00-00:05, 00:05-00:10, 00:10-00:11: aligned to the boundary, clamped to the range.
        Assert.Equal(3, windows.Count);
        Assert.Equal(0, windows[0].Start.ToUnixTimeSeconds());
        Assert.Equal(300, windows[0].End.ToUnixTimeSeconds());
        Assert.Equal(300, windows[1].Start.ToUnixTimeSeconds());
        Assert.Equal(600, windows[1].End.ToUnixTimeSeconds());
        Assert.Equal(600, windows[2].Start.ToUnixTimeSeconds());
        Assert.Equal(660, windows[2].End.ToUnixTimeSeconds());
    }

    [Fact]
    public void Rollup_windows_cover_nothing_when_the_range_is_empty_or_inverted()
    {
        var t = DateTimeOffset.FromUnixTimeSeconds(300);
        Assert.Empty(SitePublisher.RollupWindowsFor(t, t));
        Assert.Empty(SitePublisher.RollupWindowsFor(t, t.AddSeconds(-60)));
    }

    // ---------------------------------------------------------------- settings on and off

    [Fact]
    public void Pushing_stays_off_until_a_site_url_is_configured()
    {
        using var publisher = Publisher();
        Assert.False(publisher.IsEnabled);
        // Off means no key is generated either: nothing is created until there is somewhere to push.
        Assert.Null(_store.GetSetting(SettingsStore.SitePushKey));
    }

    [Fact]
    public void An_invalid_url_leaves_pushing_off()
    {
        _store.SetSetting(SettingsStore.SiteUrlKey, "http://example.com");
        using var publisher = Publisher();
        publisher.ApplySettings();
        Assert.False(publisher.IsEnabled);
        Assert.Null(_store.GetSetting(SettingsStore.SitePushKey));
    }

    [Fact]
    public void A_valid_url_turns_pushing_on_and_generates_the_key_once()
    {
        _store.SetSetting(SettingsStore.SiteUrlKey, "https://example.com");
        using var publisher = Publisher();
        publisher.ApplySettings();
        Assert.True(publisher.IsEnabled);

        var first = _store.GetSetting(SettingsStore.SitePushKey);
        Assert.NotNull(first);
        Assert.StartsWith("-----BEGIN", first);

        // Re-applying the same URL changes nothing: no second key, still on.
        publisher.ApplySettings();
        Assert.Equal(first, _store.GetSetting(SettingsStore.SitePushKey));
        Assert.True(publisher.IsEnabled);

        // Clearing the URL turns pushing off again.
        _store.SetSetting(SettingsStore.SiteUrlKey, "");
        publisher.ApplySettings();
        Assert.False(publisher.IsEnabled);
    }

    /// <summary>A 12-hex-digit pattern that will not match inside a longer run of hex: a
    /// device_key is 16 hex digits, and a naive <c>[0-9A-F]{12}</c> matches inside it. The
    /// boundaries make the pattern mean "exactly 12 hex digits", which is what a MAC is.</summary>
    private static readonly Regex MacRegex = new(@"(?<![0-9A-Fa-f])[0-9A-Fa-f]{12}(?![0-9A-Fa-f])",
        RegexOptions.Compiled);

    /// <summary>A 16-hex-digit pattern that will not match inside a longer run of hex. A MAC is
    /// 12 hex digits and a device_key is 16, so with boundaries the two never confuse each other.</summary>
    private static Regex KeyRegex(int length = DeviceKeys.KeyLength) =>
        new($@"(?<![0-9A-Fa-f])[0-9A-Fa-f]{{{length}}}(?![0-9A-Fa-f])", RegexOptions.Compiled);

    // ---------------------------------------------------------------- the snapshot payload

    [Fact]
    public void The_snapshot_marks_exactly_the_routers_active_clients_online()
    {
        // "Devices online" on the site counts the snapshot's online rows, so they must be the
        // router's active client list - every client, named or not, traffic or not - and nothing
        // else. Measured at a moment with no traffic in the window, so traffic cannot stand in.
        Seed();
        using var publisher = Publisher();
        var clients = _poller.Last.Clients
            .Select(c => DeviceInventory.NormalizeMac(c.Mac))
            .Where(m => m is not null)
            .Select(m => DeviceKeys.For(_store, m!))
            .ToHashSet();
        Assert.NotEmpty(clients);

        var quiet = publisher.BuildSnapshot(_demo.SeededAt.AddDays(1), windowSeconds: 30);

        var online = quiet.Devices.Where(d => d.Online is true).Select(d => d.DeviceKey).ToHashSet();
        Assert.Equal(clients, online);
        Assert.All(quiet.Devices, d => Assert.False(string.IsNullOrWhiteSpace(d.Name)));
        Assert.Equal(quiet.Devices.Count, quiet.Devices.Select(d => d.DeviceKey).Distinct().Count());
    }

    [Fact]
    public void The_snapshot_carries_each_wans_rate_and_the_total_card_number()
    {
        // The site shows the same WAN cards as home: each WAN's own rate, and the Total card's
        // number (the WAN sum when the router gives per-WAN rates, else the clients' speeds).
        Seed();
        using var publisher = Publisher();
        var state = _poller.Last;
        Assert.Contains(state.Wan, w => w.DownKbps > 0); // the demo fills per-WAN rates

        var snapshot = publisher.BuildSnapshot(_demo.SeededAt);

        Assert.Equal(state.Wan.Select(w => (w.Id, w.DownKbps, w.UpKbps)),
                     snapshot.Router_.Wan.Select(w => (w.Id, w.DownKbps, w.UpKbps)));
        Assert.Equal(state.WanDownKbps, snapshot.Router_.DownKbps);
        Assert.Equal(state.WanUpKbps, snapshot.Router_.UpKbps);
    }

    [Fact]
    public void The_snapshot_carries_what_the_devices_tab_and_wan_cards_show()
    {
        // The site's Devices tab sorts online devices by live speed and shows vendor and tags; its
        // Devices online card splits wired from wireless; its WAN cards show type and uptime.
        Seed();
        using var publisher = Publisher();
        var state = _poller.Last;
        var client = state.Clients.First(c => DeviceInventory.NormalizeMac(c.Mac) is not null);
        var mac = DeviceInventory.NormalizeMac(client.Mac)!;
        _store.SetDeviceTags(mac, ["kids", "tv"]);

        var snapshot = publisher.BuildSnapshot(_demo.SeededAt);

        var row = snapshot.Devices.Single(d => d.DeviceKey == DeviceKeys.For(_store, mac));
        Assert.Equal(Math.Round((client.DownKbps + client.UpKbps) * 1000), row.RateBps);
        Assert.NotNull(row.ConnType);
        Assert.NotNull(row.Vendor);
        Assert.Equal(client.Type, row.ConnType);
        Assert.Equal(["kids", "tv"], row.Tags!.OrderBy(t => t));
        Assert.Equal(_store.Devices().Single(d => d.Mac == mac).Vendor, row.Vendor);
        Assert.Equal(state.Wan.Select(w => (w.Id, w.Type, w.Uptime)),
                     snapshot.Router_.Wan.Select(w => (w.Id, w.Type, w.Uptime)));
        // Rollup rows stay plain numbers: a window has no live speed.
        var rollup = publisher.BuildRollup(_demo.SeededAt);
        Assert.All(rollup.Devices, d => Assert.Null(d.RateBps));
    }

    [Fact]
    public void Every_snapshot_device_row_carries_the_inventorys_first_sighting()
    {
        // The site's New & returning card reads first_seen. It cannot work it out itself: its
        // rollups reach back 30 days and only hold devices that moved traffic, so a quiet device
        // looked new on every refresh. Home sends its inventory's value on every keyed row.
        Seed();
        using var publisher = Publisher();
        var snapshot = publisher.BuildSnapshot(_demo.SeededAt);

        var byKey = _store.Devices().Where(d => !Store.IsLegacyDeviceKey(d.Mac))
            .ToDictionary(d => DeviceKeys.For(_store, d.Mac), d => d.FirstSeen.ToUnixTimeSeconds());
        var keyed = snapshot.Devices.Where(d => byKey.ContainsKey(d.DeviceKey)).ToList();
        Assert.NotEmpty(keyed);
        Assert.All(keyed, d => Assert.Equal(byKey[d.DeviceKey], d.FirstSeen));
        // Days-old devices are not sent as fresh: the demo seeds some first seen weeks ago.
        Assert.Contains(keyed, d => d.FirstSeen < _demo.SeededAt.AddDays(-2).ToUnixTimeSeconds());
        Assert.Contains("\"first_seen\":", PushPayloadJson.Write(snapshot));
    }

    [Fact]
    public void A_default_snapshot_carries_companies_map_points_services_and_hosts_at_any_second()
    {
        // The site's map and panels drew nothing: the 30-second window missed the minute-stamped
        // traffic rows. Whatever second of the minute the snapshot is taken, it now has them.
        Seed();
        using var publisher = Publisher();
        foreach (var offset in new[] { 0, 15, 31, 45, 59 })
        {
            var at = DateTimeOffset.FromUnixTimeSeconds(_demo.SeededAt.ToUnixTimeSeconds() / 60 * 60 + offset);
            var snapshot = publisher.BuildSnapshot(at);
            Assert.True(snapshot.Orgs.Count > 0, $"no companies at second {offset}");
            Assert.True(snapshot.Points.Count > 0, $"no map points at second {offset}");
            Assert.True(snapshot.Services.Count > 0, $"no services at second {offset}");
            Assert.True(snapshot.Remotes.Count > 0, $"no remote hosts at second {offset}");
        }
    }

    [Fact]
    public void A_rollup_carries_map_points_services_and_keyed_hosts_but_no_remote_address()
    {
        Seed();
        using var publisher = Publisher();

        var rollup = publisher.BuildRollup(_demo.SeededAt);

        Assert.NotEmpty(rollup.Points);
        Assert.NotEmpty(rollup.Services);
        Assert.Contains(rollup.Services, s => s.Service == "HTTPS" && s.Rport == 443);
        Assert.NotEmpty(rollup.Remotes);
        Assert.All(rollup.Remotes, r => Assert.Matches("^[0-9a-f]{16}$", r.RemoteKey));
        Assert.Equal(rollup.Remotes.Count, rollup.Remotes.Select(r => r.RemoteKey).Distinct().Count());
        Assert.Contains(rollup.Orgs, o => o.CountryName is not null);

        // No remote host's address crosses, in the rollup or the snapshot.
        var addresses = _store.Query("SELECT ip FROM remotes", r => { var l = new List<string>(); while (r.Read()) l.Add(r.GetString(0)); return l; });
        Assert.NotEmpty(addresses);
        foreach (var json in new[] { PushPayloadJson.Write(rollup), PushPayloadJson.Write(publisher.BuildSnapshot(_demo.SeededAt)) })
            foreach (var address in addresses)
                Assert.DoesNotContain($"\"{address}\"", json);
    }

    [Fact]
    public void A_remote_key_is_stable_and_differs_per_host()
    {
        var a1 = DeviceKeys.ForRemote(_store, "198.51.100.7");
        Assert.Equal(a1, DeviceKeys.ForRemote(_store, "198.51.100.7"));
        Assert.NotEqual(a1, DeviceKeys.ForRemote(_store, "198.51.100.8"));
        Assert.NotEqual(a1, DeviceKeys.For(_store, "02005E005307")); // a separate key space from devices
    }

    [Fact]
    public void A_snapshot_carries_the_picture_and_never_a_LAN_address()
    {
        Seed();
        using var publisher = Publisher();

        var snapshot = publisher.BuildSnapshot(DateTimeOffset.UtcNow);
        var json = PushPayloadJson.Write(snapshot);

        // The picture: totals, named devices, orgs, points, timeline, the WAN's public address.
        // The window is the last 30 seconds, and the demo's minute rows are bucketed at minute
        // boundaries - a row can land just outside. Widen the window to cover the whole minute
        // so the payload is not empty by luck of the clock. The seed's newest minute row is
        // bucketed at or before the seed's own now, and a slow machine can spend seconds between
        // the seed and the build, so the window starts from the seed's own timestamp - the one
        // DemoData.Seed recorded - not from a now captured after the seed: measured from the
        // build's now, a 120-second window can miss the newest row entirely.
        var seededAt = _demo.SeededAt;
        var wide = publisher.BuildSnapshot(seededAt, windowSeconds: 120);
        Assert.True(wide.Totals.UpBytes > 0);
        Assert.True(wide.Totals.DownBytes > 0);
        Assert.NotEmpty(wide.Devices);
        Assert.NotEmpty(wide.Orgs);
        Assert.NotEmpty(wide.Points);
        Assert.NotEmpty(wide.Timeline);
        Assert.Equal(DemoData.WanIp, wide.Router_.Wan[0].Ip);
        Assert.Contains(wide.Devices, d => d.Name == "Desk-Top"); // a named device crossed
        Assert.True(wide.Devices.All(d => d.Online is true));
        // Never shorter than asked, and always back to the start of the previous minute (traffic
        // rows are stamped with their minute's start).
        Assert.InRange(wide.WindowSeconds, 120, 180);
        Assert.InRange(snapshot.WindowSeconds, 60, 120);

        // The hard rule: no LAN IP, no MAC, anywhere in the bytes. The WAN's own public address
        // is the only address allowed to cross, and it is already on the page. The 12-hex pattern
        // is boundary-aware: a device_key is 16 hex digits, and a naive pattern would match
        // inside it - and a match inside a device_key is not a MAC.
        Assert.DoesNotContain("192.168.50.", json);
        Assert.DoesNotMatch(MacRegex, json);
        Assert.DoesNotMatch(new Regex(@"[0-9A-F]{2}:[0-9A-F]{2}:[0-9A-F]{2}:[0-9A-F]{2}:[0-9A-F]{2}:[0-9A-F]{2}",
            RegexOptions.IgnoreCase), json);
        // Every device row carries its key, and the key is 16 lowercase hex digits.
        Assert.NotEmpty(wide.Devices);
        Assert.All(wide.Devices, d =>
        {
            Assert.Matches($"^[0-9a-f]{{{DeviceKeys.KeyLength}}}$", d.DeviceKey);
        });
    }

    [Fact]
    public void An_unnamed_device_is_not_sent_at_all()
    {
        Seed();
        // The owner never named this device, and the router's name for it is shared with another
        // client, so the guard drops it: the row has no name and must not cross as an address by
        // omission.
        _inventory.ApplyClients(
        [
            new ClientInfo { Ip = "192.168.50.60", Mac = "AABBCC0000F0", Name = "Shared" },
            new ClientInfo { Ip = "192.168.50.61", Mac = "AABBCC0000F1", Name = "Shared" },
        ], DateTimeOffset.UtcNow);
        _store.Execute("INSERT INTO traffic (t, lan, remote, proto, rport, up, down, pkts, flows) " +
            "VALUES (@t, @lan, @remote, 6, 443, 1000, 2000, 3, 1)",
            ("@t", DateTimeOffset.UtcNow.ToUnixTimeSeconds()), ("@lan", "192.168.50.60"), ("@remote", "45.57.40.1"));

        using var publisher = Publisher();
        var snapshot = publisher.BuildSnapshot(DateTimeOffset.UtcNow);
        Assert.DoesNotContain(snapshot.Devices, d => d.Name is null);
        Assert.DoesNotContain("192.168.50.60", PushPayloadJson.Write(snapshot));
    }

    // ---------------------------------------------------------------- the rollup payload

    [Fact]
    public void A_rollup_covers_its_window_and_names_its_devices()
    {
        Seed();
        var now = DateTimeOffset.UtcNow;
        using var publisher = Publisher();

        var rollup = publisher.BuildRollup(now);
        var json = PushPayloadJson.Write(rollup);

        Assert.Equal(PushKinds.RollupWindowSeconds, rollup.WindowSeconds);
        Assert.Equal(now.AddSeconds(-PushKinds.RollupWindowSeconds).ToUnixTimeSeconds(),
            rollup.WindowStart.ToUnixTimeSeconds());
        Assert.Equal(PushKinds.Rollup, rollup.Source);
        // A window has no moment to be online at: rollup devices carry no online flag.
        Assert.All(rollup.Devices, d => Assert.Null(d.Online));
        Assert.NotEmpty(rollup.Devices);
        Assert.DoesNotContain("192.168.50.", json);
        Assert.DoesNotMatch(MacRegex, json);
    }

    [Fact]
    public void A_rollup_only_counts_what_happened_inside_its_window()
    {
        var store = FreshStore();
        using (store)
        {
            var inventory = new DeviceInventory(store);
            var geo = new GeoIp(Path.Combine(Path.GetTempPath(), $"hnm-geo-{Guid.NewGuid():N}"));
            using (geo)
            {
                var traffic = new TrafficAggregator(store, geo);
                var live = new LiveState();
                var poller = new FakeRouterPoller(store, inventory);
                using (poller)
                {
                    var now = DateTimeOffset.UtcNow;
                    var inside = now.ToUnixTimeSeconds() - 60;
                    var outside = inside - 3600; // an hour ago: outside the five-minute window
                    store.Execute("INSERT INTO traffic (t, lan, remote, proto, rport, up, down, pkts, flows) " +
                        "VALUES (@t, '192.168.50.10', '45.57.40.1', 6, 443, 500, 1000, 2, 1)", ("@t", inside));
                    store.Execute("INSERT INTO traffic (t, lan, remote, proto, rport, up, down, pkts, flows) " +
                        "VALUES (@t, '192.168.50.10', '45.57.40.1', 6, 443, 700, 900, 2, 1)", ("@t", outside));
                    store.Execute("INSERT INTO devices (mac, name, vendor, first_seen, last_seen, online) " +
                        "VALUES ('AABBCC00000A', 'Desk-Top', 'Demo Devices Inc.', @f, @f, 1)",
                        ("@f", now.ToString("O")));
                    store.Execute("INSERT INTO device_ips (mac, ip, first_seen, last_seen) " +
                        "VALUES ('AABBCC00000A', '192.168.50.10', @f, @f)", ("@f", now.ToString("O")));

                    using var publisher = new SitePublisher(store, new IngestHost(store, geo, live),
                        inventory, poller, new HttpClient(new FakeSite()));
                    var rollup = publisher.BuildRollup(now);

                    // Only the inside row counts: 500 up, 1000 down, one flow.
                    Assert.Equal(500, rollup.Totals.UpBytes);
                    Assert.Equal(1000, rollup.Totals.DownBytes);
                    Assert.Equal(1, rollup.Totals.Flows);
                    var device = Assert.Single(rollup.Devices);
                    Assert.Equal("Desk-Top", device.Name);
                    Assert.Equal(500, device.UpBytes);
                }
            }
        }
    }

    // ---------------------------------------------------------------- the addresses payload

    [Fact]
    public void The_addresses_payload_carries_the_inventory_and_only_the_inventory()
    {
        Seed();
        using var publisher = Publisher();

        var push = publisher.BuildAddresses();
        var json = PushPayloadJson.Write(push);

        // One row per device, keyed by the opaque device_key, with the IP the device holds now
        // and its MAC. The key is 16 lowercase hex digits; the MAC stays canonical.
        Assert.NotEmpty(push.Devices);
        Assert.Equal(push.Devices.Select(d => d.DeviceKey).Distinct().Count(), push.Devices.Count);
        Assert.All(push.Devices, d =>
        {
            Assert.Matches($"^[0-9a-f]{{{DeviceKeys.KeyLength}}}$", d.DeviceKey);
            Assert.Matches(@"^[0-9A-F]{12}$", d.Mac); // canonical: upper-case hex, no separators
            Assert.Matches(@"^\d{1,3}(\.\d{1,3}){3}$", d.Ip);
        });
        // A known device from the demo crossed, with its address and the key the site would
        // use to ask for it.
        var deskTop = push.Devices.First(d => d.Mac == DemoData.DemoMac(0));
        Assert.Equal(DemoData.DemoIp(0), deskTop.Ip);
        Assert.Equal(DeviceKeys.For(_store, DemoData.DemoMac(0)), deskTop.DeviceKey);
        // And the payload carries nothing the inventory does not: no totals, no orgs, no points.
        Assert.DoesNotContain("up_bytes", json);
        Assert.DoesNotContain("org", json);
        // The wire shape: device_key, ip, mac - and no device_id.
        Assert.DoesNotContain("device_id", json);
    }

    [Fact]
    public void A_device_key_is_stable_across_restarts()
    {
        // Same store, same MAC: the key is the same every time. A fresh publisher (a restart)
        // reads the same secret from the store, so it derives the same key - the site's address
        // rows keep matching the device rows after a restart.
        Seed();
        using var publisher = Publisher();
        var first = DeviceKeys.For(_store, DemoData.DemoMac(0));
        Assert.Equal(first, DeviceKeys.For(_store, DemoData.DemoMac(0)));
        Assert.Equal(first, publisher.BuildAddresses().Devices
            .Single(d => d.Mac == DemoData.DemoMac(0)).DeviceKey);
        // A MAC written differently is the same device: the key normalises first.
        Assert.Equal(first, DeviceKeys.For(_store, "aa:bb:cc:00:00:00"));
        Assert.Equal(first, DeviceKeys.For(_store, "AA-BB-CC-00-00-00"));
    }

    [Fact]
    public void A_device_key_differs_when_the_install_secret_differs()
    {
        // Two installs, two secrets, two keys for the same MAC. The key identifies a device
        // within one install and nothing outside it.
        Seed();
        var keyOne = DeviceKeys.For(_store, DemoData.DemoMac(0));
        var other = FreshStore();
        using (other)
        {
            var keyTwo = DeviceKeys.For(other, DemoData.DemoMac(0));
            Assert.NotEqual(keyOne, keyTwo);
            // Each key is stable inside its own install.
            Assert.Equal(keyTwo, DeviceKeys.For(other, DemoData.DemoMac(0)));
        }
        Assert.Equal(keyOne, DeviceKeys.For(_store, DemoData.DemoMac(0)));
    }

    [Fact]
    public void The_secret_is_generated_once_and_stored_as_a_secret()
    {
        var secret = DeviceKeys.EnsureSecret(_store);
        Assert.Equal(32, secret.Length);
        // Stored, hex, and marked secret: the settings view never carries its value.
        Assert.Equal(Convert.ToHexString(secret), _store.GetSetting(DeviceKeys.SecretKey));
        Assert.DoesNotContain(DeviceKeys.SecretKey, SettingsStore.View(_store).Select(v => v.Key));
        // Second call reads what is stored: no second secret.
        Assert.Equal(secret, DeviceKeys.EnsureSecret(_store));
        // A stored value that is not 32 bytes is a configuration error: refused, not rotated.
        _store.SetSetting(DeviceKeys.SecretKey, "deadbeef");
        Assert.Throws<InvalidOperationException>(() => DeviceKeys.EnsureSecret(_store));
    }

    [Fact]
    public void A_key_is_not_a_plain_hash_of_the_mac()
    {
        // A plain hash of a MAC is brute-forceable: a MAC is 48 bits of public structure, so
        // anybody could hash all of them and work backwards. The key is an HMAC keyed with the
        // per-install secret - the same MAC under a different secret gives a different key, which
        // is exactly what the test above shows, and the key is not the hash itself.
        Seed();
        var key = DeviceKeys.For(_store, DemoData.DemoMac(0));
        var plainHash = Convert.ToHexString(SHA256.HashData(
            Encoding.ASCII.GetBytes(DemoData.DemoMac(0))), 0, DeviceKeys.KeyLength / 2).ToLowerInvariant();
        Assert.NotEqual(plainHash, key);
    }

    [Fact]
    public void A_device_that_moved_address_sends_the_one_it_holds_now()
    {
        var store = FreshStore();
        using (store)
        {
            var now = DateTimeOffset.UtcNow;
            store.Execute("INSERT INTO devices (mac, name, vendor, first_seen, last_seen, online) " +
                "VALUES ('AABBCC00000A', 'Desk-Top', 'Demo Devices Inc.', @f, @f, 1)", ("@f", now.ToString("O")));
            store.Execute("INSERT INTO device_ips (mac, ip, first_seen, last_seen) " +
                "VALUES ('AABBCC00000A', '192.168.50.10', @f, @f)", ("@f", now.ToString("O")));
            store.Execute("INSERT INTO device_ips (mac, ip, first_seen, last_seen) " +
                "VALUES ('AABBCC00000A', '192.168.50.77', @f, @f)", ("@f", now.AddMinutes(1).ToString("O")));

            var inventory = new DeviceInventory(store);
            using var publisher = new SitePublisher(store, new IngestHost(store, new GeoIp(
                Path.Combine(Path.GetTempPath(), $"hnm-geo-{Guid.NewGuid():N}")), new LiveState()),
                inventory, new FakeRouterPoller(store, inventory), new HttpClient(new FakeSite()));

            var row = Assert.Single(publisher.BuildAddresses().Devices);
            Assert.Equal("192.168.50.77", row.Ip); // the most recent sighting, not the first
        }
    }

    [Fact]
    public async Task The_addresses_push_goes_when_the_inventory_changes_and_waits_otherwise()
    {
        Seed();
        _store.SetSetting(SettingsStore.SiteUrlKey, "https://example.com");
        using var publisher = SeededPublisher();
        publisher.ApplySettings();

        // First tick: the inventory has never been sent, so the addresses go with it.
        await publisher.TickForTestAsync(CancellationToken.None);
        Assert.Single(_site.Received, r => r.Kind == PushKinds.Addresses);

        // Second tick, nothing changed: the five-minute floor holds it back.
        await publisher.TickForTestAsync(CancellationToken.None);
        Assert.Single(_site.Received, r => r.Kind == PushKinds.Addresses);

        // Third tick, a device joined: the change pushes immediately, floor or no floor.
        _inventory.ApplyClients(
        [
            new ClientInfo { Ip = "192.168.50.60", Mac = "AABBCC0000F0", Name = "New-Phone" },
        ], DateTimeOffset.UtcNow);
        await publisher.TickForTestAsync(CancellationToken.None);
        Assert.Equal(2, _site.Received.Count(r => r.Kind == PushKinds.Addresses));
        var last = _site.Received.Last(r => r.Kind == PushKinds.Addresses);
        var payload = JsonNode.Parse(last.Body)!["payload"]!.GetValue<string>();
        var devices = JsonNode.Parse(payload)!["devices"]!.AsArray();
        Assert.Contains(devices!, d => d!["mac"]!.GetValue<string>() == "AABBCC0000F0");
        // The new row is keyed by the device_key, not the MAC: the MAC is in the row because the
        // site stores it for the reveal endpoint, but the key is what ties the rows together.
        var newRow = devices!.Single(d => d!["mac"]!.GetValue<string>() == "AABBCC0000F0");
        Assert.Equal(DeviceKeys.For(_store, "AABBCC0000F0"), newRow!["device_key"]!.GetValue<string>());
        Assert.Null(newRow!["device_id"]);
    }

    [Fact]
    public void The_addresses_push_carries_one_row_per_device_and_never_a_legacy_stand_in()
    {
        // The router can list one MAC with several IPs in the same poll: they share the newest
        // last_seen. Two rows for one device_key made the site refuse the whole push, every
        // time. One row per device, the tie broken by the IP so the pick is stable.
        using var publisher = Publisher();
        var at = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        _store.TouchDevice("02005E005301", "192.0.2.21", at);
        _store.TouchDevice("02005E005301", "192.0.2.20", at);
        _store.TouchDevice("02005E005301", "192.0.2.22", at);
        _store.TouchDevice("02005E005302", "192.0.2.30", at.AddMinutes(-5));
        _store.TouchDevice("02005E005302", "192.0.2.31", at);
        // A legacy stand-in, keyed by its IP: not a device the site can key on.
        _store.Execute("INSERT INTO devices (mac, first_seen, last_seen, online) VALUES ('198.51.100.7', @t, @t, 0)",
            ("@t", at.ToString("O")));
        _store.Execute("INSERT INTO device_ips (mac, ip, first_seen, last_seen) VALUES ('198.51.100.7', '198.51.100.7', @t, @t)",
            ("@t", at.ToString("O")));

        var devices = publisher.BuildAddresses().Devices;

        Assert.Equal(2, devices.Count);
        Assert.Equal(devices.Count, devices.Select(d => d.DeviceKey).Distinct().Count());
        Assert.Equal("192.0.2.20", devices.Single(d => d.Mac == "02005E005301").Ip);
        Assert.Equal("192.0.2.31", devices.Single(d => d.Mac == "02005E005302").Ip);
        Assert.DoesNotContain(devices, d => d.Ip == "198.51.100.7");
    }

    [Fact]
    public async Task A_failed_addresses_push_is_retried_on_the_next_tick()
    {
        Seed();
        _store.SetSetting(SettingsStore.SiteUrlKey, "https://example.com");
        // The site accepts the rollup and the snapshot, then refuses the addresses.
        _site.Answer = request =>
        {
            var body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            var kind = JsonNode.Parse(body)?["kind"]?.GetValue<string>() ?? "";
            return kind == PushKinds.Addresses
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("nope", Encoding.UTF8, "text/plain"),
                }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"accepted":true}""", Encoding.UTF8, "application/json"),
                };
        };
        using var publisher = SeededPublisher();
        var warnings = new List<string>();
        publisher.OnWarning = warnings.Add;
        publisher.ApplySettings();

        await publisher.TickForTestAsync(CancellationToken.None);
        // The addresses push was sent and refused: it is in the record, the push is counted as
        // failed, and the refusal is warned about - the event log is where it shows.
        Assert.Contains(_site.Received, r => r.Kind == PushKinds.Addresses);
        Assert.Equal(["Website push failed: addresses: the site answered 500."], warnings);
        Assert.True(publisher.Status.Failed > 0);
        // The list was never marked as sent, so the next tick tries again - even though the
        // five-minute floor has not passed and nothing in the inventory changed.
        await publisher.TickForTestAsync(CancellationToken.None);
        Assert.Equal(2, _site.Received.Count(r => r.Kind == PushKinds.Addresses));
        // The same failure again is not warned about again (a stuck site is not a flood).
        Assert.Single(warnings);
    }

    [Fact]
    public void Only_the_addresses_kind_carries_IPs_and_MACs()
    {
        Seed();
        using var publisher = Publisher();

        // The three kinds that must stay address-free. The snapshot and rollup are built over the
        // seeded demo; the events batch is mapped from a synthetic entry whose source and
        // destination are LAN and private addresses.
        // Both windows end at the seed's own clock, not the build's: on a slow runner the build's
        // now can drift far enough past the seed that the newest rows fall out of the window,
        // and an empty rollup would pass the address checks without testing anything.
        var seededAt = _demo.SeededAt;
        var snapshot = PushPayloadJson.Write(publisher.BuildSnapshot(seededAt, windowSeconds: 120));
        var rollup = PushPayloadJson.Write(publisher.BuildRollup(seededAt));
        // Entry's src is the LAN address 192.168.50.10 and its dst is public: the mapped event
        // must carry neither.
        var events = PushPayloadJson.Write(new EventsPush
        {
            Events = [publisher.ToSnapshotEvent(Entry(dst: "45.57.40.1"))],
        });

        // The addresses kind is the one that carries them, and it carries exactly what it should.
        var addresses = PushPayloadJson.Write(publisher.BuildAddresses());
        Assert.Contains("192.168.50.", addresses);
        Assert.Matches(MacRegex, addresses);

        var lanIp = new Regex(@"192\.168\.50\.\d+");
        var colonMac = new Regex(@"[0-9A-F]{2}:[0-9A-F]{2}:[0-9A-F]{2}:[0-9A-F]{2}:[0-9A-F]{2}:[0-9A-F]{2}",
            RegexOptions.IgnoreCase);
        foreach (var (kind, json) in new[] { (PushKinds.Snapshot, snapshot), (PushKinds.Rollup, rollup),
            (PushKinds.Events, events) })
        {
            Assert.False(lanIp.IsMatch(json), $"{kind} carried a LAN IP");
            // The boundary-aware pattern: a device_key is 16 hex digits, and a naive 12-hex
            // pattern would match inside it - and a match inside a device_key is not a MAC.
            Assert.False(MacRegex.IsMatch(json), $"{kind} carried a MAC");
            Assert.False(colonMac.IsMatch(json), $"{kind} carried a colon-separated MAC");
            // And no key-shaped hex run either: the snapshot and rollup carry keys, but the
            // events kind carries neither - check what each kind is allowed to carry.
            if (kind == PushKinds.Events)
                Assert.False(KeyRegex().IsMatch(json), $"{kind} carried a device_key");
        }

        // The snapshot and rollup carry the keys, and every key is the one the site would use to
        // ask for that device's address: the key ties the device rows to the address rows.
        foreach (var (kind, json) in new[] { (PushKinds.Snapshot, snapshot), (PushKinds.Rollup, rollup) })
        {
            // The device rows' keys (remote hosts carry their own opaque remote_key, a separate
            // key space, so the keys are read from the device rows, not from every hex run).
            var keys = JsonNode.Parse(json)!["devices"]!.AsArray()
                .Select(d => d!["device_key"]!.GetValue<string>()).Where(k => k.Length > 0).Distinct().ToList();
            Assert.NotEmpty(keys);
            // Every key in the payload is a key of this install: recompute it from the MAC the
            // site's own address rows carry, and it matches.
            var addressKeys = publisher.BuildAddresses().Devices.Select(d => d.DeviceKey).ToHashSet();
            foreach (var key in keys)
                Assert.Contains(key, addressKeys);
            // And every remote key is not a device key: the two never collide.
            foreach (var remote in JsonNode.Parse(json)!["remotes"]!.AsArray())
                Assert.DoesNotContain(remote!["remote_key"]!.GetValue<string>(), addressKeys);
        }
    }

    // ---------------------------------------------------------------- events

    [Fact]
    public void Take_events_drains_the_table_and_maps_without_addresses()
    {
        var store = FreshStore();
        using (store)
        {
            var now = DateTimeOffset.UtcNow;
            store.Execute("INSERT INTO events (t, kind, severity, action, direction, conn, src, dst, proto, spt, dpt, message) " +
                "VALUES (@t, 'fw', NULL, 'Denied', 'in', 'wan', '203.0.113.10', '8.8.8.8', 'TCP', 5555, 53, NULL)",
                ("@t", now.ToUnixTimeSeconds()));
            store.Execute("INSERT INTO events (t, kind, severity, message) VALUES (@t, 'event', 5, 'WAN 1 connected')",
                ("@t", now.ToUnixTimeSeconds()));

            var inventory = new DeviceInventory(store);
            var geo = new GeoIp(Path.Combine(Path.GetTempPath(), $"hnm-geo-{Guid.NewGuid():N}"));
            using (geo)
            {
                var poller = new FakeRouterPoller(store, inventory);
                using (poller)
                {
                    using var publisher = new SitePublisher(store, new IngestHost(store, geo, new LiveState()),
                        inventory, poller, new HttpClient(new FakeSite()));
                    var events = publisher.TakeEvents(out var dropped);

                    Assert.Equal(2, events.Count);
                    Assert.Equal(0, dropped);
                    var fw = events[0];
                    Assert.Equal("fw", fw.Kind);
                    Assert.Equal("Denied", fw.Action);
                    Assert.Equal(6, fw.Proto);   // TCP
                    Assert.Equal(5555, fw.Spt);
                    Assert.Equal(53, fw.Dpt);
                    // The message is rebuilt from the safe fields: what was denied and where, not who.
                    Assert.Equal("Denied CONN=wan DIR=in PROTO=TCP DPT=53 SPT=5555", fw.Message);
                    // The destination is public but unknown to the remotes cache: no country, no org,
                    // and the address itself is nowhere.
                    Assert.Null(fw.Country);
                    Assert.Null(fw.Org);
                    var json = PushPayloadJson.Write(new EventsPush { Events = events });
                    Assert.DoesNotContain("203.0.113.10", json);
                    Assert.DoesNotContain("8.8.8.8", json);
                    // Drained: the table is empty.
                    var remaining = store.Query("SELECT COUNT(*) FROM events;", r => { r.Read(); return r.GetInt64(0); });
                    Assert.Equal(0, remaining);
                }
            }
        }
    }

    [Fact]
    public void A_burst_over_the_cap_is_truncated_and_the_rest_stays_for_the_next_batch()
    {
        var store = FreshStore();
        using (store)
        {
            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < 250; i++)
                store.Execute("INSERT INTO events (t, kind, message) VALUES (@t, 'event', @m)",
                    ("@t", now.ToUnixTimeSeconds()), ("@m", $"line {i}"));

            var inventory = new DeviceInventory(store);
            var geo = new GeoIp(Path.Combine(Path.GetTempPath(), $"hnm-geo-{Guid.NewGuid():N}"));
            using (geo)
            {
                var poller = new FakeRouterPoller(store, inventory);
                using (poller)
                {
                    using var publisher = new SitePublisher(store, new IngestHost(store, geo, new LiveState()),
                        inventory, poller, new HttpClient(new FakeSite()));
                    var events = publisher.TakeEvents(out var dropped);

                    Assert.Equal(SitePublisher.MaxEventsPerPush, events.Count);
                    Assert.Equal(50, dropped); // 250 seeded, 200 sent: the rest stay
                    var remaining = store.Query("SELECT COUNT(*) FROM events;", r => { r.Read(); return r.GetInt64(0); });
                    Assert.Equal(50, remaining);

                    // The next batch picks up where the last one stopped.
                    var second = publisher.TakeEvents(out dropped);
                    Assert.Equal(50, second.Count);
                    Assert.Equal(0, dropped);
                    Assert.Equal(0, store.Query("SELECT COUNT(*) FROM events;", r => { r.Read(); return r.GetInt64(0); }));
                }
            }
        }
    }

    [Fact]
    public void An_event_to_a_public_host_carries_the_country_and_company_and_never_the_address()
    {
        var store = FreshStore();
        using (store)
        {
            store.Execute("INSERT OR REPLACE INTO remotes (ip, cc, country, city, lat, lon, asn, org) " +
                "VALUES ('45.57.40.1', 'US', 'United States', 'Ashburn', 39.0, -77.5, 1234, 'Demo Cloud')");

            var inventory = new DeviceInventory(store);
            var geo = new GeoIp(Path.Combine(Path.GetTempPath(), $"hnm-geo-{Guid.NewGuid():N}"));
            using (geo)
            {
                var poller = new FakeRouterPoller(store, inventory);
                using (poller)
                {
                    using var publisher = new SitePublisher(store, new IngestHost(store, geo, new LiveState()),
                        inventory, poller, new HttpClient(new FakeSite()));
                    var mapped = publisher.ToSnapshotEvent(Entry(dst: "45.57.40.1"));
                    Assert.Equal("US", mapped.Country);
                    Assert.Equal("Demo Cloud", mapped.Org);
                    // The address was used to look this up and then dropped.
                    var json = PushPayloadJson.Write(mapped);
                    Assert.DoesNotContain("45.57.40.1", json);
                }
            }
        }
    }

    [Fact]
    public void An_event_to_a_private_host_has_no_country_and_no_company()
    {
        var store = FreshStore();
        using (store)
        {
            var inventory = new DeviceInventory(store);
            var geo = new GeoIp(Path.Combine(Path.GetTempPath(), $"hnm-geo-{Guid.NewGuid():N}"));
            using (geo)
            {
                var poller = new FakeRouterPoller(store, inventory);
                using (poller)
                {
                    using var publisher = new SitePublisher(store, new IngestHost(store, geo, new LiveState()),
                        inventory, poller, new HttpClient(new FakeSite()));
                    var mapped = publisher.ToSnapshotEvent(Entry(dst: "192.168.50.99"));
                    Assert.Null(mapped.Country);
                    Assert.Null(mapped.Org);
                }
            }
        }
    }

    // ---------------------------------------------------------------- the site's answers

    [Fact]
    public async Task A_history_request_is_answered_once_and_marked_in_the_store()
    {
        Seed();
        var from = DateTimeOffset.UtcNow.AddMinutes(-10);
        var to = DateTimeOffset.UtcNow.AddMinutes(-5);
        // The fake site answers every push with the same history request, so the first answer
        // uploads the range and the second tick's answer is a no-op: the store already says so.
        var request = new HistoryRequest { Id = "req-1", From = from, To = to };
        _site.Answer = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new PushResponse { HistoryRequests = [request] }),
                Encoding.UTF8, "application/json"),
        };
        _store.SetSetting(SettingsStore.SiteUrlKey, "https://example.com");

        using var publisher = SeededPublisher();
        publisher.ApplySettings();
        await publisher.TickForTestAsync(CancellationToken.None);
        await publisher.TickForTestAsync(CancellationToken.None);

        // The rollup and the snapshot went out, then the history answer: one window per five
        // minutes in the requested range, tagged as history.
        Assert.Contains(_site.Received, r => r.Kind == PushKinds.Rollup);
        Assert.Contains(_site.Received, r => r.Kind == PushKinds.Snapshot);
        var history = _site.Received.Where(r => r.Kind == PushKinds.History).ToList();
        Assert.NotEmpty(history);
        Assert.All(history, r =>
        {
            var payload = JsonNode.Parse(r.Body)!["payload"]!.GetValue<string>();
            Assert.Equal(PushKinds.History, JsonNode.Parse(payload)!["source"]!.GetValue<string>());
        });
        // Answered once, not twice: the second tick's answer was a no-op, so the upload happened
        // exactly one window per five minutes in the range - not doubled.
        var windows = SitePublisher.RollupWindowsFor(from, to);
        Assert.Equal(windows.Count, history.Count);
        Assert.True(_store.HistoryAnswered("req-1"));
        Assert.False(_store.HistoryAnswered("req-2"));
    }

    [Fact]
    public async Task A_site_that_takes_backfill_gets_thirty_days_in_hourly_chunks_once()
    {
        // Thirty days of history before the site's first rollup: hourly windows, 48 to a signed
        // push, the last chunk marked final. Every answer - the backfill pushes' own included -
        // lists the request again, as the real site does until it is filled; the publisher must
        // neither answer inside its answer (that hung) nor upload the range twice.
        Seed();
        var to = DateTimeOffset.FromUnixTimeSeconds(_demo.SeededAt.ToUnixTimeSeconds() / 3600 * 3600);
        var from = to.AddDays(-30);
        var request = new HistoryRequest { Id = "gap-1", From = from, To = to };
        _site.Answer = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new PushResponse { HistoryRequests = [request], AcceptsBackfill = true }),
                Encoding.UTF8, "application/json"),
        };
        _store.SetSetting(SettingsStore.SiteUrlKey, "https://example.com");
        using var publisher = SeededPublisher();
        publisher.ApplySettings();

        var tick = publisher.TickForTestAsync(CancellationToken.None);
        Assert.Same(tick, await Task.WhenAny(tick, Task.Delay(TimeSpan.FromSeconds(60)))); // no hang
        await tick;
        await publisher.TickForTestAsync(CancellationToken.None);

        var backfill = _site.Received.Where(r => r.Kind == PushKinds.Backfill)
            .Select(r => PushPayloadJson.Read<BackfillPush>(JsonNode.Parse(r.Body)!["payload"]!.GetValue<string>())!)
            .ToList();
        Assert.DoesNotContain(_site.Received, r => r.Kind == PushKinds.History); // batches, not one push per window
        Assert.Equal(15, backfill.Count);                                          // 720 hours / 48
        Assert.All(backfill, b => Assert.Equal("gap-1", b.RequestId));
        Assert.Equal([.. Enumerable.Repeat(false, 14), true], backfill.Select(b => b.Final));
        var windows = backfill.SelectMany(b => b.Rollups).ToList();
        Assert.Equal(720, windows.Count);
        Assert.All(windows, w =>
        {
            Assert.Equal(PushKinds.BackfillWindowSeconds, w.WindowSeconds);
            Assert.Equal(PushKinds.History, w.Source);
        });
        Assert.Equal(from, windows[0].WindowStart);
        Assert.Equal(to.AddHours(-1), windows[^1].WindowStart);
        // The history is real: the seeded thirty days carry traffic in the old windows too.
        Assert.True(windows.Where(w => w.WindowStart < to.AddDays(-14)).Sum(w => w.Totals.DownBytes) > 0);
        Assert.True(_store.HistoryAnswered("gap-1"));
        Assert.All(_site.Received, r => Assert.True(Encoding.UTF8.GetByteCount(r.Body) <= PushKinds.MaxPushBytes));
    }

    [Fact]
    public void A_chunk_too_big_for_one_push_is_split_in_halves_in_order()
    {
        var items = Enumerable.Range(0, 48).ToList();
        var parts = SitePublisher.FitBySize(items, p => p.Count * 100, 1000); // 10 items fit
        Assert.All(parts, p => Assert.True(p.Count * 100 <= 1000));
        Assert.Equal(items, parts.SelectMany(p => p));
        Assert.Equal(8, parts.Count); // 48 -> 24 -> 12 (1200, too big) -> eight parts of 6
        // One item too big on its own still goes, alone: the site says no, and the pause takes over.
        Assert.Single(SitePublisher.FitBySize([1], _ => 5000, 1000));
        Assert.Empty(SitePublisher.FitBySize(Array.Empty<int>(), _ => 0, 1000));
        // The wire size counts the escaping: a payload of quotes is about twice its length.
        Assert.True(SitePublisher.EnvelopeBytes(new string('"', 10_000)) >= 20_000);
    }

    [Fact]
    public async Task A_backfill_the_site_refuses_with_a_4xx_waits_instead_of_retrying_every_push()
    {
        // What the live site did: every backfill push answered 400 (it was over the size limit),
        // and home tried again with every push answer - a warning every 20 seconds.
        Seed();
        var to = DateTimeOffset.FromUnixTimeSeconds(_demo.SeededAt.ToUnixTimeSeconds() / 3600 * 3600);
        var request = new HistoryRequest { Id = "gap-9", From = to.AddDays(-3), To = to };
        _site.Answer = r =>
        {
            var kind = JsonNode.Parse(r.Content!.ReadAsStringAsync().GetAwaiter().GetResult())?["kind"]?.GetValue<string>();
            return kind == PushKinds.Backfill
                ? new HttpResponseMessage(HttpStatusCode.BadRequest)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new PushResponse { HistoryRequests = [request], AcceptsBackfill = true }),
                        Encoding.UTF8, "application/json"),
                };
        };
        _store.SetSetting(SettingsStore.SiteUrlKey, "https://example.com");
        using var publisher = SeededPublisher();
        var warnings = new List<string>();
        publisher.OnWarning = w => { lock (warnings) warnings.Add(w); };
        publisher.ApplySettings();

        await publisher.TickForTestAsync(CancellationToken.None);
        var tried = _site.Received.Count(r => r.Kind == PushKinds.Backfill);
        Assert.Equal(1, tried); // the first refusal stops the answer
        Assert.NotNull(publisher.PausedUntil(PushKinds.Backfill));
        Assert.True(publisher.PausedUntil(PushKinds.Backfill) >= DateTimeOffset.UtcNow.Add(SitePublisher.RefusedPauseFloor).AddSeconds(-5));

        await publisher.TickForTestAsync(CancellationToken.None);
        await publisher.TickForTestAsync(CancellationToken.None);
        Assert.Equal(tried, _site.Received.Count(r => r.Kind == PushKinds.Backfill)); // paused: not sent again
        Assert.Single(warnings, w => w.Contains("backfill"));
        Assert.Contains("not sending backfill again for 5 min", warnings.Single(w => w.Contains("backfill")));
        Assert.False(_store.HistoryAnswered("gap-9"));
        // The snapshot is the heartbeat: never paused by a refused backfill.
        Assert.Null(publisher.PausedUntil(PushKinds.Snapshot));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_radio_link_is_pushed_only_to_a_site_that_takes_it_and_never_with_an_address(bool siteTakesLink)
    {
        Seed();
        var (local, remote) = DemoData.LinkReading("a", _demo.SeededAt.ToUnixTimeSeconds());
        _store.AddRadioSample(local);
        _store.AddRadioSample(remote!);
        _site.Answer = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new PushResponse { AcceptsLink = siteTakesLink }),
                Encoding.UTF8, "application/json"),
        };
        _store.SetSetting(SettingsStore.SiteUrlKey, "https://example.com");
        using var publisher = SeededPublisher();
        publisher.ApplySettings();

        // The rollup's own answer tells the publisher what the site takes; the link rides right
        // behind the rollup in the same tick.
        await publisher.TickForTestAsync(CancellationToken.None);

        var link = _site.Received.Where(r => r.Kind == PushKinds.Link).ToList();
        if (!siteTakesLink) { Assert.Empty(link); return; }
        var sent = PushPayloadJson.Read<LinkPush>(JsonNode.Parse(Assert.Single(link).Body)!["payload"]!.GetValue<string>())!;
        Assert.Equal(["a/local", "a/remote"], sent.Ends.Select(e => $"{e.Radio}/{e.End}").Order());
        Assert.Equal(local.SignalDbm, sent.Ends.Single(e => e.End == "local").SignalDbm);
        var json = Assert.Single(link).Body;
        Assert.DoesNotMatch(@"(?i)([0-9a-f]{2}:){5}[0-9a-f]{2}", json);
        Assert.DoesNotMatch(@"192\.0\.2\.\d+", json);
    }

    [Fact]
    public async Task While_the_site_has_a_link_viewer_the_link_goes_up_live_and_stops_when_they_leave()
    {
        Seed();
        var viewer = true;
        _site.Answer = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new PushResponse { AcceptsLink = true, LinkViewerActive = viewer }),
                Encoding.UTF8, "application/json"),
        };
        _store.SetSetting(SettingsStore.SiteUrlKey, "https://example.com");
        using var radios = new RadioPoller(_store);
        radios.UseFake(DemoData.LinkReading);
        radios.UseFakeInfo(DemoData.LinkInfo); // the details carry MACs at home
        await radios.PollOnceAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        using var publisher = SeededPublisher();
        publisher.UseRadios(radios);
        publisher.ApplySettings();

        // Nothing goes up live until the site has said a viewer is there.
        Assert.False(await publisher.LinkLiveTickAsync(CancellationToken.None));
        await publisher.TickForTestAsync(CancellationToken.None);
        Assert.True(publisher.SiteLinkViewer);

        Assert.True(await publisher.LinkLiveTickAsync(CancellationToken.None));
        var live = _site.Received.Last(r => r.Kind == PushKinds.Link);
        var sent = PushPayloadJson.Read<LinkPush>(JsonNode.Parse(live.Body)!["payload"]!.GetValue<string>())!;
        Assert.True(sent.Live);
        Assert.Equal(4, sent.Ends.Count); // both radios, both ends
        Assert.True(radios.Viewed);       // the poller is kept at its fast rate meanwhile
        Assert.DoesNotMatch(@"(?i)([0-9a-f]{2}:){5}[0-9a-f]{2}", live.Body);
        // The radios' details ride along for the PTP Link cards - without the MACs home holds.
        Assert.Equal(["a", "b"], sent.Info.Select(i => i.Radio));
        Assert.All(sent.Info, i => { Assert.NotNull(i.Local!.Model); Assert.Null(i.Local.Mac); Assert.Null(i.Remote!.Mac); });
        Assert.NotNull(radios.InfoOf("a")!.Local!.Mac);

        // The viewer leaves: the next answer says so, and the live pushes stop.
        viewer = false;
        Assert.True(await publisher.LinkLiveTickAsync(CancellationToken.None));
        Assert.False(publisher.SiteLinkViewer);
        var before = _site.Received.Count;
        Assert.False(await publisher.LinkLiveTickAsync(CancellationToken.None));
        Assert.Equal(before, _site.Received.Count);
    }

    [Fact]
    public async Task A_watched_device_goes_up_every_few_seconds_by_key_and_never_with_an_address()
    {
        Seed();
        var key = DeviceKeys.For(_store, DemoData.DemoMac(0));
        string[] viewers = [key, "0123456789abcdef"]; // the second is a key home does not know
        _site.Answer = _ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new PushResponse { AcceptsDevice = true, DeviceViewers = viewers }),
                Encoding.UTF8, "application/json"),
        };
        _store.SetSetting(SettingsStore.SiteUrlKey, "https://example.com");
        using var publisher = SeededPublisher();
        publisher.ApplySettings();

        // Nothing goes up until the site has named a device.
        Assert.False(await publisher.DeviceTickAsync(CancellationToken.None));
        await publisher.TickForTestAsync(CancellationToken.None);
        Assert.Equal(viewers, publisher.SiteDeviceViewers);

        Assert.True(await publisher.DeviceTickAsync(CancellationToken.None));
        var push = _site.Received.Last(r => r.Kind == PushKinds.Device);
        var sent = PushPayloadJson.Read<DevicePush>(JsonNode.Parse(push.Body)!["payload"]!.GetValue<string>())!;
        var detail = Assert.Single(sent.Devices); // the unknown key is skipped
        Assert.Equal(key, detail.DeviceKey);
        Assert.NotEmpty(detail.Connections);
        Assert.All(detail.Connections, c => Assert.Matches("^[0-9a-f]{16}$", c.RemoteKey));
        Assert.DoesNotMatch(@"\b192\.168\.50\.\d+\b", push.Body);
        Assert.DoesNotMatch(@"(?i)\baabbcc0000[0-9a-f]{2}\b", push.Body);

        // The viewer closes the panel: the next answer names nobody, and the pushes stop.
        viewers = [];
        Assert.True(await publisher.DeviceTickAsync(CancellationToken.None));
        var before = _site.Received.Count;
        Assert.False(await publisher.DeviceTickAsync(CancellationToken.None));
        Assert.Equal(before, _site.Received.Count);
    }

    [Fact]
    public async Task A_push_that_fails_is_counted_and_the_last_error_shown()
    {
        _site.Answer = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("nope", Encoding.UTF8, "text/plain"),
        };
        _store.SetSetting(SettingsStore.SiteUrlKey, "https://example.com");
        using var publisher = Publisher();
        // ApplySettings turns pushing on; without it the tick has no URL and does nothing.
        publisher.ApplySettings();
        Assert.Equal((0L, 0L, null, DateTimeOffset.MinValue, DateTimeOffset.MinValue), publisher.Status);

        // One tick against a site that answers 500: the rollup push fails first and the tick
        // stops there, so the push is counted as failed and the health line says what happened.
        // The rollup window stays where it was, so the next success fills the gap rather than
        // skipping it.
        await publisher.TickForTestAsync(CancellationToken.None);
        var (pushed, failed, lastError, _, _) = publisher.Status;
        Assert.Equal(0, pushed);
        Assert.Equal(1, failed);
        Assert.Contains("rollup", lastError);
        Assert.Contains("500", lastError);
    }

    [Fact]
    public async Task A_successful_tick_counts_the_push_and_records_the_cadence()
    {
        Seed();
        _store.SetSetting(SettingsStore.SiteUrlKey, "https://example.com");
        using var publisher = SeededPublisher();
        publisher.ApplySettings();

        await publisher.TickForTestAsync(CancellationToken.None);
        var (pushed, failed, lastError, lastSnapshot, lastRollup) = publisher.Status;
        // The rollup, the snapshot, the addresses (the inventory changed since the last send),
        // and the demo's seeded events - the backlog rides the first tick instead of waiting out
        // the batch interval.
        Assert.Equal(4, pushed);
        Assert.Equal(0, failed);
        Assert.Null(lastError);
        Assert.True(lastSnapshot > DateTimeOffset.MinValue);
        Assert.True(lastRollup > DateTimeOffset.MinValue);
        // The signature is over the exact bytes: every push the site received verifies.
        var publicKey = PushKeys.PublicKeyPem(_store)!;
        foreach (var (kind, body) in _site.Received)
        {
            var envelope = JsonNode.Parse(body)!;
            Assert.True(PushVerifier.VerifySignature(publicKey, Encoding.UTF8.GetBytes(body),
                envelope["signature"]!.GetValue<string>()), $"{kind} did not verify");
        }
    }

    // ---------------------------------------------------------------- the fake site

    /// <summary>A fake website: every push is accepted, recorded, and answered with whatever the
    /// test set. Records the raw body so a test can verify the signature over the exact bytes.
    /// The answer is built fresh per call: an HttpResponseMessage's content is a one-shot stream,
    /// and a test that ticks twice must not hand the same stream to the second push.</summary>
    private sealed class FakeSite : HttpMessageHandler
    {
        public List<(string Kind, string Body)> Received { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage>? Answer { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content!.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult();
            var kind = JsonNode.Parse(body)?["kind"]?.GetValue<string>() ?? "";
            lock (Received) Received.Add((kind, body));

            // A history push is answered plainly, whatever the test set: a real site does not file
            // a new request inside the answer to its own answer, and answering one with another
            // would send the publisher around a loop it cannot escape.
            if (kind == PushKinds.History) return Task.FromResult(Accepted());
            return Task.FromResult(Answer?.Invoke(request) ?? Accepted());
        }

        private static HttpResponseMessage Accepted() => new(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"accepted":true}""", Encoding.UTF8, "application/json"),
        };
    }

    [Fact]
    public void A_snapshot_carries_the_home_location_when_set_and_none_when_not()
    {
        Seed();
        var publisher = Publisher();
        Assert.Null(publisher.BuildSnapshot(_demo.SeededAt).Home);
        Assert.DoesNotContain("\"home\"", PushPayloadJson.Write(publisher.BuildSnapshot(_demo.SeededAt))); // an older site never sees the field

        _store.SetSetting(SettingsStore.HomeLocationKey, "39.1, -94.58");
        var snapshot = publisher.BuildSnapshot(_demo.SeededAt);
        Assert.Equal(new HomeLocation(39.1, -94.58), snapshot.Home);
        var json = PushPayloadJson.Write(snapshot);
        Assert.Contains("\"home\":{\"lat\":39.1,\"lon\":-94.58}", json);
        Assert.Equal(snapshot.Home, PushPayloadJson.Read<SnapshotPush>(json)!.Home);
    }
}
