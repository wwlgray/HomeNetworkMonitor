using System.Text.Json;
using System.Text.Json.Serialization;

namespace HomeNetworkMonitor.Core;

/// <summary>
/// What the service sends the website, and what the website stores. The envelope (<c>PushEnvelope</c>)
/// carries the kind, the timestamp, the nonce and the signature; this file is the payload inside it.
///
/// Four kinds, one endpoint:
///   - <c>snapshot</c>: the picture of the network right now, every 30 seconds;
///   - <c>rollup</c>: five minutes of totals, every five minutes, so the site keeps a history
///     without keeping every snapshot;
///   - <c>events</c>: firewall and syslog lines as they happen;
///   - <c>addresses</c>: the device inventory's addresses - one row per device and IP - sent when
///     the inventory changes and otherwise at most every five minutes.
///
/// Plus <c>history</c>, which home uploads in answer to a request the site filed: the same rollup
/// shape covering a range older than the site's retention.
///
/// The hard rule every payload except <c>addresses</c> carries: NO MACs, and NO IPs except the
/// ones that are already public or already shown on the page. Devices are named, remote hosts are
/// companies and countries. <c>addresses</c> is the one deliberate exception: the design says home
/// sends the site everything a remote viewer needs, IP and MAC included, so the site can show an
/// address to an administrator on demand. It is a separate kind for exactly that reason - the
/// snapshot, rollup and event payloads stay address-free, and the site reads the address table
/// only through its admin-only reveal endpoint, one value per call.
/// </summary>
public static class PushKinds
{
    public const string Snapshot = "snapshot";
    public const string Rollup = "rollup";
    public const string Events = "events";
    public const string Addresses = "addresses";
    public const string History = "history";

    /// <summary>A batch of history windows answering one request (see <see cref="BackfillPush"/>).
    /// Sent only to a site that says it accepts it (<see cref="PushResponse.AcceptsBackfill"/>).</summary>
    public const string Backfill = "backfill";

    /// <summary>The radio link's newest readings (see <see cref="LinkPush"/>). Sent only to a site
    /// that says it accepts it (<see cref="PushResponse.AcceptsLink"/>).</summary>
    public const string Link = "link";

    /// <summary>How often the link's readings are pushed while the site's Link tab is open.</summary>
    public const int LinkLiveSeconds = 2;

    /// <summary>The detail of the devices someone on the site is looking at (see
    /// <see cref="DevicePush"/>). Sent only to a site that says it accepts it
    /// (<see cref="PushResponse.AcceptsDevice"/>), and only for the keys it names
    /// (<see cref="PushResponse.DeviceViewers"/>).</summary>
    public const string Device = "device";

    /// <summary>The Health tab (see <see cref="HealthView"/>), with every snapshot tick. Sent only
    /// to a site that says it accepts it (<see cref="PushResponse.AcceptsHealth"/>).</summary>
    public const string Health = "health";

    /// <summary>Home's alerts and the rules' state (see <see cref="AlertsPush"/>), with every
    /// snapshot tick. Sent only to a site that says it accepts it (<see cref="PushResponse.AcceptsAlerts"/>).</summary>
    public const string Alerts = "alerts";

    /// <summary>A backfill window: older history goes in hours, which is what the 7- and 30-day
    /// views draw, and keeps thirty days to 720 windows.</summary>
    public const int BackfillWindowSeconds = 3600;

    /// <summary>The most windows one backfill push carries: two days of hours. Thirty days is 15
    /// pushes, well inside the site's push rate limit.</summary>
    public const int BackfillWindowsPerPush = 48;

    /// <summary>The most bytes one push may be: the site's request size limit on its push endpoint.
    /// The envelope carries the payload as an escaped JSON string, which is larger than the payload
    /// itself (a 1.4 MB backfill payload was 2.5 MB on the wire).</summary>
    public const int MaxPushBytes = 2_000_000;

