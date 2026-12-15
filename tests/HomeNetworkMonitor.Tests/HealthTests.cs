using System.Text.Json;
using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;
using HomeNetworkMonitor.Service;

namespace HomeNetworkMonitor.Tests;

/// <summary>The Health tab: key machines from Settings, their checks and uptime; the tailnet from
/// `tailscale status --json`; each WAN's data use and failover timeline; the issues they raise. And
/// the rule that holds throughout: names only - no host, no address leaves in the view.</summary>
public class HealthTests : IDisposable
{
    private readonly Store _store = Store.InMemory();
    private readonly DeviceInventory _inventory;
    private readonly FakeRouterPoller _router;
    private readonly TailscaleReader _tailscale = new();
    private RouterState _state = Ok(new WanStatus { Id = 1, Name = "Starlink", Status = "Connected", Led = "green", Enable = true });

    public HealthTests()
    {
        _inventory = new DeviceInventory(_store);
        _router = new FakeRouterPoller(_store, _inventory);
        _router.UseFake(() => _state);
    }

    public void Dispose()
    {
        _tailscale.Dispose();
        _router.Dispose();
        _store.Dispose();
        GC.SuppressFinalize(this);
    }

    private static RouterState Ok(params WanStatus[] wans) => new() { Ok = true, Updated = DateTimeOffset.UtcNow, Wan = wans };

    private void FirstPoll()
    {
        _router.FreezeAfterFirstPoll();
        _router.WaitForFirstPoll();
    }

    // ------------------------------------------------------------------ settings

    [Fact]
    public void Key_machines_read_ping_tcp_and_bracketed_v6_and_refuse_a_bad_line_by_number()
    {
        var list = HealthSettings.ParseMachines("NAS = 10.0.0.5\n\n# a comment\nOffice = office:3389\nV6 = [fd00::5]:22\nnas = 10.0.0.6");
        Assert.Equal(["NAS", "Office", "V6"], list.Select(m => m.Name)); // a name twice keeps the first
        Assert.Equal(("10.0.0.5", (int?)null, "ping"), (list[0].Host, list[0].Port, list[0].Method));
        Assert.Equal(("office", (int?)3389, "tcp"), (list[1].Host, list[1].Port, list[1].Method));
        Assert.Equal(("fd00::5", (int?)22), (list[2].Host, list[2].Port));

        Assert.Contains("line 2", Assert.Throws<SettingException>(() => HealthSettings.ParseMachines("A = a\nno equals sign")).Message);
        Assert.Contains("port", Assert.Throws<SettingException>(() => HealthSettings.ParseMachines("A = a:99999")).Message);
        Assert.Throws<SettingException>(() => HealthSettings.ParseMachines("A = http://a/"));
    }

    [Fact]
    public void The_settings_page_stores_lines_with_unix_endings_and_refuses_a_bad_one()
    {
        var def = SettingsStore.Find(HealthSettings.MachinesKey)!;
        Assert.Equal(SettingKind.Lines, def.Kind);
        Assert.Equal("NAS = nas\nPC = pc:22", SettingsStore.Clean(def, "  NAS = nas  \r\nPC = pc:22\r\n"));
        Assert.Throws<SettingException>(() => SettingsStore.Clean(def, "just a host"));
        Assert.Throws<SettingException>(() => SettingsStore.Clean(SettingsStore.Find(HealthSettings.CapWarnKey)!, "150"));
        Assert.Throws<SettingException>(() => SettingsStore.Clean(SettingsStore.Find(HealthSettings.CapResetDayKey)!, "31"));
    }

