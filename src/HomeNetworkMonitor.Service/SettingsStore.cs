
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
    public const string TitleKey = "title";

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
        new(TitleKey, "Page title", SettingKind.Text, "Display",
            "Shown in the browser tab and on the login page.", Default: "Home Network Monitor"),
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

public enum SettingKind { Text, Secret, Bool, Choice }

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