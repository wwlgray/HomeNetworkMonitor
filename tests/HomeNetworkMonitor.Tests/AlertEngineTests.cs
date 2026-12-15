using System.Text.RegularExpressions;
using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;
using HomeNetworkMonitor.Service;
using C = HomeNetworkMonitor.Service.AlertEngine.Candidate;

namespace HomeNetworkMonitor.Tests;

/// <summary>The alert rules: debounce, recovery after a quiet spell (one alert for a flapping link),
/// off and snooze, a severity change raised as itself, the hourly cap, and the checks the engine
/// makes itself - new devices, unusual upload, watched Tailscale devices - with no LAN address or
/// MAC in anything it raises.</summary>
public partial class AlertEngineTests : IDisposable
{
    private readonly Store _store = Store.InMemory();
    private readonly DeviceInventory _inventory;
    private readonly FakeRouterPoller _router;
    private readonly RadioPoller _radios;
    private readonly GeoIp _geo = new(Path.Combine(Path.GetTempPath(), $"hnm-geo-{Guid.NewGuid():N}"));
    private readonly SitePublisher _publisher;
    private readonly TailscaleReader _tailscale = new();
    private readonly AlertEngine _engine;
    private RouterState _state = new()
    {
        Ok = true, Updated = DateTimeOffset.UtcNow,
        Wan = [new WanStatus { Id = 1, Name = "Starlink", Status = "No Cable Detected", Led = "red", Enable = true },
               new WanStatus { Id = 2, Name = "LTE", Status = "Connected", Led = "green", Enable = true }],
    };
    private readonly DateTimeOffset _t0 = DateTimeOffset.UtcNow;

    public AlertEngineTests()
    {
        _inventory = new DeviceInventory(_store);
        _router = new FakeRouterPoller(_store, _inventory);
        _router.UseFake(() => _state);
        _radios = new RadioPoller(_store);
        _publisher = new SitePublisher(_store, new IngestHost(_store, _geo, new LiveState()), _inventory, _router);
        var issues = new HomeIssues(_store, _router, _radios, _publisher, new HealthReport(_store, _router, _tailscale));
        _engine = new AlertEngine(_store, issues, _router, _tailscale);
    }

    public void Dispose()
    {
        _engine.Dispose();
        _publisher.Dispose();
        _radios.Dispose();
        _tailscale.Dispose();
        _router.Dispose();
        _geo.Dispose();
        _store.Dispose();
        GC.SuppressFinalize(this);
    }

    [GeneratedRegex(@"\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}|(?i:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}|\b[0-9A-F]{12}\b")]
    private static partial Regex AddressLike();

    private static C Wan(string severity = "critical") => new("wan-down:1", AlertRules.Wan, severity, "Starlink is down", "Traffic is on LTE.");

    [Fact]
    public void A_wan_must_be_down_30_seconds_before_it_is_raised()
    {
        _engine.Apply(_t0, [Wan()]);
        Assert.Empty(_store.OpenAlerts());
        _engine.Apply(_t0.AddSeconds(30), [Wan()]);
        var alert = Assert.Single(_store.OpenAlerts());
        Assert.Equal(("wan-down:1", "critical", _t0.ToUnixTimeSeconds()), (alert.Key, alert.Severity, alert.Raised)); // raised as of first seen
    }

    [Fact]
    public void A_flapping_problem_is_one_alert_and_recovers_after_two_quiet_minutes()
    {
        _engine.Apply(_t0, [Wan()]);
        _engine.Apply(_t0.AddSeconds(30), [Wan()]);
        _engine.Apply(_t0.AddSeconds(60), []);   // back up...
        _engine.Apply(_t0.AddSeconds(90), [Wan()]); // ...down again inside two minutes
        _engine.Apply(_t0.AddSeconds(120), []);
        _engine.Apply(_t0.AddSeconds(200), []);
        Assert.Single(_store.OpenAlerts()); // not yet two quiet minutes
        _engine.Apply(_t0.AddSeconds(241), []);
        Assert.Empty(_store.OpenAlerts());
        var all = _store.RecentAlerts(10);
        var only = Assert.Single(all);
        Assert.StartsWith("Recovered at", only.ClearDetail);
    }