    /// <summary>What home aims a backfill push at, well inside <see cref="MaxPushBytes"/>: a chunk
    /// over it is split in half until it fits.</summary>
    public const int BackfillTargetBytes = 1_500_000;

    /// <summary>The snapshot window the publisher reports: the numbers cover the last 30 seconds.</summary>
    public const int SnapshotWindowSeconds = 30;

    /// <summary>How much of one rollup a snapshot's window covers, in seconds.</summary>
    public const int RollupWindowSeconds = 300;
}

/// <summary>
/// One push's payload, as JSON text. The kind decides which of these the reader parses; the
/// serialiser is the same one every payload here uses, so the bytes are stable.
/// </summary>
public static class PushPayloadJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    public static string Write<T>(T payload) => JsonSerializer.Serialize(payload, Options);

    public static T? Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Options);
}

/// <summary>
/// The snapshot payload: the network right now. Everything the live page draws comes from one of
/// these, so a site that holds only the newest one still shows the whole picture.
/// </summary>
public sealed record SnapshotPush
{
    /// <summary>When the picture was taken.</summary>
    [JsonPropertyName("taken_at")]
    public required DateTimeOffset TakenAt { get; init; }

    /// <summary>How many seconds the numbers behind it cover.</summary>
    [JsonPropertyName("window_seconds")]
    public required int WindowSeconds { get; init; }

    /// <summary>Which backend produced the router part: "peplink", "unifi", "none".</summary>
    [JsonPropertyName("router")]
    public required string Router { get; init; }

    public required SnapshotTotals Totals { get; init; }

    /// <summary>WAN status and live rate, as the router reported them.</summary>
    public required SnapshotRouter Router_ { get; init; }

    /// <summary>Per-device rows, named. No IPs, no MACs.</summary>
    public IReadOnlyList<PushDevice> Devices { get; init; } = [];

    /// <summary>Where traffic went, by company and country. No remote addresses.</summary>
    public IReadOnlyList<SnapshotOrg> Orgs { get; init; } = [];

    /// <summary>Map points, rounded to one decimal place so a pin does not give away a house.</summary>
    public IReadOnlyList<SnapshotPoint> Points { get; init; } = [];

    /// <summary>The traffic curve for the window.</summary>
    public IReadOnlyList<SnapshotBucket> Timeline { get; init; } = [];

    /// <summary>Traffic by protocol and port.</summary>
    public IReadOnlyList<PushService> Services { get; init; } = [];

    /// <summary>The busiest remote hosts: company, place and ports, keyed by an opaque key - never
    /// the address.</summary>
    public IReadOnlyList<PushRemote> Remotes { get; init; } = [];

    /// <summary>Live rate in bits per second, split by direction.</summary>
    [JsonPropertyName("live_up_bps")]
    public double LiveUpBps { get; init; }

    [JsonPropertyName("live_down_bps")]
    public double LiveDownBps { get; init; }

    /// <summary>Whether the router answered the poll this snapshot was built from.</summary>
    public bool RouterOk { get; init; }

    /// <summary>Why the poll failed, when it did. Shown on the page instead of a blank panel.</summary>
    public string? RouterError { get; init; }

    /// <summary>Home's location from its Settings, for the hosted map's home point. Null when it is
    /// not set (an older home never sends it): the site then uses its own setting, if any.</summary>
    [JsonPropertyName("home")]
    public HomeLocation? Home { get; init; }
}

/// <summary>One five-minute rollup: the totals a snapshot carries, summed over the window.</summary>
public sealed record RollupPush
{
    /// <summary>Start of the window, on a five-minute boundary.</summary>
    [JsonPropertyName("window_start")]
    public required DateTimeOffset WindowStart { get; init; }

    [JsonPropertyName("window_seconds")]
    public required int WindowSeconds { get; init; }

    public required SnapshotTotals Totals { get; init; }

