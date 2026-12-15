using System.Text.Json.Serialization;

namespace HomeNetworkMonitor.Core;

/// <summary>
/// One device, close up: what the device detail panel shows when a device is clicked. The home
/// service serves it from /api/device; the website serves the copy home pushed (the
/// <see cref="PushKinds.Device"/> kind) while someone has the panel open. One shape, so the
/// shared front end reads both the same way.
///
/// The hard rule it carries: no IP and no MAC. The device is named by its opaque device key (the
/// eye button reveals its address, one value per click), and every remote host by its opaque
/// remote key - company, place and port, never the address.
/// </summary>
public sealed record DeviceDetail
{
    /// <summary>The device's opaque per-install key (see <see cref="PushDevice.DeviceKey"/>).</summary>
    [JsonPropertyName("device_key")] public required string DeviceKey { get; init; }

    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("vendor")] public string? Vendor { get; init; }
    [JsonPropertyName("online")] public bool Online { get; init; }

    /// <summary>How it is connected, as the router says ("ethernet", "wireless").</summary>
    [JsonPropertyName("conn_type")] public string? ConnType { get; init; }

    /// <summary>Wireless signal in dBm, when the router reports one.</summary>
    [JsonPropertyName("signal")] public int? Signal { get; init; }

    /// <summary>When this picture was taken (unix seconds).</summary>
    [JsonPropertyName("t")] public required long T { get; init; }

    /// <summary>When the router last reported the device's speed (unix seconds); null when it is
    /// not on the router's client list.</summary>
    [JsonPropertyName("speed_t")] public long? SpeedT { get; init; }

    /// <summary>Receive and send right now, in kbps, from the router's per-client speeds.</summary>
    [JsonPropertyName("down_kbps")] public double DownKbps { get; init; }
    [JsonPropertyName("up_kbps")] public double UpKbps { get; init; }

    /// <summary>The last <see cref="DeviceDetailLimits.LiveSeconds"/> seconds, every router poll.</summary>
    [JsonPropertyName("live")] public IReadOnlyList<DeviceRatePoint> Live { get; init; } = [];

    /// <summary>The last hour in <see cref="DeviceDetailLimits.HourBucket"/>-second buckets.</summary>
    [JsonPropertyName("hour")] public IReadOnlyList<DeviceRatePoint> Hour { get; init; } = [];

    /// <summary>The last day in <see cref="DeviceDetailLimits.DayBucket"/>-second buckets.</summary>
    [JsonPropertyName("day")] public IReadOnlyList<DeviceRatePoint> Day { get; init; } = [];

    /// <summary>The device's connections over the last <see cref="ConnectionSeconds"/> seconds,
    /// from NetFlow, busiest first.</summary>
    [JsonPropertyName("connections")] public IReadOnlyList<DeviceConnection> Connections { get; init; } = [];

    [JsonPropertyName("connection_seconds")] public int ConnectionSeconds { get; init; } = DeviceDetailLimits.ConnectionSeconds;
}

/// <summary>One point of a device's speed chart, in kbps. Null where there is no reading (the
/// device was not on the router's list, or the service was not running).</summary>
public sealed record DeviceRatePoint(
    [property: JsonPropertyName("t")] long T,
    [property: JsonPropertyName("down_kbps")] double? DownKbps,
    [property: JsonPropertyName("up_kbps")] double? UpKbps);

/// <summary>One of the device's connections: the remote host by its opaque key, company and
/// place, the protocol and port, and the bytes each way. Never the address.</summary>
public sealed record DeviceConnection
{
    [JsonPropertyName("remote_key")] public required string RemoteKey { get; init; }
    [JsonPropertyName("org")] public string? Org { get; init; }
    [JsonPropertyName("cc")] public string? Cc { get; init; }
    [JsonPropertyName("city")] public string? City { get; init; }
    [JsonPropertyName("country_name")] public string? CountryName { get; init; }
    [JsonPropertyName("proto")] public int Proto { get; init; }
    [JsonPropertyName("proto_name")] public string? ProtoName { get; init; }
    [JsonPropertyName("rport")] public int Rport { get; init; }
    [JsonPropertyName("service")] public string? Service { get; init; }
    [JsonPropertyName("up_bytes")] public long UpBytes { get; init; }
    [JsonPropertyName("down_bytes")] public long DownBytes { get; init; }

    /// <summary>The newest minute this connection moved traffic in (unix seconds).</summary>
    [JsonPropertyName("last")] public long? Last { get; init; }
}

/// <summary>The device push: the detail of each device someone on the site is looking at.</summary>
public sealed record DevicePush
{
    [JsonPropertyName("devices")] public IReadOnlyList<DeviceDetail> Devices { get; init; } = [];
}

/// <summary>The numbers both ends agree on.</summary>
public static class DeviceDetailLimits
{
    /// <summary>How far back the Live chart reaches: five minutes of router polls.</summary>
    public const int LiveSeconds = 300;

    /// <summary>The 1-hour chart's bucket: a minute.</summary>
    public const int HourBucket = 60;

    /// <summary>The 24-hour chart's bucket: ten minutes.</summary>
    public const int DayBucket = 600;

    /// <summary>What "current connections" covers: the last five minutes of NetFlow.</summary>
    public const int ConnectionSeconds = 300;

    /// <summary>The most connections one detail lists.</summary>
    public const int MaxConnections = 30;

    /// <summary>The most devices the site may ask about at once, and one push carries.</summary>
    public const int MaxDevicesPerPush = 4;

    /// <summary>How often home pushes a watched device's detail. The router is polled every five
    /// seconds, so faster would only repeat the same reading.</summary>
    public const int PushSeconds = 5;

    /// <summary>True for a well-formed device key: 16 lowercase hex characters.</summary>
    public static bool IsDeviceKey(string? key) =>
        key is { Length: 16 } && key.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
