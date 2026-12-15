using System.Globalization;
using HomeNetworkMonitor.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>What kind of field a setting is in the Settings tab.</summary>
public enum SiteSettingKind { Text, Number, Bool, Choice }

/// <summary>One setting the admin can change in the Settings tab.</summary>
public sealed record SiteSettingDefinition(
    string Key, string Label, string Group, SiteSettingKind Kind, string Default, string Help,
    int Min = 0, int Max = 0, IReadOnlyList<string>? Choices = null);

/// <summary>A setting's current value, as the Settings tab shows it.</summary>
public sealed record SiteSettingView(SiteSettingDefinition Definition, string Value, bool FromDefault);

/// <summary>A value the Settings tab sent that cannot be saved. The message is shown as-is.</summary>
public sealed class SiteSettingException(string message) : Exception(message);

/// <summary>
/// The site's settings: name/value rows in SiteSetting, each with a definition here that says its
/// group, kind, default and limits. Secrets never live here - the mail password and the database
/// connection come from the environment - so every value is safe to show the admin. A value that
/// fails validation is refused with a message, and nothing is written.
/// </summary>
public sealed class SiteSettings(HnmDbContext db, TimeProvider clock)
{
    public const string TitleKey = "site_title";
    public const string RetentionDaysKey = "retention_days";
    public const string AlertEmailKey = "alert_email";
    public const string AlertFromNameKey = "alert_from_name";
    public const string TimeZoneKey = "time_zone";
    public const string HomeLocationKey = "home_location";
    public const string SilentMinutesKey = "alert_silent_minutes";
    public const string PerKeyGapMinutesKey = "alert_repeat_minutes";
    public const string MaxEmailsPerHourKey = "alert_max_emails_per_hour";

    public const string GeneralGroup = "General";
    public const string AlertsGroup = "Alerts";

    public static readonly IReadOnlyList<SiteSettingDefinition> Definitions =
    [
        new(TitleKey, "Site name", GeneralGroup, SiteSettingKind.Text, "Home Network Monitor",
            "Shown at the top of the dashboard and in alert emails.", Max: 60),
        new(RetentionDaysKey, "Keep history for (days)", GeneralGroup, SiteSettingKind.Number, "30",
            "Snapshots, five-minute totals, events, radio readings and device addresses older than this are deleted once a day. The alert history is kept a year.",
            Min: 7, Max: 365),
        new(TimeZoneKey, "Time zone", GeneralGroup, SiteSettingKind.Text, "UTC",
            "For times in alert emails. A time zone name such as America/New_York or Europe/London.", Max: 64),
        new(HomeLocationKey, "Home location", GeneralGroup, SiteSettingKind.Text, "",
            "Latitude and longitude for the map's home point, e.g. 39.10, -94.58. Only used until home sends its own " +
            "(home's Settings → Display → Home location); after that, home's wins. Never shown on a public page.", Max: 60),
        new(AlertEmailKey, "Send alerts to", AlertsGroup, SiteSettingKind.Text, "",
            "The address alert emails go to. Empty turns alert email off; the alert history still records every alert. Mail goes out through the server set in the environment (Email__Smtp__*).",
            Max: 254),
        new(AlertFromNameKey, "Alert email sender name", AlertsGroup, SiteSettingKind.Text, "Home Network Monitor",
            "The name alert emails come from.", Max: 80),
        new(SilentMinutesKey, "Home has gone quiet after (minutes)", AlertsGroup, SiteSettingKind.Number, "5",
            "How long without a push from home before the site raises \"Home has gone quiet\".", Min: 2, Max: 120),
        new(PerKeyGapMinutesKey, "Mail the same alert at most every (minutes)", AlertsGroup, SiteSettingKind.Number, "30",
            "A flapping alert is mailed once in this time; the rest go to the history only.", Min: 5, Max: 1440),
        new(MaxEmailsPerHourKey, "Most alert emails an hour", AlertsGroup, SiteSettingKind.Number, "12",
            "Past this, alerts are recorded but not mailed until the hour is up.", Min: 1, Max: 120),
    ];

    public static SiteSettingDefinition? Find(string key) => Definitions.FirstOrDefault(d => d.Key == key);

    /// <summary>Every setting with its current value, in definition order.</summary>
    public async Task<IReadOnlyList<SiteSettingView>> ViewAsync(CancellationToken ct = default)
    {
        var stored = await db.SiteSettings.AsNoTracking().ToDictionaryAsync(s => s.Name, s => s.Value, ct);
        return [.. Definitions.Select(d => stored.TryGetValue(d.Key, out var v) && v is not null
            ? new SiteSettingView(d, v, false)
            : new SiteSettingView(d, d.Default, true))];
    }