    [Fact]
    public void Caps_match_a_wan_by_number_or_name_and_the_period_starts_on_the_reset_day()
    {
        var caps = HealthSettings.ParseCaps("2 = 50\nStarlink = 1000 GB");
        Assert.Equal(50, HealthSettings.CapFor(caps, 2, "LTE"));
        Assert.Equal(1000, HealthSettings.CapFor(caps, 1, "starlink"));
        Assert.Null(HealthSettings.CapFor(caps, 3, "Cable"));
        Assert.Throws<SettingException>(() => HealthSettings.ParseCaps("Starlink = lots"));

        Assert.Equal(new DateOnly(2026, 12, 15), HealthSettings.PeriodStart(new DateOnly(2027, 1, 10), 15));
        Assert.Equal(new DateOnly(2027, 1, 15), HealthSettings.PeriodStart(new DateOnly(2027, 1, 20), 15));
        Assert.Equal(new DateOnly(2027, 1, 1), HealthSettings.PeriodStart(new DateOnly(2027, 1, 1), 1));
    }

    // ------------------------------------------------------------------ tailscale

    private const string TailscaleJson = """
        {"BackendState":"Running","TailscaleIPs":["100.101.102.103"],
         "Self":{"HostName":"Home-PC","DNSName":"home-pc.tail1234.ts.net.","Online":true,"TailscaleIPs":["100.101.102.103"],"LastSeen":"0001-01-01T00:00:00Z"},
         "Peer":{
           "nodekey:a":{"HostName":"localhost","DNSName":"pixel.tail1234.ts.net.","Online":true,"TailscaleIPs":["100.64.0.7","fd7a:115c:a1e0::7"],"LastSeen":"0001-01-01T00:00:00Z"},
           "nodekey:b":{"HostName":"shop-pi","DNSName":"","Online":false,"TailscaleIPs":["100.64.0.9"],"LastSeen":"2026-12-14T20:00:00Z"},
           "nodekey:c":{"HostName":"","DNSName":"","Online":false}}}
        """;

    [Fact]
    public void Tailscale_gives_machine_names_online_first_and_never_an_address()
    {
        var t = TailscaleReader.Parse(TailscaleJson);
        Assert.True(t.Ok);
        Assert.Equal((2, 3), (t.Online, t.Total)); // the nameless one is dropped
        Assert.Equal(["home-pc", "pixel", "shop-pi"], t.Peers.Select(p => p.Name)); // MagicDNS label, else host name
        Assert.True(t.Peers.Single(p => p.Name == "home-pc").Self);
        Assert.Equal(DateTimeOffset.Parse("2026-12-14T20:00:00Z").ToUnixTimeSeconds(), t.Peers.Single(p => p.Name == "shop-pi").LastSeen);
        Assert.Null(t.Peers.Single(p => p.Name == "pixel").LastSeen); // the zero time is "now", not 0001

        var json = PushPayloadJson.Write(t);
        Assert.DoesNotContain("100.", json);
        Assert.DoesNotContain("fd7a", json);
        Assert.DoesNotContain("tail1234", json);
    }

    [Fact]
    public void Tailscale_stopped_or_unreadable_says_so()
    {
        var stopped = TailscaleReader.Parse("""{"BackendState":"Stopped","Peer":{}}""");
        Assert.False(stopped.Ok);
        Assert.Contains("Stopped", stopped.Error);
    }

    [Fact]
    public async Task The_reader_reports_a_failure_instead_of_throwing()
    {
        _tailscale.UseFake(() => "not json");
        await _tailscale.ReadOnceAsync();
        Assert.False(_tailscale.Last!.Ok);
        Assert.NotNull(_tailscale.Last.Checked);
    }

    [Fact]
    public async Task A_cli_that_does_not_answer_json_says_what_it_said_and_is_warned_once_per_reason()
    {
        var warnings = new List<string>();
        _tailscale.OnWarning = warnings.Add;
        var answer = "Logged out.\nLog in at: https://login.tailscale.com/a/xyz";
        _tailscale.UseFake(() => answer);
        await _tailscale.ReadOnceAsync();
        await _tailscale.ReadOnceAsync();
        Assert.False(_tailscale.Last!.Ok);
        Assert.StartsWith("tailscale status did not answer with JSON: Logged out.", _tailscale.Last.Error);
        var warned = Assert.Single(warnings); // the same reason twice: once
        Assert.Contains("status --json", warned);

        answer = TailscaleJson;               // fixed: no warning, and the next failure is news again
        await _tailscale.ReadOnceAsync();
        Assert.True(_tailscale.Last!.Ok);
        answer = "Logged out.";
        await _tailscale.ReadOnceAsync();
        Assert.Equal(2, warnings.Count);
    }