    /// <summary>Per-device totals for the window, named. No IPs, no MACs.</summary>
    public IReadOnlyList<PushDevice> Devices { get; init; } = [];

    /// <summary>Per-company totals for the window.</summary>
    public IReadOnlyList<SnapshotOrg> Orgs { get; init; } = [];

    /// <summary>Where the window's traffic went on the map (the 7- and 30-day maps on the site are
    /// built from these).</summary>
    public IReadOnlyList<SnapshotPoint> Points { get; init; } = [];

    /// <summary>The window's traffic by protocol and port.</summary>
    public IReadOnlyList<PushService> Services { get; init; } = [];

    /// <summary>The window's busiest remote hosts, keyed by an opaque key - never the address.</summary>
    public IReadOnlyList<PushRemote> Remotes { get; init; } = [];

    /// <summary>Which kind of data this is: a five-minute rollup, or an older range asked for
    /// by the site. The site stores both in the same table; this says which it is.</summary>
    [JsonPropertyName("source")]
    public string Source { get; init; } = PushKinds.Rollup;
}

/// <summary>
/// A batch of events. Bounded: a burst of firewall lines is capped, and the publisher says so in
/// <see cref="Truncated"/> rather than sending thousands of rows in one push.
/// </summary>
public sealed record EventsPush
{
    public IReadOnlyList<SnapshotEvent> Events { get; init; } = [];

    /// <summary>True when there were more events than this batch carries. The rest are lost -
    /// the site is told, so it does not pretend to have them all.</summary>
    public bool Truncated { get; init; }

    /// <summary>How many events were dropped because of the cap.</summary>
    public int Dropped { get; init; }
}

/// <summary>One event row, as the site stores it. The fields mirror the local events table, minus
/// the addresses: <c>src</c> and <c>dst</c> stay home, and what leaves is the country, the company
/// and the message.</summary>
public sealed record SnapshotEvent
{
    [JsonPropertyName("t")]
    public required DateTimeOffset When { get; init; }

    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    public int? Severity { get; init; }
    public string? Action { get; init; }
    public string? Direction { get; init; }

    /// <summary>The connection name the router reported, when it reported one.</summary>
    public string? Conn { get; init; }

    /// <summary>Protocol number, when the line carried one (TCP 6, UDP 17, ICMP 1).</summary>
    public int? Proto { get; init; }

    /// <summary>Source port, when the line carried one.</summary>
    [JsonPropertyName("spt")]
    public int? Spt { get; init; }

    /// <summary>Destination port, when the line carried one.</summary>
    public int? Dpt { get; init; }

    /// <summary>Where it went, by country code. Never the address.</summary>
    public string? Country { get; init; }

    /// <summary>Where it went, by company.</summary>
    public string? Org { get; init; }

    public string? Message { get; init; }
}

/// <summary>One device's numbers for a window, as the site stores and shows it. The device is
/// named, never addressed: <c>ip</c> and <c>mac</c> stay home. The eye button is the only way an
/// address leaves the house, and it is not this channel.</summary>
public sealed record PushDevice
{
    /// <summary>The device's opaque key: the first 16 hex characters of HMAC-SHA256 over the
    /// canonical MAC, keyed with a per-install secret (see DeviceKeys in the service). It is what
    /// the page sends the site's reveal endpoint with - the eye button - so the snapshot and
    /// rollup rows can be keyed to an address without carrying one. It gives nothing away on its
    /// own and changes with the install.</summary>
    [JsonPropertyName("device_key")]
    public required string DeviceKey { get; init; }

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

    /// <summary>Online at the time of the snapshot. Rollups leave it null: a window has no
    /// moment to be online at.</summary>
    public bool? Online { get; init; }

    /// <summary>The maker, from the MAC's vendor prefix (a company name, not an address).
    /// Snapshot rows only.</summary>
    [JsonPropertyName("vendor")]
    public string? Vendor { get; init; }

