using HomeNetworkMonitor.Core;
using System.Net;
using HomeNetworkMonitor.Web.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>
/// The network alerts: raising and clearing them in the alert history, the site's own
/// "home has gone quiet" check, and mailing each raise and recovery to the address in Settings
/// through the site's mail server - so home never needs a mail login of its own.
///
/// No storms: an alert key that is already open is not raised again; a raise mails at most once
/// per repeat gap for the same key (a flapping link is one email, then the history), and the whole
/// site sends at most so many alert emails an hour. Both are settings (defaults
/// <see cref="PerKeyEmailGap"/> and <see cref="MaxEmailsPerHour"/>). A recovery is mailed only when
/// its raise was. Anything not mailed says why in the history. Names only: titles and details
/// never carry a LAN address or a MAC.
/// </summary>
public sealed class NetworkAlerts(HnmDbContext db, IEmailSender email, IOptions<EmailOptions> mailOptions,
    SiteSettings settings, IOptions<SiteOptions> site, TimeProvider clock, ILogger<NetworkAlerts> logger)
{
    /// <summary>How long without a push before the site says home has gone quiet, by default.</summary>
    public static readonly TimeSpan SilentAfter = TimeSpan.FromMinutes(5);

    /// <summary>The site's own alert key for "no push from home".</summary>
    public const string HomeSilentKey = "home-silent";

    /// <summary>A second raise of the same key within this gap is recorded, not mailed (default).</summary>
    public static readonly TimeSpan PerKeyEmailGap = TimeSpan.FromMinutes(30);

    /// <summary>The most alert emails the site sends in any hour (default).</summary>
    public const int MaxEmailsPerHour = 12;

    /// <summary>A mail that keeps failing is given up after this many tries.</summary>
    public const int MaxEmailAttempts = 3;

    /// <summary>An unsent mail older than this is not worth sending any more.</summary>
    public static readonly TimeSpan EmailStaleAfter = TimeSpan.FromHours(2);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    // ---------------------------------------------------------------- raise and clear

    /// <summary>Raises an alert unless the same key is already open. Returns the new row, or
    /// null when one was already open.</summary>
    public async Task<NetworkAlert?> RaiseAsync(string key, string source, string rule, string severity, string title,
        string? detail, string? homeAlertId = null, DateTime? at = null, CancellationToken ct = default)
    {
        if (await db.NetworkAlerts.AnyAsync(a => a.AlertKey == key && a.Cleared_Date == null, ct)) return null;
        var alert = new NetworkAlert
        {
            AlertKey = Cut(key, 80)!, Source = source, RuleName = Cut(rule, 40)!, Severity = Cut(severity, 10)!,
            Title = Cut(title, 200)!, Detail = Cut(detail, 1000), HomeAlertId = Cut(homeAlertId, 40),
            Raised_Date = at ?? Now,
        };
        db.NetworkAlerts.Add(alert);
        await db.SaveChangesAsync(ct);
        return alert;
    }

    /// <summary>Clears the open alert for a key. Returns it, or null when none was open.</summary>
    public async Task<NetworkAlert?> ClearAsync(string key, string? detail, DateTime? at = null, CancellationToken ct = default)
    {
        var open = await db.NetworkAlerts.Where(a => a.AlertKey == key && a.Cleared_Date == null)
            .OrderByDescending(a => a.NetworkAlertID_PK).FirstOrDefaultAsync(ct);
        if (open is null) return null;
        open.Cleared_Date = at ?? Now;
        open.ClearDetail = Cut(detail, 1000);
        await db.SaveChangesAsync(ct);
        return open;
    }

    // ---------------------------------------------------------------- home's alerts

    /// <summary>The most alerts one push may carry.</summary>
    public const int MaxHomeAlertsPerPush = 300;

    /// <summary>
    /// Takes home's alerts push into the history: a raise the site has not seen is added (and so
    /// mailed); a recovery closes the open row (and so is mailed, when the raise was); and, since
    /// the push lists every open alert, a home alert held open here that home no longer lists has
    /// cleared at home. An alert that was raised and cleared before the site heard of it (the site
    /// was down) is recorded but not mailed - a raise and its recovery at once help nobody. Home's
    /// rule states are kept for the Alerts tab. Returns how many rows changed.
    /// </summary>
    public static async Task<int> ApplyHomeAsync(HnmDbContext db, AlertsPush push, DateTime nowUtc, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(push);
        static DateTime Utc(long t) => DateTimeOffset.FromUnixTimeSeconds(t).UtcDateTime;
        var items = push.Alerts.Where(a => a is { Id.Length: > 0 and <= 40, Key.Length: > 0 }).Take(MaxHomeAlertsPerPush).ToList();
        var ids = items.Select(a => a.Id).ToList();
        var rows = await db.NetworkAlerts
            .Where(a => a.Source == "home" && (a.Cleared_Date == null || (a.HomeAlertId != null && ids.Contains(a.HomeAlertId))))
            .ToListAsync(ct);
        var changed = 0;
        foreach (var item in items)
        {
            var row = rows.FirstOrDefault(r => r.HomeAlertId == item.Id);
            if (row is null)
            {
                // Another raise of the same thing still open here (its recovery was missed): close it.
                foreach (var stale in rows.Where(r => r.Cleared_Date == null && r.AlertKey == Cut(item.Key, 80)))
                {
                    stale.Cleared_Date = Utc(item.Raised);
                    stale.ClearDetail = "Superseded by a newer alert from home.";
                    changed++;
                }
                row = new NetworkAlert
                {
                    AlertKey = Cut(item.Key, 80)!, Source = "home", RuleName = Cut(item.Rule, 40)!, Severity = Cut(item.Severity, 10)!,
                    Title = Cut(item.Title, 200)!, Detail = Cut(item.Detail, 1000), HomeAlertId = item.Id,
                    Raised_Date = Utc(item.Raised),
                    Cleared_Date = item.Cleared is { } c ? Utc(c) : null, ClearDetail = Cut(item.ClearDetail, 1000),
                    RaiseEmailNote = item.Cleared is null ? null : "not mailed: it had cleared before the site heard of it",
                };
                db.NetworkAlerts.Add(row);
                rows.Add(row);
                changed++;
            }
            else if (row.Cleared_Date is null && item.Cleared is { } cleared)
            {
                row.Cleared_Date = Utc(cleared);
                row.ClearDetail = Cut(item.ClearDetail, 1000);
                changed++;
            }
        }
        if (push.Complete)
        {
            var listedOpen = items.Where(i => i.Cleared is null).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var row in rows.Where(r => r.Cleared_Date == null && r.HomeAlertId is not null && !listedOpen.Contains(r.HomeAlertId)))
            {
                row.Cleared_Date = nowUtc;
                row.ClearDetail = "Cleared at home.";
                changed++;
            }
        }
        await db.SaveChangesAsync(ct);
        NetworkAlertRules.SetFromHome(push.Rules);
        return changed;
    }

    // ---------------------------------------------------------------- home silent

    /// <summary>When the last verified push arrived (site clock), or null when home has never
    /// pushed. A nonce row is written only after the signature checks out, so junk cannot keep
    /// home looking alive.</summary>
    public async Task<DateTime?> LastPushAsync(CancellationToken ct = default) =>
        await db.NetworkPushNonces.MaxAsync(n => (DateTime?)n.Seen_Date, ct);

    /// <summary>Raises "home has gone quiet" after <see cref="SilentAfter"/> without a push, and
    /// clears it when pushes come back. Nothing until home has pushed at least once. The silence
    /// is measured from no earlier than <paramref name="siteStarted"/>: pushes refused while the
    /// site itself was down (a publish) are not home going quiet.</summary>
    public async Task CheckHomeSilentAsync(DateTime? siteStarted = null, CancellationToken ct = default)
    {
        var last = await LastPushAsync(ct);
        if (last is null) return;
        var now = Now;
        var since = siteStarted is { } started && started > last.Value ? started : last.Value;
        var silentAfter = TimeSpan.FromMinutes(await settings.GetIntAsync(SiteSettings.SilentMinutesKey, ct));
        var zone = await ZoneAsync(ct);
        if (now - since >= silentAfter)
        {
            await RaiseAsync(HomeSilentKey, "site", "home-silent", "critical", "Home has gone quiet",
                $"No push from home since {Local(last.Value, zone)} ({Minutes(now - last.Value)}). The router, the "
                + "internet connection or the home service may be down.", ct: ct);
        }
        else
        {
            var open = await db.NetworkAlerts.Where(a => a.AlertKey == HomeSilentKey && a.Cleared_Date == null)
                .Select(a => (DateTime?)a.Raised_Date).FirstOrDefaultAsync(ct);
            // Only a push that arrived after the raise is home coming back. A site restart also
            // lands here (the silence is measured from the restart), and must not clear it.
            if (open is null || last.Value <= open.Value) return;
            // Quiet from the last push before the raise to the first one after it.
            var raisedAt = open.Value;
            var before = await db.NetworkPushNonces.Where(n => n.Seen_Date <= raisedAt).MaxAsync(n => (DateTime?)n.Seen_Date, ct);
            var resumed = await db.NetworkPushNonces.Where(n => n.Seen_Date > raisedAt).MinAsync(n => (DateTime?)n.Seen_Date, ct) ?? last.Value;
            await ClearAsync(HomeSilentKey,
                $"Pushes resumed at {Local(resumed, zone)}." + (before is { } b ? $" Home was quiet for about {Minutes(resumed - b)}." : ""),
                ct: ct);
        }
    }

    // ---------------------------------------------------------------- email

    /// <summary>
    /// Mails what is waiting: raises not yet mailed, and recoveries whose raise was mailed.
    /// Returns how many emails went out. A failure is counted and retried on the next pass, up
    /// to <see cref="MaxEmailAttempts"/>; the rate limits leave a note instead of an email.
    /// </summary>
    public async Task<int> DispatchEmailsAsync(CancellationToken ct = default)
    {
        var to = await settings.GetAsync(SiteSettings.AlertEmailKey, ct);
        if (string.IsNullOrWhiteSpace(to)) return 0;
        var perKeyGap = TimeSpan.FromMinutes(await settings.GetIntAsync(SiteSettings.PerKeyGapMinutesKey, ct));
        var maxPerHour = await settings.GetIntAsync(SiteSettings.MaxEmailsPerHourKey, ct);
        var fromName = await settings.GetAsync(SiteSettings.AlertFromNameKey, ct);
        var zone = await ZoneAsync(ct);
        // No mail server: say so in the history once per alert, rather than failing three times.
        var mailReady = mailOptions.Value.IsConfigured;
        var now = Now;
        var staleBefore = now - EmailStaleAfter;
        var hourAgo = now.AddHours(-1);
        var sentLastHour = await db.NetworkAlerts.CountAsync(a => a.RaiseEmail_Date >= hourAgo, ct)
                           + await db.NetworkAlerts.CountAsync(a => a.ClearEmail_Date >= hourAgo, ct);
        var sent = 0;

        var raises = await db.NetworkAlerts
            .Where(a => a.RaiseEmail_Date == null && a.RaiseEmailAttempts < MaxEmailAttempts
                        && (a.RaiseEmailNote == null || a.RaiseEmailNote.StartsWith("failed")) && a.Raised_Date >= staleBefore)
            .OrderBy(a => a.Raised_Date).ToListAsync(ct);
        foreach (var alert in raises)
        {
            var gapStart = alert.Raised_Date - perKeyGap;
            var key = alert.AlertKey;
            var id = alert.NetworkAlertID_PK;
            if (await db.NetworkAlerts.AnyAsync(a => a.AlertKey == key && a.NetworkAlertID_PK != id
                    && a.RaiseEmail_Date != null && a.RaiseEmail_Date >= gapStart, ct))
            {
                alert.RaiseEmailNote = $"not mailed: the same alert was mailed less than {(int)perKeyGap.TotalMinutes} minutes ago";
                continue;
            }
            if (sentLastHour + sent >= maxPerHour)
            {
                alert.RaiseEmailNote = $"not mailed: over {maxPerHour} alert emails this hour";
                continue;
            }
            if (!mailReady) { alert.RaiseEmailNote = NoMailServer; continue; }
            alert.RaiseEmailAttempts++;
            if (await TrySendAsync(to, fromName, $"{SeverityWord(alert.Severity)}: {alert.Title}", RaiseBody(alert, zone), ct) is { } error)
                alert.RaiseEmailNote = Cut("failed: " + error, 200);
            else { alert.RaiseEmail_Date = Now; alert.RaiseEmailNote = null; sent++; }
        }

        var clears = await db.NetworkAlerts
            .Where(a => a.Cleared_Date != null && a.Cleared_Date >= staleBefore && a.RaiseEmail_Date != null
                        && a.ClearEmail_Date == null && a.ClearEmailAttempts < MaxEmailAttempts
                        && (a.ClearEmailNote == null || a.ClearEmailNote.StartsWith("failed")))
            .OrderBy(a => a.Cleared_Date).ToListAsync(ct);
        foreach (var alert in clears)
        {
            if (sentLastHour + sent >= maxPerHour)
            {
                alert.ClearEmailNote = $"not mailed: over {maxPerHour} alert emails this hour";
                continue;
            }
            if (!mailReady) { alert.ClearEmailNote = NoMailServer; continue; }
            alert.ClearEmailAttempts++;
            if (await TrySendAsync(to, fromName, $"Recovered: {alert.Title}", ClearBody(alert, zone), ct) is { } error)
                alert.ClearEmailNote = Cut("failed: " + error, 200);
            else { alert.ClearEmail_Date = Now; alert.ClearEmailNote = null; sent++; }
        }

        await db.SaveChangesAsync(ct);
        return sent;
    }

    /// <summary>What the history says when no mail server is configured.</summary>
    public const string NoMailServer = "not mailed: no mail server is set (Email__Smtp__Host)";

    private async Task<string?> TrySendAsync(string to, string fromName, string subject, (string Text, string Html) body, CancellationToken ct)
    {
        try
        {
            await email.SendAsync(new EmailMessage(to, fromName, Cut(subject, 180)!, body.Text, body.Html), ct);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Network alert email failed: {Subject}", subject);
            return ex.Message;
        }
    }

    private (string Text, string Html) RaiseBody(NetworkAlert a, TimeZoneInfo zone) => Body(
        a.Title, a.Detail, $"Raised {Local(a.Raised_Date, zone)}.");

    private (string Text, string Html) ClearBody(NetworkAlert a, TimeZoneInfo zone) => Body(
        $"Recovered: {a.Title}", a.ClearDetail, $"Raised {Local(a.Raised_Date, zone)}, recovered {Local(a.Cleared_Date!.Value, zone)}.");

    private (string Text, string Html) Body(string heading, string? detail, string when)
    {
        // The link back is only there when the site knows its own public address (Site__PublicUrl).
        var link = site.Value.PublicUrl is { Length: > 0 } baseUrl ? baseUrl.TrimEnd('/') + "/network" : null;
        var text = $"{heading}\n\n{detail}\n\n{when}\n" + (link is null ? "" : $"\nThe dashboard: {link}\n");
        var html = $"""
            <div style="font-family:Segoe UI,Arial,sans-serif;font-size:15px;color:#1d2433">
            <p style="font-size:17px;font-weight:600;margin:0 0 10px">{WebUtility.HtmlEncode(heading)}</p>
            <p style="margin:0 0 10px">{WebUtility.HtmlEncode(detail ?? "")}</p>
            <p style="margin:0 0 14px;color:#5b6478">{WebUtility.HtmlEncode(when)}</p>
            {(link is null ? "" : $"<p style=\"margin:0\"><a href=\"{WebUtility.HtmlEncode(link)}\">Open the dashboard</a></p>")}
            </div>
            """;
        return (text, html);
    }

    // ---------------------------------------------------------------- helpers

    private static string SeverityWord(string severity) => severity switch
    {
        "critical" => "Alert",
        "warning" => "Warning",
        _ => "Notice",
    };

    /// <summary>The time zone in Settings, or UTC.</summary>
    private async Task<TimeZoneInfo> ZoneAsync(CancellationToken ct) =>
        SiteSettings.ZoneOrNull(await settings.GetAsync(SiteSettings.TimeZoneKey, ct)) ?? TimeZoneInfo.Utc;

    /// <summary>A time in the owner's zone, with the zone named, for emails and details.</summary>
    public static string Local(DateTime utc, TimeZoneInfo zone)
    {
        var at = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        if (zone == TimeZoneInfo.Utc) return at.ToString("MMM d, h:mm tt", System.Globalization.CultureInfo.InvariantCulture) + " UTC";
        var local = TimeZoneInfo.ConvertTimeFromUtc(at, zone);
        var offset = zone.GetUtcOffset(at);
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        return local.ToString("MMM d, h:mm tt", System.Globalization.CultureInfo.InvariantCulture)
            + $" (UTC{sign}{offset.Duration():h\\:mm})";
    }

    private static string Minutes(TimeSpan span) =>
        span.TotalMinutes < 90 ? $"{Math.Max(1, (int)Math.Round(span.TotalMinutes))} min"
        : span.TotalHours < 48 ? $"{span.TotalHours:0.#} hours" : $"{span.TotalDays:0.#} days";

    private static string? Cut(string? value, int max) =>
        value is not null && value.Length > max ? value[..max] : value;
}