    /// <summary>One setting's value, or its default.</summary>
    public async Task<string> GetAsync(string key, CancellationToken ct = default)
    {
        var definition = Find(key) ?? throw new ArgumentException($"Unknown setting '{key}'.", nameof(key));
        var value = await db.SiteSettings.AsNoTracking().Where(s => s.Name == key).Select(s => s.Value).FirstOrDefaultAsync(ct);
        return value ?? definition.Default;
    }

    public async Task<int> GetIntAsync(string key, CancellationToken ct = default)
    {
        var definition = Find(key)!;
        return int.TryParse(await GetAsync(key, ct), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            ? Math.Clamp(n, definition.Min, definition.Max)
            : int.Parse(definition.Default, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Saves the values given (key to raw text). Every value is checked first; if any fails, none
    /// is written and the messages come back. Unknown keys are refused too, so a typo cannot
    /// silently do nothing.
    /// </summary>
    public async Task<IReadOnlyList<string>> SaveAsync(IReadOnlyDictionary<string, string?> values, CancellationToken ct = default)
    {
        var problems = new List<string>();
        var clean = new Dictionary<string, string>();
        foreach (var (key, raw) in values)
        {
            var definition = Find(key);
            if (definition is null) { problems.Add($"Unknown setting '{key}'."); continue; }
            try { clean[key] = Validate(definition, raw); }
            catch (SiteSettingException ex) { problems.Add(ex.Message); }
        }
        if (problems.Count > 0) return problems;

        var now = clock.GetUtcNow().UtcDateTime;
        var keys = clean.Keys.ToList();
        var rows = await db.SiteSettings.Where(s => keys.Contains(s.Name)).ToListAsync(ct);
        foreach (var (key, value) in clean)
        {
            var row = rows.FirstOrDefault(r => r.Name == key);
            if (row is null) db.SiteSettings.Add(new SiteSetting { Name = key, Value = value, Mod_Date = now });
            else { row.Value = value; row.Mod_Date = now; }
        }
        await db.SaveChangesAsync(ct);
        return [];
    }

    /// <summary>The value as it will be stored, or a <see cref="SiteSettingException"/> saying why not.</summary>
    public static string Validate(SiteSettingDefinition d, string? raw)
    {
        var value = (raw ?? "").Trim();
        switch (d.Kind)
        {
            case SiteSettingKind.Number:
                if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < d.Min || n > d.Max)
                    throw new SiteSettingException($"{d.Label}: a whole number from {d.Min} to {d.Max}.");
                return n.ToString(CultureInfo.InvariantCulture);
            case SiteSettingKind.Bool:
                return value is "1" or "true" or "on" ? "1" : "0";
            case SiteSettingKind.Choice:
                if (d.Choices is null || !d.Choices.Contains(value))
                    throw new SiteSettingException($"{d.Label}: pick one of the choices.");
                return value;
        }
        if (d.Max > 0 && value.Length > d.Max) throw new SiteSettingException($"{d.Label}: at most {d.Max} characters.");
        if (value.Any(char.IsControl)) throw new SiteSettingException($"{d.Label}: no line breaks or control characters.");
        if (d.Key == AlertEmailKey && value.Length > 0 && !LooksLikeEmail(value))
            throw new SiteSettingException($"{d.Label}: that is not an email address.");
        if (d.Key == TimeZoneKey && ZoneOrNull(value) is null)
            throw new SiteSettingException($"{d.Label}: '{value}' is not a time zone this server knows (try America/New_York).");
        if (d.Key == TitleKey && value.Length == 0) return d.Default;
        if (d.Key == HomeLocationKey && value.Length > 0)
            return (HomeNetworkMonitor.Core.HomeLocation.TryParse(value, out var problem) ?? throw new SiteSettingException($"{d.Label}: {problem}")).ToString();
        return value;
    }

    /// <summary>The time zone by name, or null when this server does not know it.</summary>
    public static TimeZoneInfo? ZoneOrNull(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(name.Trim()); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { return null; }
    }

    private static bool LooksLikeEmail(string value) =>
        System.Net.Mail.MailAddress.TryCreate(value, out var address) && address.Address == value && value.Contains('.', StringComparison.Ordinal);
}