    /// <summary>The owner's tags for the device. Snapshot rows only.</summary>
    [JsonPropertyName("tags")]
    public IReadOnlyList<string>? Tags { get; init; }

    /// <summary>The device's live speed (bits per second, both directions) from the router's
    /// client list. Snapshot rows of online devices only.</summary>
    [JsonPropertyName("rate_bps")]
    public double? RateBps { get; init; }

    /// <summary>How it is connected, as the router says ("ethernet", "wireless"). Snapshot rows
    /// of online devices only.</summary>
    [JsonPropertyName("conn_type")]
    public string? ConnType { get; init; }

    /// <summary>When home's inventory first saw the device, unix seconds. Snapshot rows only. The
    /// site has no other true first sighting: its rollups only reach back 30 days and only hold
    /// devices that moved traffic, so a quiet device would otherwise look brand new.</summary>
    [JsonPropertyName("first_seen")]
    public long? FirstSeen { get; init; }
}

/// <summary>
/// The addresses push: every device in the inventory with its current IP and MAC. This is the one
/// payload that carries addresses - the design says home sends the site everything a remote viewer
/// needs, IP and MAC included, so the site can show an address to an administrator on demand. The
/// snapshot, rollup and event payloads stay address-free; the site stores these rows and reads them
/// only through its admin-only reveal endpoint, one value per call.
/// </summary>
public sealed record AddressesPush
{
    public IReadOnlyList<PushAddress> Devices { get; init; } = [];
}

/// <summary>
/// One device's addresses. <c>device_key</c> is the device's opaque per-install key (see
/// <see cref="PushDevice.DeviceKey"/>): it is what the site's reveal endpoint looks a device up
/// by, and it is what ties the address rows to the device rows on the site. The MAC rides along
/// because the site stores it - the reveal endpoint hands it out on an administrator's click -
/// but nothing the page reads by default ever carries it. One entry per device: the IP it holds
/// now, the one with the most recent sighting.
/// </summary>
public sealed record PushAddress
{
    [JsonPropertyName("device_key")]
    public required string DeviceKey { get; init; }

    [JsonPropertyName("ip")]
    public required string Ip { get; init; }

    [JsonPropertyName("mac")]
    public required string Mac { get; init; }
}

/// <summary>One company's numbers for a window.</summary>
public sealed record SnapshotOrg
{
    [JsonPropertyName("org")]
    public required string Org { get; init; }

    /// <summary>The company's autonomous system number, when the lookup gave one.</summary>
    [JsonPropertyName("asn")]
    public long? Asn { get; init; }

    /// <summary>The country's name (the code is <see cref="Country"/>).</summary>
    [JsonPropertyName("country_name")]
    public string? CountryName { get; init; }

    [JsonPropertyName("cc")]
    public string? Country { get; init; }

    [JsonPropertyName("up_bytes")]
    public required long UpBytes { get; init; }

    [JsonPropertyName("down_bytes")]
    public required long DownBytes { get; init; }

    [JsonPropertyName("flows")]
    public required long Flows { get; init; }

    [JsonPropertyName("remotes")]
    public required int Remotes { get; init; }
}

/// <summary>One map pin. Rounded, because a pin at full precision is an address.</summary>
public sealed record SnapshotPoint
{
    [JsonPropertyName("lat")]
    public required double Lat { get; init; }

    [JsonPropertyName("lon")]
    public required double Lon { get; init; }

    [JsonPropertyName("cc")]
    public string? Country { get; init; }

    [JsonPropertyName("city")]
    public string? City { get; init; }

    [JsonPropertyName("org")]
    public string? Org { get; init; }

    [JsonPropertyName("up_bytes")]
    public required long UpBytes { get; init; }

    [JsonPropertyName("down_bytes")]
    public required long DownBytes { get; init; }

    [JsonPropertyName("remotes")]
    public required int Remotes { get; init; }