    [Fact]
    public void A_rule_turned_off_raises_nothing_and_clears_what_it_had_open()
    {
        _engine.Apply(_t0, [Wan()]);
        _engine.Apply(_t0.AddSeconds(30), [Wan()]);
        Assert.True(_engine.Apply(new AlertRuleChange { Rule = AlertRules.Wan, Enabled = false }, _t0));
        _engine.Apply(_t0.AddSeconds(60), [Wan()]);
        Assert.Empty(_store.OpenAlerts());
        Assert.Equal("The rule was turned off.", _store.RecentAlerts(1)[0].ClearDetail);
        _engine.Apply(_t0.AddSeconds(300), [Wan()]);
        Assert.Empty(_store.OpenAlerts());
        Assert.False(_engine.Rules(_t0).Single(r => r.Rule == AlertRules.Wan).Enabled);
    }

    [Fact]
    public void A_snoozed_rule_waits_then_raises_if_the_problem_is_still_there()
    {
        _engine.Apply(new AlertRuleChange { Rule = AlertRules.Wan, SnoozeMinutes = 60 }, _t0);
        Assert.Equal(_t0.AddMinutes(60).ToUnixTimeSeconds(), _engine.Rules(_t0).Single(r => r.Rule == AlertRules.Wan).SnoozedUntil);
        _engine.Apply(_t0, [Wan()]);
        _engine.Apply(_t0.AddMinutes(30), [Wan()]);
        Assert.Empty(_store.OpenAlerts());
        _engine.Apply(_t0.AddMinutes(61), [Wan()]);
        Assert.Single(_store.OpenAlerts());

        // 0 ends a snooze; a silly length is held to a week; an unknown rule is refused.
        _engine.Apply(new AlertRuleChange { Rule = AlertRules.Radio, SnoozeMinutes = 99_999_999 }, _t0);
        Assert.Equal(_t0.AddMinutes(AlertRules.MaxSnoozeMinutes).ToUnixTimeSeconds(), _engine.Rules(_t0).Single(r => r.Rule == AlertRules.Radio).SnoozedUntil);
        _engine.Apply(new AlertRuleChange { Rule = AlertRules.Radio, SnoozeMinutes = 0 }, _t0);
        Assert.Null(_engine.Rules(_t0).Single(r => r.Rule == AlertRules.Radio).SnoozedUntil);
        Assert.False(_engine.Apply(new AlertRuleChange { Rule = "nonsense", Enabled = false }, _t0));
    }

    [Fact]
    public void A_cap_warning_that_goes_over_is_closed_and_raised_again_as_critical()
    {
        var warn = new C("data-cap:1", AlertRules.DataCap, "warning", "Starlink at 85% of its data cap", null);
        var over = new C("data-cap:1", AlertRules.DataCap, "critical", "Starlink is over its data cap", null);
        _engine.Apply(_t0, [warn]);
        _engine.Apply(_t0.AddMinutes(10), [over]);
        _engine.Apply(_t0.AddMinutes(10).AddSeconds(30), [over]);
        var open = Assert.Single(_store.OpenAlerts());
        Assert.Equal("critical", open.Severity);
        Assert.Equal(2, _store.RecentAlerts(10).Count);
    }

    [Fact]
    public void No_more_than_thirty_raises_an_hour_and_the_rest_wait_their_turn()
    {
        var many = Enumerable.Range(0, 40).Select(i => new C($"machine-down:M{i}", AlertRules.Machine, "critical", $"M{i} is down", null)).ToList();
        _engine.Apply(_t0, many);
        Assert.Equal(AlertEngine.MaxRaisesPerHour, _store.OpenAlerts().Count);
        _engine.Apply(_t0.AddMinutes(30), many);
        Assert.Equal(AlertEngine.MaxRaisesPerHour, _store.OpenAlerts().Count);
        _engine.Apply(_t0.AddMinutes(61), many);
        Assert.Equal(40, _store.OpenAlerts().Count);
    }

    [Fact]
    public void The_wan_alert_says_which_wan_carries_the_traffic()
    {
        _router.FreezeAfterFirstPoll();
        _router.WaitForFirstPoll();
        var wan = Assert.Single(_engine.Gather(DateTimeOffset.UtcNow), c => c.Rule == AlertRules.Wan);
        Assert.Equal("Starlink is down", wan.Title);
        Assert.Equal("No Cable Detected. Traffic is on LTE.", wan.Detail);
    }

