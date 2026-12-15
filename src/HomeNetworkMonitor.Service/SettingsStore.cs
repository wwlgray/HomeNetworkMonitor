
namespace HomeNetworkMonitor.Service;

/// <summary>
/// The settings the service owns in phase 1, and the rules for showing them.
///
/// Two kinds of entry, and the difference is the whole point:
///   - a normal setting has a value the page may read back;
///   - a <see cref="SettingKind.Secret"/> is write-only. The page can set it and see that one is
///     set, but <see cref="View"/> never carries its value, so it cannot leak through the API,
///     a log line or a browser cache.
/// </summary>
public static class SettingsStore
{
    public const string RouterKey = "router";
    public const string RouterAddressKey = "router_address";
    public const string RouterUserKey = "router_user";
    public const string RouterPasswordKey = "router_password";
    public const string VerifyTlsKey = "verify_tls";
    public const string RouterSnmpCommunityKey = "router_snmp_community";
    public const string TitleKey = "title";
    public const string HomeLocationKey = "home_location";

    // Themes: what a browser that has not picked one is shown. Each browser's own pick is kept in
    // that browser and wins; these are only the starting point.
    // The radio link (two Ubiquiti radios). Off until a radio's host is set. The pins are each
    // radio's certificate fingerprint, written on first contact - not Definitions: the page has no
    // business editing them, only the "trust again" switch clears them.
    public const string RadioAHostKey = "radio_a_host";
    public const string RadioBHostKey = "radio_b_host";
    public const string RadioUserKey = "radio_user";
    public const string RadioPasswordKey = "radio_password";
    public const string RadioSnmpCommunityKey = "radio_snmp_community";
    public const string RadioRepinKey = "radio_repin";
    public static string RadioPinKey(string radio) => $"radio_{radio}_pin";

    public const string ThemeKey = "theme_default";
    public const string ThemeAutoDarkKey = "theme_auto_dark";
    public const string ThemeAutoLightKey = "theme_auto_light";

    /// <summary>The dashboard's themes, in the picker's order. themes.css holds their colours; a
    /// test keeps this list and that file in step.</summary>
    public static readonly string[] DarkThemes =
        ["default", "kuntry", "midnight", "graphite", "terminal", "amber-crt", "arctic", "nightshade",
         "ocean", "forest", "sunset", "desert", "high-contrast"];
    public static readonly string[] LightThemes = ["daylight", "paper"];

    // Ingest. Flow listening is off by default: production runs the container on 5514 and the
    // .NET service only takes a UDP port after the cutover (the runbook says when).
    public const string FlowListenKey = "flow_listen";
    public const string FlowPortKey = "flow_port";
    public const string SyslogListenKey = "syslog_listen";
    public const string SyslogPortKey = "syslog_port";

    // The website push (phase 3). Off until a site URL is set; the private key is generated on
    // first run and never leaves the service database. The site holds only the public key.
    public const string SiteUrlKey = "site_url";
    public const string SitePushKey = "site_push_key";
    public const string SitePublicKeyKey = "site_public_key";

    // The eye button's device key secret (see DeviceKeys in the service). A constant only: it is
    // deliberately NOT a Definition below - the settings page has no business knowing it exists,
    // and the API must never offer it.
    public const string DeviceKeySecretKey = DeviceKeys.SecretKey;

