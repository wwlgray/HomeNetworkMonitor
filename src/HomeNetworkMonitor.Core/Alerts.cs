using System.Text.Json.Serialization;

namespace HomeNetworkMonitor.Core;

/// <summary>
/// The alert rules home raises, with what each watches. Home decides; the website mails what home
/// raised and can ask home to turn a rule off or snooze it (<see cref="PushResponse.AlertRuleChanges"/>).
/// </summary>
public static class AlertRules
{
    public const string Wan = "wan";
    public const string Router = "router";
    public const string Radio = "radio";
    public const string Machine = "machine";
    public const string Tailscale = "tailscale";
    public const string NewDevice = "new-device";
    public const string Upload = "upload";
    public const string DataCap = "data-cap";

    public sealed record Rule(string Key, string Label, string Description);

    public static IReadOnlyList<Rule> All { get; } =
    [
        new(Wan, "WAN down or failover", "A WAN goes down, and which one is carrying the traffic instead."),
        new(Router, "Router not answering", "The router stops answering home's polls for a minute."),
        new(Radio, "Radio link", "A radio not answering, its link weak, or its port at 100 Mbps."),
        new(Machine, "Key machine down", "A key machine misses two checks in a row."),
        new(Tailscale, "Tailscale device offline", "A watched Tailscale device is offline for five minutes."),
        new(NewDevice, "New device", "A device the network has never seen, and nobody has named."),
        new(Upload, "Unusual upload", "A device sending far more than it usually does, for ten minutes."),
        new(DataCap, "Data cap", "A WAN reaches its warning level, or its cap."),
    ];

    public static bool IsRule(string? key) => All.Any(r => r.Key == key);

    /// <summary>The longest snooze the site may ask for.</summary>
    public const int MaxSnoozeMinutes = 7 * 24 * 60;
}

/// <summary>Home's alerts for the website: every open alert and those cleared lately, and the rules'
/// state. <see cref="Complete"/> means the open list is all of them, so an alert the site holds
/// open that is not in it has cleared at home.</summary>
public sealed record AlertsPush
{
    [JsonPropertyName("alerts")] public IReadOnlyList<AlertItem> Alerts { get; init; } = [];
    [JsonPropertyName("rules")] public IReadOnlyList<AlertRuleState> Rules { get; init; } = [];
    [JsonPropertyName("complete")] public bool Complete { get; init; }
}

/// <summary>One alert. Names only - never a LAN address or a MAC.</summary>
public sealed record AlertItem
{
    /// <summary>Home's id for this raise (a new one each time the same thing goes wrong again).</summary>
    [JsonPropertyName("id")] public required string Id { get; init; }

    /// <summary>What is wrong, e.g. "wan-down:1": the same problem keeps its key.</summary>
    [JsonPropertyName("key")] public required string Key { get; init; }

    [JsonPropertyName("rule")] public required string Rule { get; init; }

    /// <summary>"critical", "warning" or "info".</summary>
    [JsonPropertyName("severity")] public required string Severity { get; init; }

    [JsonPropertyName("title")] public required string Title { get; init; }
    [JsonPropertyName("detail")] public string? Detail { get; init; }

    /// <summary>Unix seconds.</summary>
    [JsonPropertyName("raised")] public long Raised { get; init; }
    [JsonPropertyName("cleared")] public long? Cleared { get; init; }
    [JsonPropertyName("clear_detail")] public string? ClearDetail { get; init; }
}

public sealed record AlertRuleState
{
    [JsonPropertyName("rule")] public required string Rule { get; init; }
    [JsonPropertyName("label")] public string? Label { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("enabled")] public bool Enabled { get; init; } = true;

    /// <summary>Unix seconds; null when not snoozed.</summary>
    [JsonPropertyName("snoozed_until")] public long? SnoozedUntil { get; init; }
}

/// <summary>A change to a rule asked for on the website: turn it on or off, snooze it for some
/// minutes (0 ends a snooze). Home applies it and its next alerts push shows the result.</summary>
public sealed record AlertRuleChange
{
    [JsonPropertyName("rule")] public required string Rule { get; init; }
    [JsonPropertyName("enabled")] public bool? Enabled { get; init; }
    [JsonPropertyName("snooze_minutes")] public int? SnoozeMinutes { get; init; }
}
