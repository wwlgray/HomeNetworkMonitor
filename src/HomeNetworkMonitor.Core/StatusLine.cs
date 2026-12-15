using System.Text.Json.Serialization;

namespace HomeNetworkMonitor.Core;

/// <summary>
/// The status line at the top of every page: the open issues, the worst first, and when home last
/// reported. Home serves it from /api/status, the website from /network/api/status; the shared
/// front end (js/status.js) reads both the same way. Names only - never a LAN address or a MAC.
/// </summary>
public sealed record StatusLine
{
    [JsonPropertyName("issues")] public IReadOnlyList<StatusIssue> Issues { get; init; } = [];

    /// <summary>When home last reported (unix seconds): at home, the router's last good poll; on
    /// the website, the last verified push. Null when it never has.</summary>
    [JsonPropertyName("last_report")] public long? LastReport { get; init; }

    /// <summary>What <see cref="LastReport"/> measures, in words ("last push", "router poll").</summary>
    [JsonPropertyName("last_report_label")] public string? LastReportLabel { get; init; }

    /// <summary>When this answer was made (unix seconds), so "ago" is measured on one clock.</summary>
    [JsonPropertyName("now")] public long Now { get; init; }
}

public sealed record StatusIssue
{
    [JsonPropertyName("key")] public required string Key { get; init; }
    [JsonPropertyName("rule")] public string? Rule { get; init; }
    /// <summary>"critical", "warning" or "info".</summary>
    [JsonPropertyName("severity")] public required string Severity { get; init; }
    [JsonPropertyName("title")] public required string Title { get; init; }
    [JsonPropertyName("detail")] public string? Detail { get; init; }
    /// <summary>Since when (unix seconds).</summary>
    [JsonPropertyName("since")] public long Since { get; init; }
}