    /// <summary>The country's name (the code is <see cref="Country"/>).</summary>
    [JsonPropertyName("country_name")]
    public string? CountryName { get; init; }
}

/// <summary>Traffic on one protocol and port. The service name is the dashboard's own label
/// ("HTTPS", "QUIC"); the numbers are the window's.</summary>
public sealed record PushService
{
    [JsonPropertyName("proto")] public required int Proto { get; init; }
    [JsonPropertyName("rport")] public required int Rport { get; init; }
    [JsonPropertyName("service")] public string? Service { get; init; }
    [JsonPropertyName("proto_name")] public string? ProtoName { get; init; }
    [JsonPropertyName("up_bytes")] public required long UpBytes { get; init; }
    [JsonPropertyName("down_bytes")] public required long DownBytes { get; init; }
    [JsonPropertyName("flows")] public required long Flows { get; init; }
    [JsonPropertyName("devices")] public required int Devices { get; init; }
}

/// <summary>
/// One remote host's numbers for a window: its company, place and the ports used. The public IP
/// does not cross: the home dashboard's own panel never shows it, the site needs nothing it
/// would add, and it would tie the household to specific servers. <see cref="RemoteKey"/> is an
/// opaque per-install key (HMAC of the address) so the site can add a host up across windows
/// without ever holding the address.
/// </summary>
public sealed record PushRemote
{
    [JsonPropertyName("remote_key")] public required string RemoteKey { get; init; }
    [JsonPropertyName("org")] public string? Org { get; init; }
    [JsonPropertyName("cc")] public string? Cc { get; init; }
    [JsonPropertyName("city")] public string? City { get; init; }
    [JsonPropertyName("country_name")] public string? CountryName { get; init; }
    [JsonPropertyName("up_bytes")] public required long UpBytes { get; init; }
    [JsonPropertyName("down_bytes")] public required long DownBytes { get; init; }
    [JsonPropertyName("last")] public long? Last { get; init; }
    [JsonPropertyName("ports")] public IReadOnlyList<int> Ports { get; init; } = [];
}

/// <summary>One point on the traffic curve.</summary>
public sealed record SnapshotBucket
{
    [JsonPropertyName("t")]
    public required long T { get; init; }

    [JsonPropertyName("up_bytes")]
    public required long UpBytes { get; init; }

    [JsonPropertyName("down_bytes")]
    public required long DownBytes { get; init; }
}

/// <summary>
/// What a push's response may say back. The site answers with the history requests home has not
/// filled yet: home only ever sends, so a request can only reach it inside an answer.
/// </summary>
public sealed record PushResponse
{
    /// <summary>Requests the site is waiting on, oldest first. Empty when it wants nothing.</summary>
    [JsonPropertyName("history_requests")]
    public IReadOnlyList<HistoryRequest> HistoryRequests { get; init; } = [];

    /// <summary>True when the site took the push. Always true on a 2xx; kept so the shape is
    /// explicit rather than implied.</summary>
    [JsonPropertyName("accepted")]
    public bool Accepted { get; init; } = true;

    /// <summary>True when the site takes <see cref="PushKinds.Backfill"/> batches. A site that does
    /// not say so is answered window by window with <see cref="PushKinds.History"/> pushes.</summary>
    [JsonPropertyName("accepts_backfill")]
    public bool AcceptsBackfill { get; init; }

    /// <summary>True when the site takes <see cref="PushKinds.Link"/> pushes.</summary>
    [JsonPropertyName("accepts_link")]
    public bool AcceptsLink { get; init; }

    /// <summary>True while someone has the site's Link tab open. Home then pushes the link's
    /// newest readings every <see cref="PushKinds.LinkLiveSeconds"/> seconds, marked
    /// <see cref="LinkPush.Live"/>, until an answer says the viewer has gone.</summary>
    [JsonPropertyName("link_viewer_active")]
    public bool LinkViewerActive { get; init; }