    // ------------------------------------------------------------------ WAN use and timeline

    [Fact]
    public void Byte_deltas_count_across_a_gap_too_long_for_a_rate_but_not_across_a_reset()
    {
        var tracker = new WanRateTracker();
        var t0 = DateTimeOffset.UtcNow;
        tracker.Update(new Dictionary<int, WanCounters> { [1] = new(1000, 500) }, t0);
        Assert.Empty(tracker.LastDeltas);
        var rates = tracker.Update(new Dictionary<int, WanCounters> { [1] = new(6000, 700) }, t0.AddMinutes(10));
        Assert.Empty(rates); // ten minutes is too coarse to call a rate
        Assert.Equal((5000L, 200L), tracker.LastDeltas[1]); // but the bytes are real
        tracker.Update(new Dictionary<int, WanCounters> { [1] = new(10, 10) }, t0.AddMinutes(11));
        Assert.Empty(tracker.LastDeltas); // went backwards: a reset, nothing counted
    }

    [Fact]
    public void Wan_use_adds_the_deltas_to_today_and_the_timeline_records_changes_only()
    {
        var wans = new WanHealth(_store);
        var now = DateTimeOffset.UtcNow;
        WanStatus Wan(string led, long? down) => new() { Id = 1, Name = "Starlink", Led = led, Enable = true, Status = led == "red" ? "No Cable Detected" : "Connected", DeltaDownBytes = down, DeltaUpBytes = down / 10 };

        wans.Record([Wan("green", 1_000_000)], now);
        wans.Record([Wan("green", 2_000_000)], now.AddSeconds(5));
        wans.Record([Wan("red", null)], now.AddSeconds(10));
        wans.Record([Wan("red", null)], now.AddSeconds(15));
        wans.Record([Wan("green", 500)], now.AddSeconds(20));

        var day = wans.LocalDay(now.AddSeconds(20));
        Assert.Equal((3_000_500L, 300_050L), _store.WanUsage(day, day)[1]);
        Assert.Equal("snmp", wans.Source);
        var events = _store.WanEvents(0, 10);
        Assert.Equal(["up", "down", "up"], events.Select(e => e.State).Reverse());
        Assert.Equal("No Cable Detected", events[1].Detail);

        // A restart reads the last state back and does not record "up" again.
        new WanHealth(_store).Record([Wan("green", null)], now.AddSeconds(30));
        Assert.Equal(3, _store.WanEvents(0, 10).Count);
    }

    [Fact]
    public void Classify_follows_the_routers_led()
    {
        Assert.Equal("up", WanHealth.Classify(new WanStatus { Id = 1, Led = "green" }));
        Assert.Equal("down", WanHealth.Classify(new WanStatus { Id = 1, Led = "red" }));
        Assert.Equal("standby", WanHealth.Classify(new WanStatus { Id = 1, Led = "yellow" }));
        Assert.Equal("disabled", WanHealth.Classify(new WanStatus { Id = 1, Led = "green", Enable = false }));
    }

    // ------------------------------------------------------------------ the view

