using System.Text;
using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Service;

/// <summary>
/// The dashboard front end's runtime config. The front end lives in the
/// <c>HomeNetworkMonitor.Dashboard</c> RCL and is shared with the website, so it cannot hard-code
/// where its endpoints live or who may use the eye button - that is the host's call. The host
/// writes the answer into <c>_dashboard.js</c> next to the static assets, before anything can
/// request the page.
///
/// Everything written here is public: no IPs, no MACs, no credentials, no keys.
/// </summary>
internal static class DashboardConfig
{
    /// <summary>The file the front end loads first. Written next to the static assets at start-up.</summary>
    public const string FileName = "_dashboard.js";

    /// <summary>
    /// Writes the config for the local service: the API endpoints at the root, the assets at the
    /// root, the demo's invented home coordinates, and the eye button on - the service's own
    /// pages sit behind its admin login, so whoever is looking at the dashboard is the admin.
    /// </summary>
    public static string ForLocalService() =>
        $$"""
        /* Written by the service at start-up. The dashboard front end reads its settings from
           here. Everything in this file is public: no IPs, no MACs, no credentials. */
        window.HNM = window.HNM || {};
        window.HNM.api = "";
        window.HNM.static = "";
        window.HNM.home = { lat: {{DemoData.Home.Lat.ToString(System.Globalization.CultureInfo.InvariantCulture)}}, lon: {{DemoData.Home.Lon.ToString(System.Globalization.CultureInfo.InvariantCulture)}} };
        window.HNM.admin = true;
        window.HNM.history = false;

        """;

    /// <summary>
    /// Fills the dashboard shell's placeholders: the title (HTML-encoded), the static prefix, and
    /// the default theme for browsers that have not picked one. A theme value that is not one of
    /// the known ids is replaced by the safe default, so a stray setting cannot inject markup.
    /// </summary>
    public static string PatchShell(string html, string? title, string? theme, string? autoDark, string? autoLight)
    {
        static string Pick(string? value, IEnumerable<string> allowed, string fallback) =>
            value is not null && allowed.Contains(value) ? value : fallback;
        var safeTitle = string.IsNullOrWhiteSpace(title) ? "Home Network Monitor" : System.Net.WebUtility.HtmlEncode(title);
        return html
            .Replace("{{TITLE}}", safeTitle)
            .Replace("{{THEME}}", Pick(theme, ["auto", .. SettingsStore.DarkThemes, .. SettingsStore.LightThemes], "default"))
            .Replace("{{THEME_DARK}}", Pick(autoDark, SettingsStore.DarkThemes, "default"))
            .Replace("{{THEME_LIGHT}}", Pick(autoLight, SettingsStore.LightThemes, "daylight"))
            .Replace("__STATIC__", "/_content/HomeNetworkMonitor.Dashboard");
    }

    /// <summary>Writes <see cref="FileName"/> next to the static assets. Returns the path written.</summary>
    public static string Write(string wwwrootDirectory)
    {
        Directory.CreateDirectory(wwwrootDirectory);
        var path = Path.Combine(wwwrootDirectory, FileName);
        File.WriteAllText(path, ForLocalService(), new UTF8Encoding(false));
        return path;
    }
}