    [Fact]
    public void A_new_unnamed_device_is_raised_by_name_or_vendor_never_its_mac_and_a_burst_is_one_alert()
    {
        _router.FreezeAfterFirstPoll();
        _router.WaitForFirstPoll();
        var now = DateTimeOffset.UtcNow;
        _store.TouchDevice("AABBCC000001", "192.168.50.77", now.AddMinutes(-5));
        _inventory.SetVendor("AABBCC000001", "Espressif");
        _store.TouchDevice("AABBCC000002", "192.168.50.78", now.AddDays(-3)); // not new
        var c = Assert.Single(_engine.Gather(now), x => x.Rule == AlertRules.NewDevice);
        Assert.Equal("New device: a Espressif device", c.Title);
        Assert.DoesNotMatch(AddressLike(), c.Key + c.Title + c.Detail);

        _inventory.SetName("AABBCC000001", "Kitchen plug");
        Assert.DoesNotContain(_engine.Gather(now), x => x.Rule == AlertRules.NewDevice);

        for (var i = 3; i < 9; i++) _store.TouchDevice($"AABBCC00000{i}", $"192.168.50.{i}", now.AddMinutes(-1));
        var burst = Assert.Single(_engine.Gather(now), x => x.Rule == AlertRules.NewDevice);
        Assert.Equal(("new-device:burst", "6 new devices on the network"), (burst.Key, burst.Title));
    }

    [Fact]
    public void Unusual_upload_needs_a_day_of_history_and_five_times_the_usual_and_names_no_mac()
    {
        _router.FreezeAfterFirstPoll();
        _router.WaitForFirstPoll();
        var now = DateTimeOffset.UtcNow;
        var t = now.ToUnixTimeSeconds() / 60 * 60;
        _store.TouchDevice("AABBCC0000AA", "192.168.50.90", now.AddDays(-3));
        _inventory.SetName("AABBCC0000AA", "Office PC");
        for (var m = t - 2 * 86400; m < t - 3600; m += 60) _store.AddDeviceRates(m, [("AABBCC0000AA", 1000, 100)]);
        for (var m = t - 600; m <= t; m += 60) _store.AddDeviceRates(m, [("AABBCC0000AA", 1000, 8000)]);

        var c = Assert.Single(_engine.Gather(now), x => x.Rule == AlertRules.Upload);
        Assert.Equal("Office PC is uploading far more than usual", c.Title);
        Assert.Contains("8 Mbps", c.Detail);
        Assert.DoesNotMatch(AddressLike(), c.Key + c.Title + c.Detail);
    }

    [Fact]
    public async Task A_watched_tailscale_device_offline_or_missing_is_a_problem()
    {
        _tailscale.UseFake(() => """
            {"BackendState":"Running","Self":{"DNSName":"home-pc.t.ts.net.","Online":true},
             "Peer":{"a":{"DNSName":"phone.t.ts.net.","Online":false,"LastSeen":"2026-12-14T20:00:00Z"},
                     "b":{"DNSName":"laptop.t.ts.net.","Online":true}}}
            """);
        await _tailscale.ReadOnceAsync();
        _store.SetSetting(AlertEngine.TailscaleWatchKey, "phone\nlaptop\ncamper");
        var found = _engine.Gather(DateTimeOffset.UtcNow).Where(x => x.Rule == AlertRules.Tailscale).ToList();
        Assert.Equal(["phone is offline on Tailscale", "camper is offline on Tailscale"], found.Select(x => x.Title));
        Assert.Equal("Not on the tailnet at all.", found[1].Detail);
    }

    [Fact]
    public void The_push_carries_every_open_alert_the_recent_recoveries_and_the_rules()
    {
        _engine.Apply(_t0, [Wan()]);
        _engine.Apply(_t0.AddSeconds(30), [Wan()]);
        var machine = new C("machine-down:NAS", AlertRules.Machine, "critical", "NAS is down", null);
        _engine.Apply(_t0.AddSeconds(30), [Wan(), machine]);
        _engine.Apply(_t0.AddSeconds(60), [Wan()]);
        _engine.Apply(_t0.AddSeconds(200), [Wan()]);

        var push = _engine.BuildPush(_t0.AddSeconds(200));
        Assert.True(push.Complete);
        Assert.Equal(["wan-down:1", "machine-down:NAS"], push.Alerts.Select(a => a.Key));
        Assert.Null(push.Alerts[0].Cleared);
        Assert.NotNull(push.Alerts[1].Cleared);
        Assert.Equal(AlertRules.All.Count, push.Rules.Count);
    }
}