    [Fact]
    public void The_view_has_uptime_a_48_slot_strip_cap_use_and_no_host()
    {
        _store.SetSetting(HealthSettings.MachinesKey, "NAS = 10.20.30.40\nPC = office-pc.lan:3389");
        _store.SetSetting(HealthSettings.CapsKey, "Starlink = 100");
        FirstPoll();
        var now = DateTimeOffset.UtcNow;
        var t = now.ToUnixTimeSeconds();
        // NAS: up for the last hour, down the hour before; PC never checked.
        for (var s = t - 7200; s < t; s += 30) _store.AddMachineChecks(s, [("NAS", s >= t - 3600, s >= t - 3600 ? 1.5 : null)]);
        var today = _router.Wans.LocalDay(now);
        _store.AddWanUsage(1, today, 70_000_000_000, 10_000_000_000);

        var view = new HealthReport(_store, _router, _tailscale).Build(now);

        var nas = view.Machines.Single(m => m.Name == "NAS");
        Assert.Equal((true, 1.5, "ping"), (nas.Up, nas.RttMs, nas.Method));
        Assert.Equal(t - 3600, nas.Since);
        Assert.Equal(50, nas.Uptime24h!.Value, 0);
        Assert.Equal(48, nas.Strip.Count);
        Assert.Contains(nas.Strip, v => v == 0);
        Assert.Null(nas.Strip[0]); // no checks a day ago
        var pc = view.Machines.Single(m => m.Name == "PC");
        Assert.Equal(("tcp", (bool?)null, (double?)null), (pc.Method, pc.Up, pc.Uptime24h));

        var wan = Assert.Single(view.Wans);
        Assert.Equal(("Starlink", "up", 100.0, 80.0), (wan.Name, wan.State, wan.CapGb!.Value, wan.CapUsedPercent!.Value));
        Assert.Equal(70_000_000_000, wan.TodayDownBytes);
        Assert.Equal(80, view.CapWarnPercent);

        var json = PushPayloadJson.Write(view);
        Assert.DoesNotContain("10.20.30.40", json);
        Assert.DoesNotContain("office-pc", json);
        Assert.DoesNotContain("3389", json);
    }

    [Fact]
    public void The_timeline_says_where_each_wan_came_from()
    {
        _store.AddWanEvent(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 30 * 86400, 1, "Starlink", "up", null); // before the 7-day window
        _store.AddWanEvent(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 600, 1, "Starlink", "down", "No Cable Detected");
        _store.AddWanEvent(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 300, 1, "Starlink", "up", "Connected");
        FirstPoll();
        var events = new HealthReport(_store, _router, _tailscale).Build(DateTimeOffset.UtcNow).WanEvents;
        Assert.Equal([("down", "up"), ("up", "down")], events.Select(e => (e.From!, e.To)));
    }

    // ------------------------------------------------------------------ issues

    [Fact]
    public void A_machine_is_down_after_two_failed_checks_not_one_and_a_cap_warns_then_goes_critical()
    {
        _store.SetSetting(HealthSettings.MachinesKey, "NAS = nas");
        _store.SetSetting(HealthSettings.CapsKey, "1 = 100");
        FirstPoll();
        var report = new HealthReport(_store, _router, _tailscale);
        using var radios = new RadioPoller(_store);
        using var geo = new GeoIp(Path.Combine(Path.GetTempPath(), $"hnm-geo-{Guid.NewGuid():N}"));
        using var publisher = new SitePublisher(_store, new IngestHost(_store, geo, new LiveState()), _inventory, _router);
        var issues = new HomeIssues(_store, _router, radios, publisher, report);
        var now = DateTimeOffset.UtcNow;
        var t = now.ToUnixTimeSeconds();

        _store.AddMachineChecks(t - 60, [("NAS", true, 1.0)]);
        _store.AddMachineChecks(t - 30, [("NAS", false, null)]);
        Assert.DoesNotContain(issues.Current(now), i => i.Rule == "machine-down");
        _store.AddMachineChecks(t, [("NAS", false, null)]);
        var down = Assert.Single(issues.Current(now), i => i.Rule == "machine-down");
        Assert.Equal(("NAS is down", "critical"), (down.Title, down.Severity));
        Assert.DoesNotContain("nas ", down.Detail);

        var today = _router.Wans.LocalDay(now);
        _store.AddWanUsage(1, today, 85_000_000_000, 0);
        Assert.Equal("warning", Assert.Single(issues.Current(now), i => i.Rule == "data-cap").Severity);
        _store.AddWanUsage(1, today, 20_000_000_000, 0);
        Assert.Equal("critical", Assert.Single(issues.Current(now), i => i.Rule == "data-cap").Severity);
    }
}
