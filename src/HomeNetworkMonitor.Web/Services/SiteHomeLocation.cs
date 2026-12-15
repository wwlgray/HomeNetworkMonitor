using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Web.Data;
using Microsoft.EntityFrameworkCore;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>
/// The hosted map's home point. Home sends its location with every snapshot; that one wins, and
/// the site's own "Home location" setting is only used (and only editable) while home has not sent
/// one. Kept in SiteSetting: the pushed value under its own name, never shown on a public page and
/// never logged.
/// </summary>
public static class SiteHomeLocation
{
    /// <summary>The value home pushed, as "lat, lon". Not a Settings definition: the tab shows it read-only.</summary>
    public const string PushedKey = "home_location_from_home";

    /// <summary>The location the dashboard uses: home's, else the site's own setting, else null.</summary>
    public static async Task<(HomeLocation? Location, bool FromHome)> EffectiveAsync(HnmDbContext db, CancellationToken ct = default)
    {
        var rows = await db.SiteSettings.AsNoTracking()
            .Where(s => s.Name == PushedKey || s.Name == SiteSettings.HomeLocationKey)
            .ToDictionaryAsync(s => s.Name, s => s.Value, ct);
        if (rows.TryGetValue(PushedKey, out var pushed) && HomeLocation.TryParse(pushed, out _) is { } fromHome) return (fromHome, true);
        if (rows.TryGetValue(SiteSettings.HomeLocationKey, out var own) && HomeLocation.TryParse(own, out _) is { } fromSite) return (fromSite, false);
        return (null, false);
    }

    /// <summary>
    /// Takes a snapshot's location: stores it when it changed, removes the stored one when home no
    /// longer sends one (unset at home). Writes nothing when nothing changed - this runs every push.
    /// The values are checked again here: a pushed pair out of range is ignored.
    /// </summary>
    public static async Task ApplyPushedAsync(HnmDbContext db, HomeLocation? pushed, DateTime nowUtc, CancellationToken ct = default)
    {
        var clean = pushed is null ? null : HomeLocation.Validate(pushed.Lat, pushed.Lon, out _);
        var row = await db.SiteSettings.FirstOrDefaultAsync(s => s.Name == PushedKey, ct);
        var value = clean?.ToString();
        if (value is null)
        {
            if (row is null) return;
            db.SiteSettings.Remove(row);
        }
        else if (row is null)
        {
            db.SiteSettings.Add(new SiteSetting { Name = PushedKey, Value = value, Mod_Date = nowUtc });
        }
        else if (row.Value != value)
        {
            row.Value = value;
            row.Mod_Date = nowUtc;
        }
        else return;
        await db.SaveChangesAsync(ct);
    }
}