    public static IReadOnlyList<SettingDefinition> Definitions { get; } =
    [
        new(RouterKey, "Router type", SettingKind.Choice, "Router",
            "Which system runs your network. Nothing is polled until you pick one.",
            Choices: ["none", "peplink", "unifi"], Default: "none"),
        new(RouterAddressKey, "Router address", SettingKind.Text, "Router",
            "For example https://192.168.50.1", DependsOn: "peplink"),
        new(RouterUserKey, "Username", SettingKind.Text, "Router",
            "A read-only admin is enough.", DependsOn: "peplink"),
        new(RouterPasswordKey, "Password", SettingKind.Secret, "Router",
            "Stored, but never shown again once saved.", DependsOn: "peplink"),
        new(VerifyTlsKey, "Check the router's certificate", SettingKind.Bool, "Router",
            "Leave off for the router's self-signed certificate.", DependsOn: "peplink"),
        new(RouterSnmpCommunityKey, "SNMP community (read-only)", SettingKind.Secret, "Router",
            "Turns on the per-WAN rates. The router's API gives none, so they come from its " +
            "interface counters: enable SNMP v2c on the router, read-only, limited to this machine, " +
            "and enter its community here. Blank keeps what is stored.", DependsOn: "peplink"),
        new(FlowListenKey, "Listen for NetFlow", SettingKind.Bool, "Ingest",
            "Accept NetFlow v5 datagrams on the port below. Off until the cutover.",
            Default: "0"),
        // The port settings are plain text fields: their DependsOn would have to name a value
        // (the bool's "1"), and the test that checks DependsOn values are real choices would
        // rightly refuse it. The page shows them always; they do nothing while listening is off.
        new(FlowPortKey, "Flow port", SettingKind.Text, "Ingest",
            "The UDP port the router exports flows to. The Python collector used 2055.",
            Default: "2055"),
        new(SyslogListenKey, "Listen for syslog", SettingKind.Bool, "Ingest",
            "Accept syslog datagrams on the port below. Off until the cutover: the container owns 5514.",
            Default: "0"),
        new(SyslogPortKey, "Syslog port", SettingKind.Text, "Ingest",
            "The UDP port the router sends syslog to. The Python collector used 5514.",
            Default: "5514"),
        new(TitleKey, "Page title", SettingKind.Text, "Display",
            "Shown in the browser tab and on the login page.", Default: "Home Network Monitor"),
        new(HomeLocationKey, "Home location", SettingKind.Text, "Display",
            "Latitude and longitude of home, for the map: where traffic arcs start, where the globe turns to, " +
            "and the HOME marker. Paste a pair like 39.10, -94.58. A nearby point is enough. It is sent to your " +
            "website with each push (for its map) and is never shown on a public page. Empty: the map's default spot."),
        new(RadioAHostKey, "Radio A", SettingKind.Text, "Radio link",
            "The first radio's IP address or host name. Leave empty to turn the link tab off."),
        new(RadioBHostKey, "Radio B", SettingKind.Text, "Radio link",
            "The second radio's IP address or host name."),
        new(RadioUserKey, "Radio user", SettingKind.Text, "Radio link",
            "Optional: a read-only airOS user, the same on both radios. With it, status.cgi fills what SNMP " +
            "lacks (capacity, link score, the far end's port and uptime) once a minute, and stands in when SNMP fails."),
        new(RadioPasswordKey, "Radio password", SettingKind.Secret, "Radio link",
            "Stored, but never shown again once saved."),
        new(RadioSnmpCommunityKey, "Radio SNMP community", SettingKind.Secret, "Radio link",
            "The radios' own read-only v2c community (not the router's): the first source, read every 5 seconds " +
            "and every second while the Link tab is open. Blank keeps what is stored."),
        new(RadioRepinKey, "Trust the radios' certificates again", SettingKind.Bool, "Radio link",
            "Each radio's certificate is remembered on first contact and a different one is refused. " +
            "Turn this on and save after replacing a radio or resetting its certificate.", Default: "0"),
        new(ThemeKey, "Default theme", SettingKind.Choice, "Display",
            "What a browser that has not picked a theme sees. Each browser's own pick (the palette " +
            "button) is kept in that browser and wins. Auto follows the device's light or dark setting.",
            Choices: ["auto", .. DarkThemes, .. LightThemes], Default: "default"),
        new(ThemeAutoDarkKey, "Auto: dark theme", SettingKind.Choice, "Display",
            "The theme Auto uses when the device is in dark mode.", Choices: DarkThemes, Default: "default"),
        new(ThemeAutoLightKey, "Auto: light theme", SettingKind.Choice, "Display",
            "The theme Auto uses when the device is in light mode.", Choices: LightThemes, Default: "daylight"),
        new(HealthSettings.MachinesKey, "Key machines", SettingKind.Lines, "Health",
            "One per line: Name = host. These are the Health tab's key machines. Checked every 30 seconds by ping; write Name = host:port to " +
            "check that TCP port instead (Windows does not answer pings unless its firewall allows it). " +
            "Only the name leaves this machine; the host stays here."),
        new(HealthSettings.CapsKey, "Data caps", SettingKind.Lines, "Health",
            "One per line: WAN name or number = gigabytes per month, e.g. Starlink = 1000. A WAN with no " +
            "line has no cap. Data use needs the router's SNMP community (Router section)."),
        new(HealthSettings.CapWarnKey, "Data cap warning (%)", SettingKind.Text, "Health",
            "Warn when a WAN has used this much of its cap.", Default: "80"),
        new(HealthSettings.CapResetDayKey, "Data cap starts on day", SettingKind.Text, "Health",
            "The day of the month the allowance starts again (1 to 28).", Default: "1"),
        new(AlertEngine.TailscaleWatchKey, "Watched Tailscale devices", SettingKind.Lines, "Alerts",
            "One machine name per line, as the Health tab's Tailscale list shows it. An alert when one is offline " +
            "for five minutes. Leave empty to watch none. This does not add machines to the Health tab - key " +
            "machines go in Health, Key machines. Turn rules off or snooze them on the Alerts tab."),
        new(SiteUrlKey, "Website URL", SettingKind.Text, "Website",
            "Where this service pushes snapshots, e.g. https://example.com. " +
            "Pushing stays off until this is set.", DependsOn: "peplink"),
        new(SitePushKey, "Push private key", SettingKind.Secret, "Website",
            "Generated on first run and never leaves this service. The website holds only the " +
            "public key, so it holds no secret. Leave blank to keep what is stored.",
            DependsOn: "peplink"),
    ];

