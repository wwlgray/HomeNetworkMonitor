using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomeNetworkMonitor.Core;

/// <summary>
/// The snapshot contract: what the home collector pushes and what the website shows.
///
/// A snapshot is a self-contained picture of the network at one moment - the counters, the device
/// list, the router's state - signed by the collector so the website can prove where it came from
/// before it renders anything. The website is display-only: it stores snapshots and serves them,
/// it never queries the home network.
///
/// Phase 1 defines the shape and the signing. Phase 2 wires the collector to push and the site to
/// accept; until then nothing here is sent anywhere.
/// </summary>
public sealed record Snapshot
{
    /// <summary>Contract version. Bump it when the shape changes in a way a reader must handle.</summary>
    public const int Version = 1;

    /// <summary>UTC instant the picture was taken at.</summary>
    [JsonPropertyName("taken_at")]
    public required DateTimeOffset TakenAt { get; init; }

    /// <summary>How long the window behind the numbers covers, in seconds.</summary>
    [JsonPropertyName("window_seconds")]
    public required int WindowSeconds { get; init; }

    /// <summary>Which router backend produced this, e.g. "peplink", "unifi", "none".</summary>
    [JsonPropertyName("router")]
    public required string Router { get; init; }

    public required SnapshotTotals Totals { get; init; }

    public required IReadOnlyList<SnapshotDevice> Devices { get; init; }

    public required SnapshotRouter Router_ { get; init; }

    /// <summary>
    /// Serialises to the exact JSON the signature covers. The property order and the camel/snake
    /// naming below are part of the contract: changing them invalidates existing signatures.
    /// </summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false,
    };

    public byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(this, Json);
}

/// <summary>The headline numbers. Every counter is for the snapshot's window unless it says otherwise.</summary>
public sealed record SnapshotTotals
{
    [JsonPropertyName("up_bytes")]
    public required long UpBytes { get; init; }

    [JsonPropertyName("down_bytes")]
    public required long DownBytes { get; init; }

    [JsonPropertyName("flows")]
    public required long Flows { get; init; }

    [JsonPropertyName("devices")]
    public required int Devices { get; init; }

    [JsonPropertyName("remotes")]
    public required int Remotes { get; init; }

    [JsonPropertyName("blocked")]
    public required int Blocked { get; init; }
}

/// <summary>One LAN device. <see cref="Name"/> may be null: an unnamed device shows its bare IP.</summary>
public sealed record SnapshotDevice
{
    [JsonPropertyName("ip")]
    public required string Ip { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("up_bytes")]
    public required long UpBytes { get; init; }

    [JsonPropertyName("down_bytes")]
    public required long DownBytes { get; init; }

    [JsonPropertyName("flows")]
    public required long Flows { get; init; }

    [JsonPropertyName("remotes")]
    public required int Remotes { get; init; }
}

/// <summary>What the router itself reported. Everything here is optional: a router that cannot
/// answer something simply leaves it out, and the page shows nothing rather than a guess.</summary>
public sealed record SnapshotRouter
{
    [JsonPropertyName("ok")]
    public required bool Ok { get; init; }

    [JsonPropertyName("error")]
    public string? Error { get; init; }

    [JsonPropertyName("wan")]
    public IReadOnlyList<SnapshotWan> Wan { get; init; } = [];

    [JsonPropertyName("down_kbps")]
    public double DownKbps { get; init; }

    [JsonPropertyName("up_kbps")]
    public double UpKbps { get; init; }
}

public sealed record SnapshotWan
{
    [JsonPropertyName("id")]
    public required int Id { get; init; }

    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("status")]
    public string? Status { get; init; }

    [JsonPropertyName("led")]
    public string? Led { get; init; }

    [JsonPropertyName("ip")]
    public string? Ip { get; init; }

    /// <summary>This WAN's live rate in kbps, from the router's interface counters. Zero when the
    /// router gives no per-WAN rate; the page then shows a dash.</summary>
    [JsonPropertyName("down_kbps")]
    public double DownKbps { get; init; }

    [JsonPropertyName("up_kbps")]
    public double UpKbps { get; init; }
    /// <summary>The connection type the router reports ("ethernet", "cellular"...).</summary>
    [JsonPropertyName("type")]
    public string? Type { get; init; }

    /// <summary>How long the WAN has been up, in seconds, when the router says.</summary>
    [JsonPropertyName("uptime")]
    public long? Uptime { get; init; }
}