    /// <summary>True when the site takes <see cref="PushKinds.Device"/> pushes.</summary>
    [JsonPropertyName("accepts_device")]
    public bool AcceptsDevice { get; init; }

    /// <summary>The device keys someone on the site has open in the device panel right now (at
    /// most <see cref="DeviceDetailLimits.MaxDevicesPerPush"/>). Home pushes their detail every
    /// <see cref="DeviceDetailLimits.PushSeconds"/> seconds until an answer stops naming them.</summary>
    [JsonPropertyName("device_viewers")]
    public IReadOnlyList<string> DeviceViewers { get; init; } = [];

    /// <summary>True when the site takes <see cref="PushKinds.Health"/> pushes.</summary>
    [JsonPropertyName("accepts_health")]
    public bool AcceptsHealth { get; init; }

    /// <summary>True when the site takes <see cref="PushKinds.Alerts"/> pushes.</summary>
    [JsonPropertyName("accepts_alerts")]
    public bool AcceptsAlerts { get; init; }

    /// <summary>Rule changes asked for on the website since the last answer: home applies them.</summary>
    [JsonPropertyName("alert_rule_changes")]
    public IReadOnlyList<AlertRuleChange> AlertRuleChanges { get; init; } = [];
}

/// <summary>The radio link's newest reading of each end. A radio is "a" or "b" and an end is
/// "local" or "remote": no host name, no address, no MAC.</summary>
public sealed record LinkPush
{
    [JsonPropertyName("ends")]
    public IReadOnlyList<LinkEnd> Ends { get; init; } = [];

    /// <summary>A near-live reading sent because someone is watching the site's Link tab. The
    /// site shows it on its Live chart and does not keep it; the five-minute pushes are the
    /// history.</summary>
    [JsonPropertyName("live")]
    public bool Live { get; init; }

    /// <summary>Each radio's latest identity and housekeeping (model, firmware, modes, CPU, bytes):
    /// the PTP Link tab's cards and details. Sent without MACs. Kept in memory by the site.</summary>
    [JsonPropertyName("info")]
    public IReadOnlyList<RadioInfo> Info { get; init; } = [];
}

/// <summary>
/// One radio link's details from airOS's status.cgi, as the radio reports them: what it is, how it
/// is set up and how busy it is. Read with every status.cgi poll, never stored; null where the
/// radio gave nothing. <see cref="RadioEndInfo.Mac"/> stays at home (the site never gets one).
/// </summary>
public sealed record RadioInfo
{
    [JsonPropertyName("radio")] public required string Radio { get; init; }
    [JsonPropertyName("t")] public long T { get; init; }
    [JsonPropertyName("ssid")] public string? Ssid { get; init; }
    /// <summary>Share of the air time in use, percent (airOS's polling.use).</summary>
    [JsonPropertyName("airtime_percent")] public double? AirtimePercent { get; init; }
    [JsonPropertyName("local")] public RadioEndInfo? Local { get; init; }
    [JsonPropertyName("remote")] public RadioEndInfo? Remote { get; init; }

    /// <summary>The same details without the MACs: what may leave the house.</summary>
    public RadioInfo WithoutMacs() => this with
    {
        Local = Local is null ? null : Local with { Mac = null },
        Remote = Remote is null ? null : Remote with { Mac = null },
    };
}

