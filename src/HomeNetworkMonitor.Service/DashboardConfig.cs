using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Service;

/// <summary>
/// The dashboard front end's runtime config. The front end lives in the
/// <c>HomeNetworkMonitor.Dashboard</c> RCL and is shared with the website, so it cannot hard-code
/// where its endpoints live or who may use the eye button - that is the host's call. The service
/// serves its answer from <see cref="Path"/>, and the shell it hands out loads that instead of the
/// library's own default _dashboard.js. (It used to write the file into the program folder, where
/// nothing served it: the page ran on the library's defaults - no eye button, no asset prefix.)
///
/// Everything written here is public: no IPs, no MACs, no credentials, no keys.
/// </summary>
internal static class DashboardConfig
{
    /// <summary>Where the service serves the config. Same origin, so the CSP (script-src
    /// 'self') allows it.</summary>
    public const string Path = "/_hnm/dashboard-config.js";

    /// <summary>The library's static prefix on this service.</summary>
    public const string StaticPrefix = "/_content/HomeNetworkMonitor.Dashboard";

    /// <summary>
    /// The config for the local service: the API endpoints at the root, the library's assets under
    /// their prefix, the demo's invented home coordinates, the eye button on and device editing on
    /// - the service's own pages sit behind its admin login, so whoever is looking is the admin.
    /// </summary>
    /// <summary>Home's location from Settings, or null when unset (or unreadable).</summary>
    public static HomeNetworkMonitor.Core.HomeLocation? HomeOf(HomeNetworkMonitor.Database.Store store) =>
        HomeNetworkMonitor.Core.HomeLocation.TryParse(store.GetSetting(SettingsStore.HomeLocationKey), out _);

    /// <summary>The runtime config, with the map's home point: the one in Settings, or the demo's
    /// default spot when none is set (the map behaves as it always did).</summary>
    public static string ForLocalService(HomeNetworkMonitor.Database.Store? store = null) => ForLocalService(store is null ? null : HomeOf(store));

    public static string ForLocalService(HomeNetworkMonitor.Core.HomeLocation? home) =>
        $$"""
        /* Served by the service. The dashboard front end reads its settings from here.
           Everything in this file is public: no IPs, no MACs, no credentials. */
        window.HNM = window.HNM || {};
        window.HNM.api = "";
        window.HNM.static = "{{StaticPrefix}}";
        window.HNM.edit = true;
        window.HNM.home = { lat: {{(home?.Lat ?? DemoData.Home.Lat).ToString(System.Globalization.CultureInfo.InvariantCulture)}}, lon: {{(home?.Lon ?? DemoData.Home.Lon).ToString(System.Globalization.CultureInfo.InvariantCulture)}} };
        window.HNM.admin = true;
        window.HNM.history = false;

        """;

    /// <summary>
    /// Fills the dashboard shell's placeholders: the title (HTML-encoded), the static prefix, and
    /// the default theme for browsers that have not picked one. A theme value that is not one of
    /// the known ids is replaced by the safe default, so a stray setting cannot inject markup.
    /// </summary>
    /// <summary>The build this service runs (the commit in its informational version, else the
    /// assembly's build id): the ?v= on every script and stylesheet URL the shell carries.</summary>
    public static readonly string AssetVersion = ((Func<string>)(() =>
    {
        var info = typeof(DashboardConfig).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion;
        var plus = info?.IndexOf('+') ?? -1;
        if (plus >= 0 && info!.Length > plus + 1) { var sha = info[(plus + 1)..]; return sha.Length > 12 ? sha[..12] : sha; }
        return typeof(DashboardConfig).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..12];
    }))();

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
            // Every script and stylesheet URL carries the build, so a cached copy of an older
            // file is never used with a newer page.
            .Replace("{{V}}", AssetVersion)
            // This service's own config, not the library's default copy.
            .Replace("__STATIC__/_dashboard.js", Path)
            .Replace("__STATIC__", StaticPrefix);
    }
}
