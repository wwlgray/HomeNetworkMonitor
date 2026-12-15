using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Web.Data;
using HomeNetworkMonitor.Web.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace HomeNetworkMonitor.Web.Tests;

/// <summary>
/// The network alerts: "home has gone quiet" after five minutes without a push and "recovered"
/// when pushes come back; one email per raise and per recovery; no storms (an open alert is not
/// raised twice, the same alert is mailed at most once per half hour, the site at most twelve an
/// hour); mail failures retried, then given up; everything recorded in the history.
/// </summary>
public class NetworkAlertsTests : IDisposable
{
    private readonly HnmDbContext db = TestDb.Create(nameof(NetworkAlertsTests) + Guid.NewGuid().ToString("N"));
    private readonly Clock clock = new(new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc));
    private readonly Mail mail = new();

    public void Dispose() => db.Dispose();

    private NetworkAlerts Alerts(string recipient = "owner@example.com", bool mailServer = true)
    {
        var settings = new SiteSettings(db, clock);
        Assert.Empty(settings.SaveAsync(new Dictionary<string, string?> { [SiteSettings.AlertEmailKey] = recipient }).GetAwaiter().GetResult());
        return new(db, mail,
            Options.Create(mailServer ? new EmailOptions { FromAddress = "alerts@example.com", Smtp = new SmtpOptions { Host = "smtp.example.com" } } : new EmailOptions()),
            settings, Options.Create(new SiteOptions { PublicUrl = "https://example.com" }),
            clock, NullLogger<NetworkAlerts>.Instance);
    }

    private void Pushed(DateTime at)
    {
        db.NetworkPushNonces.Add(new NetworkPushNonce { Nonce = Guid.NewGuid().ToString("N"), Seen_Date = at });
        db.SaveChanges();
    }

    [Fact]
    public async Task Nothing_happens_before_home_has_ever_pushed()
    {
        clock.Advance(TimeSpan.FromHours(3));
        await Alerts().CheckHomeSilentAsync();
        Assert.Empty(db.NetworkAlerts);
    }

    [Fact]
    public async Task Five_quiet_minutes_raise_one_alert_and_a_push_clears_it_with_one_email_each()
    {
        Pushed(clock.Now);
        clock.Advance(TimeSpan.FromMinutes(4));
        await Alerts().CheckHomeSilentAsync();
        Assert.Empty(db.NetworkAlerts); // four minutes is not quiet

        clock.Advance(TimeSpan.FromMinutes(2));
        await Alerts().CheckHomeSilentAsync();
        await Alerts().CheckHomeSilentAsync(); // already open: not raised twice
        var alert = Assert.Single(db.NetworkAlerts);
        Assert.Equal(NetworkAlerts.HomeSilentKey, alert.AlertKey);
        Assert.Null(alert.Cleared_Date);

        Assert.Equal(1, await Alerts().DispatchEmailsAsync());
        Assert.Equal(0, await Alerts().DispatchEmailsAsync()); // mailed once only
        var raised = Assert.Single(mail.Sent);
        Assert.Equal("owner@example.com", raised.To);
        Assert.Equal("Home Network Monitor", raised.FromName);
        Assert.Contains("Home has gone quiet", raised.Subject);
        Assert.Contains("https://example.com/network", raised.TextBody);

        clock.Advance(TimeSpan.FromMinutes(10));
        Pushed(clock.Now);
        await Alerts().CheckHomeSilentAsync();
        alert = Assert.Single(db.NetworkAlerts);
        Assert.NotNull(alert.Cleared_Date);
        Assert.Contains("Pushes resumed", alert.ClearDetail);

        Assert.Equal(1, await Alerts().DispatchEmailsAsync());
        Assert.StartsWith("Recovered:", mail.Sent[1].Subject);
        Assert.NotNull(db.NetworkAlerts.Single().ClearEmail_Date);
    }

    [Fact]
    public async Task A_site_restart_is_not_home_going_quiet()
    {
        Pushed(clock.Now.AddMinutes(-20)); // the site was down for a publish; pushes were refused
        var started = clock.Now;
        await Alerts().CheckHomeSilentAsync(started);
        Assert.Empty(db.NetworkAlerts);
        clock.Advance(TimeSpan.FromMinutes(5)); // still nothing five minutes after the site came up
        await Alerts().CheckHomeSilentAsync(started);
        Assert.Single(db.NetworkAlerts);
    }

    [Fact]
    public async Task A_flapping_alert_is_mailed_once_per_half_hour_and_recorded_every_time()
    {
        var alerts = Alerts();
        for (var i = 0; i < 4; i++)
        {
            await alerts.RaiseAsync("wan-down:1", "home", "wan-down", "critical", "WAN 1 is down", null);
            await alerts.DispatchEmailsAsync();
            clock.Advance(TimeSpan.FromMinutes(2));
            await alerts.ClearAsync("wan-down:1", "WAN 1 is back");
            await alerts.DispatchEmailsAsync();
            clock.Advance(TimeSpan.FromMinutes(5));
        }
        Assert.Equal(4, db.NetworkAlerts.Count());
        // The first raise and its recovery; the rest are in the history with the reason.
        Assert.Equal(2, mail.Sent.Count);
        Assert.Equal(3, db.NetworkAlerts.Count(a => a.RaiseEmailNote != null && a.RaiseEmailNote.StartsWith("not mailed")));
        Assert.All(db.NetworkAlerts.Where(a => a.RaiseEmail_Date == null), a => Assert.Null(a.ClearEmail_Date));
    }

    [Fact]
    public async Task No_more_than_twelve_alert_emails_an_hour()
    {
        var alerts = Alerts();
        for (var i = 0; i < 20; i++)
            await alerts.RaiseAsync($"machine-down:{i}", "home", "machine-down", "warning", $"Machine {i} is down", null);
        Assert.Equal(NetworkAlerts.MaxEmailsPerHour, await alerts.DispatchEmailsAsync());
        Assert.Equal(8, db.NetworkAlerts.Count(a => a.RaiseEmailNote != null && a.RaiseEmailNote.Contains("this hour")));
    }

    [Fact]
    public async Task A_failed_mail_is_retried_then_given_up()
    {
        mail.Fail = true;
        var alerts = Alerts();
        await alerts.RaiseAsync("home-silent", "site", "home-silent", "critical", "Home has gone quiet", null);
        for (var i = 0; i < 5; i++) await alerts.DispatchEmailsAsync();
        var alert = db.NetworkAlerts.Single();
        Assert.Equal(NetworkAlerts.MaxEmailAttempts, alert.RaiseEmailAttempts);
        Assert.StartsWith("failed:", alert.RaiseEmailNote);
        Assert.Null(alert.RaiseEmail_Date);
    }

    [Fact]
    public async Task An_empty_recipient_turns_mail_off_but_keeps_the_history()
    {
        var alerts = Alerts(recipient: "");
        await alerts.RaiseAsync("home-silent", "site", "home-silent", "critical", "Home has gone quiet", null);
        Assert.Equal(0, await alerts.DispatchEmailsAsync());
        Assert.Empty(mail.Sent);
        Assert.Single(db.NetworkAlerts);
    }

    [Fact]
    public async Task A_site_restart_does_not_clear_home_gone_quiet_only_a_push_does()
    {
        Pushed(clock.Now);
        clock.Advance(TimeSpan.FromMinutes(6));
        await Alerts().CheckHomeSilentAsync();
        Assert.Null(db.NetworkAlerts.Single().Cleared_Date);

        // The site restarts (a publish) while home is still silent: the silence is measured from
        // the restart, so the check lands in its "not quiet" branch - but nothing came back.
        clock.Advance(TimeSpan.FromMinutes(4));
        await Alerts().CheckHomeSilentAsync(siteStarted: clock.Now.AddMinutes(-1));
        Assert.Null(db.NetworkAlerts.Single().Cleared_Date);

        // Home pushes: now it clears, and says for how long home was quiet.
        clock.Advance(TimeSpan.FromMinutes(1));
        Pushed(clock.Now);
        await Alerts().CheckHomeSilentAsync(siteStarted: clock.Now.AddMinutes(-2));
        var alert = db.NetworkAlerts.Single();
        Assert.NotNull(alert.Cleared_Date);
        Assert.Contains("quiet for about 11 min", alert.ClearDetail);
    }

    // ---------------------------------------------------------------- home's alerts

    private static long Unix(DateTime d) => new DateTimeOffset(DateTime.SpecifyKind(d, DateTimeKind.Utc)).ToUnixTimeSeconds();

    private AlertItem Item(string id, string key, DateTime raised, DateTime? cleared = null) => new()
    {
        Id = id, Key = key, Rule = "wan", Severity = "critical", Title = "Starlink is down", Detail = "Traffic is on LTE.",
        Raised = Unix(raised), Cleared = cleared is { } c ? Unix(c) : null, ClearDetail = cleared is null ? null : "Recovered at 12:10 PM.",
    };

    [Fact]
    public async Task Home_raises_are_added_and_mailed_and_its_recoveries_close_them_and_are_mailed()
    {
        var raised = clock.Now.AddMinutes(-1);
        var rules = new[] { new AlertRuleState { Rule = "wan", Label = "WAN down or failover", Enabled = true } };
        await NetworkAlerts.ApplyHomeAsync(db, new AlertsPush { Alerts = [Item("a1", "wan-down:1", raised)], Rules = rules, Complete = true }, clock.Now);
        await NetworkAlerts.ApplyHomeAsync(db, new AlertsPush { Alerts = [Item("a1", "wan-down:1", raised)], Rules = rules, Complete = true }, clock.Now);
        var row = Assert.Single(db.NetworkAlerts);
        Assert.Equal(("home", "a1", "wan-down:1"), (row.Source, row.HomeAlertId, row.AlertKey));
        Assert.Equal(1, await Alerts().DispatchEmailsAsync());
        Assert.Equal("Alert: Starlink is down", mail.Sent[0].Subject); // critical reads "Alert"
        Assert.Equal("WAN down or failover", Assert.Single(NetworkAlertRules.Rules!).Label);

        clock.Advance(TimeSpan.FromMinutes(10));
        await NetworkAlerts.ApplyHomeAsync(db, new AlertsPush { Alerts = [Item("a1", "wan-down:1", raised, clock.Now)], Complete = true }, clock.Now);
        Assert.NotNull(db.NetworkAlerts.Single().Cleared_Date);
        Assert.Equal(1, await Alerts().DispatchEmailsAsync());
        Assert.StartsWith("Recovered:", mail.Sent[1].Subject);
        NetworkAlertRules.Reset();
    }

    [Fact]
    public async Task An_alert_home_no_longer_lists_has_cleared_and_one_that_came_and_went_unseen_is_not_mailed()
    {
        await NetworkAlerts.ApplyHomeAsync(db, new AlertsPush { Alerts = [Item("a1", "wan-down:1", clock.Now)], Complete = true }, clock.Now);
        clock.Advance(TimeSpan.FromHours(3)); // the site missed the recovery: home only sends two hours of them
        await NetworkAlerts.ApplyHomeAsync(db, new AlertsPush
        {
            Alerts = [Item("b2", "machine-down:NAS", clock.Now.AddMinutes(-20), clock.Now.AddMinutes(-5))], Complete = true,
        }, clock.Now);
        var a1 = db.NetworkAlerts.Single(a => a.HomeAlertId == "a1");
        Assert.Equal("Cleared at home.", a1.ClearDetail);
        var b2 = db.NetworkAlerts.Single(a => a.HomeAlertId == "b2");
        Assert.NotNull(b2.Cleared_Date);
        Assert.StartsWith("not mailed", b2.RaiseEmailNote);
        await Alerts().DispatchEmailsAsync();
        Assert.DoesNotContain(mail.Sent, m => m.Subject.Contains("NAS"));
    }

    [Fact]
    public async Task A_newer_raise_of_the_same_thing_closes_the_one_left_open()
    {
        await NetworkAlerts.ApplyHomeAsync(db, new AlertsPush { Alerts = [Item("a1", "wan-down:1", clock.Now)] }, clock.Now);
        clock.Advance(TimeSpan.FromMinutes(30));
        await NetworkAlerts.ApplyHomeAsync(db, new AlertsPush { Alerts = [Item("a2", "wan-down:1", clock.Now)] }, clock.Now);
        Assert.Equal("Superseded by a newer alert from home.", db.NetworkAlerts.Single(a => a.HomeAlertId == "a1").ClearDetail);
        Assert.Null(db.NetworkAlerts.Single(a => a.HomeAlertId == "a2").Cleared_Date);
    }

    [Fact]
    public void Rule_changes_wait_for_home_and_go_once()
    {
        NetworkAlertRules.Reset();
        Assert.False(NetworkAlertRules.Enqueue(new AlertRuleChange { Rule = "nonsense", Enabled = false }));
        Assert.False(NetworkAlertRules.Enqueue(new AlertRuleChange { Rule = "wan" })); // changes nothing
        Assert.True(NetworkAlertRules.Enqueue(new AlertRuleChange { Rule = "wan", SnoozeMinutes = 99_999_999 }));
        var drained = Assert.Single(NetworkAlertRules.Drain());
        Assert.Equal(AlertRules.MaxSnoozeMinutes, drained.SnoozeMinutes);
        Assert.Empty(NetworkAlertRules.Drain());
        for (var i = 0; i < 30; i++) NetworkAlertRules.Enqueue(new AlertRuleChange { Rule = "wan", Enabled = i % 2 == 0 });
        Assert.Equal(NetworkAlertRules.MaxPending, NetworkAlertRules.Drain().Count);
    }

    private sealed class Clock(DateTime now) : TimeProvider
    {
        public DateTime Now { get; private set; } = now;
        public void Advance(TimeSpan by) => Now += by;
        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
    }

    private sealed class Mail : IEmailSender
    {
        public List<EmailMessage> Sent { get; } = [];
        public bool Fail { get; set; }
        public Task SendAsync(EmailMessage request, CancellationToken cancellationToken = default)
        {
            if (Fail) throw new InvalidOperationException("smtp refused");
            Sent.Add(request);
            return Task.CompletedTask;
        }
    }
}