public sealed record RadioEndInfo
{
    [JsonPropertyName("model")] public string? Model { get; init; }
    [JsonPropertyName("firmware")] public string? Firmware { get; init; }
    [JsonPropertyName("network_mode")] public string? NetworkMode { get; init; }
    [JsonPropertyName("wireless_mode")] public string? WirelessMode { get; init; }
    [JsonPropertyName("tx_power_dbm")] public double? TxPowerDbm { get; init; }
    /// <summary>What this end receives: carrier to interference plus noise, dB.</summary>
    [JsonPropertyName("cinr_db")] public double? CinrDb { get; init; }
    [JsonPropertyName("cpu_percent")] public double? CpuPercent { get; init; }
    [JsonPropertyName("tx_bytes")] public long? TxBytes { get; init; }
    [JsonPropertyName("rx_bytes")] public long? RxBytes { get; init; }
    [JsonPropertyName("cable_m")] public int? CableLengthM { get; init; }
    /// <summary>The weakest Ethernet pair's signal-to-noise, dB, as the radio measures the cable.</summary>
    [JsonPropertyName("cable_snr_db")] public double? CableSnrDb { get; init; }
    /// <summary>Signal per receive chain, dBm (chain 0, chain 1), as on the radio's own page.</summary>
    [JsonPropertyName("chain_dbm")] public IReadOnlyList<double>? ChainDbm { get; init; }
    [JsonPropertyName("memory_percent")] public double? MemoryPercent { get; init; }
    [JsonPropertyName("security")] public string? Security { get; init; }
    /// <summary>The receive rate the radio expects for this end, as an MCS index ("MCS 9").</summary>
    [JsonPropertyName("expected_rx_rate")] public string? ExpectedRxRate { get; init; }
    [JsonPropertyName("latency_ms")] public double? LatencyMs { get; init; }
    /// <summary>The wireless MAC. Home only, behind the reveal eye; never pushed.</summary>
    [JsonPropertyName("mac")] public string? Mac { get; init; }
}

public sealed record LinkEnd
{
    [JsonPropertyName("radio")] public required string Radio { get; init; }
    [JsonPropertyName("end")] public required string End { get; init; }
    [JsonPropertyName("t")] public required long T { get; init; }
    [JsonPropertyName("source")] public string? Source { get; init; }
    [JsonPropertyName("signal_dbm")] public double? SignalDbm { get; init; }
    [JsonPropertyName("noise_dbm")] public double? NoiseDbm { get; init; }
    [JsonPropertyName("link_score")] public double? LinkScore { get; init; }
    [JsonPropertyName("capacity_kbps")] public double? CapacityKbps { get; init; }
    [JsonPropertyName("rx_kbps")] public double? RxKbps { get; init; }
    [JsonPropertyName("tx_kbps")] public double? TxKbps { get; init; }
    [JsonPropertyName("tx_rate")] public string? TxRate { get; init; }
    [JsonPropertyName("rx_rate")] public string? RxRate { get; init; }
    [JsonPropertyName("frequency_mhz")] public int? FrequencyMhz { get; init; }
    [JsonPropertyName("channel_mhz")] public int? ChannelMhz { get; init; }
    [JsonPropertyName("distance_m")] public int? DistanceM { get; init; }
    [JsonPropertyName("uptime_s")] public long? UptimeS { get; init; }
    [JsonPropertyName("eth_mbps")] public int? EthMbps { get; init; }
}

/// <summary>
/// One chunk of a history request's answer: up to <see cref="PushKinds.BackfillWindowsPerPush"/>
/// hourly windows, oldest first. The site stores each window under the "history" source, keyed by
/// its start, so a chunk sent twice changes nothing. <see cref="Final"/> marks the chunk that
/// completes the request: only then is it filled.
/// </summary>
public sealed record BackfillPush
{
    [JsonPropertyName("request_id")]
    public required string RequestId { get; init; }

    [JsonPropertyName("rollups")]
    public IReadOnlyList<RollupPush> Rollups { get; init; } = [];

    [JsonPropertyName("final")]
    public bool Final { get; init; }
}

/// <summary>One history request: send the rollups covering this range.</summary>
public sealed record HistoryRequest
{
    /// <summary>The site's identifier for the request, echoed back when the range is uploaded.</summary>
    [JsonPropertyName("id")]
    public required string Id { get; init; }

    [JsonPropertyName("from")]
    public required DateTimeOffset From { get; init; }

    [JsonPropertyName("to")]
    public required DateTimeOffset To { get; init; }
}