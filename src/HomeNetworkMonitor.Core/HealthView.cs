using System.Text.Json.Serialization;

namespace HomeNetworkMonitor.Core;

/// <summary>
/// The Health tab: the key machines, the Tailscale devices, and each WAN's state, data use and
/// failover timeline. Home serves it from /api/checks and pushes the same shape to the website
/// (<see cref="PushKinds.Health"/>), which serves it from /network/api/checks. Names only - a key
/// machine goes by the name given it in Settings, never its host or address; a Tailscale device by
/// its machine name, never its Tailscale address; a WAN by its name.
/// </summary>
public sealed record HealthView
{
    /// <summary>When home made this (unix seconds).</summary>
    [JsonPropertyName("t")] public long T { get; init; }

    [JsonPropertyName("machines")] public IReadOnlyList<MachineHealth> Machines { get; init; } = [];

    [JsonPropertyName("tailscale")] public TailscaleHealth? Tailscale { get; init; }

    [JsonPropertyName("wans")] public IReadOnlyList<WanHealthView> Wans { get; init; } = [];

    /// <summary>WAN state changes, newest first: the failover timeline (the last 7 days).</summary>
    [JsonPropertyName("wan_events")] public IReadOnlyList<WanEventView> WanEvents { get; init; } = [];

    /// <summary>Where the data-use figures come from: "snmp" (the router's interface counters),
    /// "rates" (the demo's generated rates), or null when nothing measures them.</summary>
    [JsonPropertyName("usage_source")] public string? UsageSource { get; init; }

    /// <summary>The warning level for data use, percent of the cap.</summary>
    [JsonPropertyName("cap_warn_percent")] public int CapWarnPercent { get; init; }

    /// <summary>The day of the month the data allowance starts again (1-28).</summary>
    [JsonPropertyName("cap_reset_day")] public int CapResetDay { get; init; }
}

/// <summary>One key machine: up or down now, how fast it answered, and its uptime.</summary>
public sealed record MachineHealth
{
    [JsonPropertyName("name")] public required string Name { get; init; }

    /// <summary>"ping" or "tcp".</summary>
    [JsonPropertyName("method")] public string? Method { get; init; }

    /// <summary>Null until the first check.</summary>
    [JsonPropertyName("up")] public bool? Up { get; init; }

    [JsonPropertyName("rtt_ms")] public double? RttMs { get; init; }

    /// <summary>When it was last checked (unix seconds).</summary>
    [JsonPropertyName("checked")] public long? Checked { get; init; }

    /// <summary>Since when it has been in its current state (unix seconds), as far back as the
    /// checks go.</summary>
    [JsonPropertyName("since")] public long? Since { get; init; }

    /// <summary>Percent of checks answered, over 24 hours and 7 days. Null with no checks.</summary>
    [JsonPropertyName("uptime_24h")] public double? Uptime24h { get; init; }

    [JsonPropertyName("uptime_7d")] public double? Uptime7d { get; init; }

    /// <summary>The last 24 hours in 48 half-hour slots, oldest first: the fraction of checks
    /// answered in each, or null where there were none.</summary>
    [JsonPropertyName("strip")] public IReadOnlyList<double?> Strip { get; init; } = [];
}

public sealed record TailscaleHealth
{
    /// <summary>False when `tailscale status` could not be read; <see cref="Error"/> says why.</summary>
    [JsonPropertyName("ok")] public bool Ok { get; init; }

    [JsonPropertyName("error")] public string? Error { get; init; }

    /// <summary>When it was last read (unix seconds).</summary>
    [JsonPropertyName("checked")] public long? Checked { get; init; }

    [JsonPropertyName("online")] public int Online { get; init; }

    [JsonPropertyName("total")] public int Total { get; init; }

    /// <summary>The devices on the tailnet, this one included, online first, then by name.</summary>
    [JsonPropertyName("peers")] public IReadOnlyList<TailscalePeerView> Peers { get; init; } = [];
}

public sealed record TailscalePeerView
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("online")] public bool Online { get; init; }

    /// <summary>True for the machine home runs on.</summary>
    [JsonPropertyName("self")] public bool Self { get; init; }

    /// <summary>When an offline device was last seen (unix seconds), when Tailscale knows.</summary>
    [JsonPropertyName("last_seen")] public long? LastSeen { get; init; }
}

public sealed record WanHealthView
{
    [JsonPropertyName("id")] public required int Id { get; init; }
    [JsonPropertyName("name")] public required string Name { get; init; }

    /// <summary>"up", "standby", "down" or "disabled".</summary>
    [JsonPropertyName("state")] public required string State { get; init; }

    /// <summary>The router's own words for it, e.g. "Connected".</summary>
    [JsonPropertyName("status")] public string? Status { get; init; }

    /// <summary>Since when it has been in <see cref="State"/> (unix seconds), as far back as the
    /// timeline goes.</summary>
    [JsonPropertyName("since")] public long? Since { get; init; }

    /// <summary>The router's health-check latency and loss. Null until a source reports them.</summary>
    [JsonPropertyName("latency_ms")] public double? LatencyMs { get; init; }

    [JsonPropertyName("loss_percent")] public double? LossPercent { get; init; }

    [JsonPropertyName("today_down_bytes")] public long TodayDownBytes { get; init; }
    [JsonPropertyName("today_up_bytes")] public long TodayUpBytes { get; init; }
    [JsonPropertyName("period_down_bytes")] public long PeriodDownBytes { get; init; }
    [JsonPropertyName("period_up_bytes")] public long PeriodUpBytes { get; init; }

    /// <summary>The first day of the current allowance period (yyyy-MM-dd, home's local date).</summary>
    [JsonPropertyName("period_start")] public string? PeriodStart { get; init; }

    /// <summary>The monthly cap in gigabytes (10^9 bytes), from Settings. Null: no cap.</summary>
    [JsonPropertyName("cap_gb")] public double? CapGb { get; init; }

    /// <summary>This period's use (both directions) as a percent of the cap. Null: no cap.</summary>
    [JsonPropertyName("cap_used_percent")] public double? CapUsedPercent { get; init; }
}

public sealed record WanEventView
{
    [JsonPropertyName("t")] public required long T { get; init; }
    [JsonPropertyName("wan")] public required int Wan { get; init; }
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("from")] public string? From { get; init; }
    [JsonPropertyName("to")] public required string To { get; init; }
    [JsonPropertyName("detail")] public string? Detail { get; init; }
}