    public static SettingDefinition? Find(string key) =>
        Definitions.FirstOrDefault(d => d.Key == key);

    /// <summary>Validates and stores one value. Throws <see cref="SettingException"/> on a bad input,
    /// in which case nothing is written.</summary>
    public static string Clean(SettingDefinition definition, string? raw)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var value = (raw ?? "").Trim();
        switch (definition.Kind)
        {
            case SettingKind.Bool:
                return value.ToLowerInvariant() is "1" or "true" or "yes" or "on" ? "1" : "0";
            case SettingKind.Choice:
                var choices = definition.Choices ?? [];
                if (!choices.Contains(value))
                    throw new SettingException($"{definition.Label}: not one of {string.Join(", ", choices)}.");
                return value;
            case SettingKind.Text:
                if (value.Length > 300)
                    throw new SettingException($"{definition.Label}: too long.");
                if (definition.Key.EndsWith("_address", StringComparison.Ordinal) && value.Length > 0 &&
                    !value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                    !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    throw new SettingException($"{definition.Label}: must start with http:// or https://.");
                if (definition.Key.EndsWith("_port", StringComparison.Ordinal) && value.Length > 0 &&
                    (!int.TryParse(value, out var port) || port is < 1 or > 65535))
                    throw new SettingException($"{definition.Label}: must be a port number from 1 to 65535.");
                HealthSettings.Validate(definition.Key, value);
                if (definition.Key == HomeLocationKey && value.Length > 0)
                    return (HomeNetworkMonitor.Core.HomeLocation.TryParse(value, out var problem) ?? throw new SettingException($"{definition.Label}: {problem}")).ToString();
                return value;
            case SettingKind.Lines:
                value = string.Join("\n", value.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim())).Trim();
                if (value.Length > 4000)
                    throw new SettingException($"{definition.Label}: too long.");
                HealthSettings.Validate(definition.Key, value);
                return value;
            case SettingKind.Secret:
                // An empty secret means "leave what is stored alone", never "clear it". Clearing is
                // a deliberate act and the page says so.
                if (value.Length > 300)
                    throw new SettingException($"{definition.Label}: too long.");
                return value;
            default:
                throw new InvalidOperationException($"Unknown setting kind {definition.Kind}.");
        }
    }

    /// <summary>Applies one value. Returns false when a secret was sent blank: stored value kept.</summary>
    public static bool Apply(Database.Store store, SettingDefinition definition, string? raw)
    {
        var cleaned = Clean(definition, raw);
        if (definition.Kind == SettingKind.Secret && cleaned.Length == 0) return false;
        store.SetSetting(definition.Key, cleaned, isSecret: definition.Kind == SettingKind.Secret);
        return true;
    }

    /// <summary>
    /// The settings page's view. Secrets appear as <c>set: true/false</c> and carry no value -
    /// that is the guarantee, and the tests check it.
    /// </summary>
    public static IReadOnlyList<SettingView> View(Database.Store store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var values = store.AllSettings();
        return [.. Definitions.Select(d =>
        {
            var stored = values.TryGetValue(d.Key, out var v) ? v : null;
            var effective = stored ?? d.Default ?? "";
            return d.Kind == SettingKind.Secret
                ? new SettingView(d.Key, d.Label, d.Kind, d.Group, d.Help, d.DependsOn,
                    Value: null, Set: !string.IsNullOrEmpty(stored), FromDefault: false)
                : new SettingView(d.Key, d.Label, d.Kind, d.Group, d.Help, d.DependsOn,
                    Value: effective, Set: true, FromDefault: stored is null);
        })];
    }
}

public enum SettingKind { Text, Secret, Bool, Choice, Lines }

/// <summary>One setting, as the page and the API describe it.</summary>
public sealed record SettingDefinition(
    string Key, string Label, SettingKind Kind, string Group, string Help,
    string? DependsOn = null, IReadOnlyList<string>? Choices = null, string? Default = null);

/// <summary>One setting's current state. <see cref="Value"/> is null for a secret.</summary>
public sealed record SettingView(
    string Key, string Label, SettingKind Kind, string Group, string Help, string? DependsOn,
    string? Value, bool Set, bool FromDefault);

/// <summary>A refused value. The message is for the page, so it says what to fix.</summary>
public sealed class SettingException(string message) : Exception(message);