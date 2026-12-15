using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace HomeNetworkMonitor.Web.Data;

/// <summary>
/// The home service's ECDSA P-256 PUBLIC key. The private key never leaves the house:
/// with this one the site can verify home's pushes but never forge one. One row, named
/// 'Home'; inserted by hand at cutover. Until it exists the push endpoint refuses
/// everything, which is correct - an unverified push is not trusted.
/// </summary>
[Table("NetworkPushKey", Schema = "dbo")]
public class NetworkPushKey
{
    [Key, MaxLength(32)] public string Name { get; set; } = "";
    /// <summary>The PEM public key. varchar(2000) covers a P-256 key with its header lines.</summary>
    [MaxLength(2000)] public string PublicKeyPem { get; set; } = "";
    public DateTime Mod_Date { get; set; }
    [MaxLength(256)] public string Mod_User { get; set; } = "";
}

/// <summary>
/// A nonce already seen, so a captured push cannot be replayed. Rows live at least as
/// long as the freshness window (five minutes) and are pruned with the rest of the
/// network data at 30 days.
/// </summary>
[Table("NetworkPushNonce", Schema = "dbo")]
public class NetworkPushNonce
{
    [Key, MaxLength(64)] public string Nonce { get; set; } = "";
    public DateTime Seen_Date { get; set; }
}

/// <summary>
/// The newest picture of the network, as home pushed it: totals, router status, live
/// rates. One push replaces the previous one - the child tables (WAN rows, devices,
/// orgs, points, curve buckets) hang off this row and cascade with it.
/// </summary>
[Table("NetworkSnapshot", Schema = "dbo")]
public class NetworkSnapshot
{
    [Key] public int SnapshotID_PK { get; set; }
    public DateTime Taken_Date { get; set; }
    public int WindowSeconds { get; set; }
    /// <summary>Which backend produced the router part: "peplink", "unifi", "none".</summary>
    [MaxLength(20)] public string Router { get; set; } = "";
    public bool RouterOk { get; set; }
    [MaxLength(400)] public string? RouterError { get; set; }
    public double WanDownKbps { get; set; }
    public double WanUpKbps { get; set; }
    public double LiveUpBps { get; set; }
    public double LiveDownBps { get; set; }
    public long UpBytes { get; set; }
    public long DownBytes { get; set; }
    public long Flows { get; set; }
    public int DeviceCount { get; set; }
    public int RemoteCount { get; set; }
    public int BlockedCount { get; set; }
    public List<NetworkSnapshotWan> Wan { get; set; } = [];
    public List<NetworkSnapshotDevice> DeviceRows { get; set; } = [];
    public List<NetworkSnapshotOrg> Orgs { get; set; } = [];
    public List<NetworkSnapshotPoint> Points { get; set; } = [];
    public List<NetworkSnapshotBucket> Timeline { get; set; } = [];
    public List<NetworkSnapshotService> Services { get; set; } = [];
    public List<NetworkSnapshotRemote> Remotes { get; set; } = [];
}

/// <summary>One WAN row of the newest snapshot. The WAN address is public; it crosses.</summary>
[Table("NetworkSnapshotWan", Schema = "dbo")]
public class NetworkSnapshotWan
{
    [Key] public int NetworkSnapshotWanID_PK { get; set; }
    public int SnapshotID { get; set; }
    public int WanId { get; set; }
    [MaxLength(100)] public string? Name { get; set; }
    [MaxLength(40)] public string? Status { get; set; }
    [MaxLength(20)] public string? Led { get; set; }
    [MaxLength(45)] public string? Ip { get; set; }
    public double DownKbps { get; set; }
    public double UpKbps { get; set; }
    /// <summary>The connection type the router reports ("ethernet", "cellular").</summary>
    [MaxLength(40)] public string? Type { get; set; }
    /// <summary>Seconds the WAN has been up, when the router says.</summary>
    public long? Uptime { get; set; }
}

/// <summary>One device row of the newest snapshot. Named and keyed, never addressed: the
/// device_key is the opaque per-install key the eye button sends the reveal endpoint
/// with, so the row can be tied to an address without carrying one.</summary>
[Table("NetworkSnapshotDevice", Schema = "dbo")]
public class NetworkSnapshotDevice
{
    [Key] public int NetworkSnapshotDeviceID_PK { get; set; }
    public int SnapshotID { get; set; }
    /// <summary>The device's opaque key (char(16), lowercase hex): first 16 hex characters
    /// of HMAC-SHA256 over the canonical MAC, keyed with home's per-install secret. Null
    /// for rows pushed before the key existed.</summary>
    [MaxLength(16)] public string? DeviceKey { get; set; }
    [MaxLength(200)] public string? Name { get; set; }
    public long UpBytes { get; set; }
    public long DownBytes { get; set; }
    public long Flows { get; set; }
    public int Remotes { get; set; }
    public bool? Online { get; set; }
    /// <summary>The maker, from the MAC's vendor prefix - a company name, not an address.</summary>
    [MaxLength(200)] public string? Vendor { get; set; }
    /// <summary>The owner's tags, comma-separated.</summary>
    [MaxLength(400)] public string? Tags { get; set; }
    /// <summary>Live speed, bits per second both ways, for an online device.</summary>
    public double? RateBps { get; set; }
    /// <summary>How it is connected ("ethernet", "wireless"), for an online device.</summary>
    [MaxLength(20)] public string? ConnType { get; set; }
    /// <summary>When home's inventory first saw the device, unix seconds. Null for rows pushed
    /// before home sent it.</summary>
    public long? FirstSeenUnix { get; set; }
}

/// <summary>One company row of the newest snapshot. Company and country only.</summary>
[Table("NetworkSnapshotOrg", Schema = "dbo")]
public class NetworkSnapshotOrg
{
    [Key] public int NetworkSnapshotOrgID_PK { get; set; }
    public int SnapshotID { get; set; }
    [MaxLength(200)] public string Org { get; set; } = "";
    [MaxLength(2)] public string? Country { get; set; }
    public long? Asn { get; set; }
    [MaxLength(100)] public string? CountryName { get; set; }
    public long UpBytes { get; set; }
    public long DownBytes { get; set; }
    public long Flows { get; set; }
    public int Remotes { get; set; }
}

/// <summary>One map pin of the newest snapshot. Rounded at home, because a pin at full
/// precision is an address.</summary>
[Table("NetworkSnapshotPoint", Schema = "dbo")]
public class NetworkSnapshotPoint
{
    [Key] public int NetworkSnapshotPointID_PK { get; set; }
    public int SnapshotID { get; set; }
    public double Lat { get; set; }
    public double Lon { get; set; }
    [MaxLength(2)] public string? Country { get; set; }
    [MaxLength(100)] public string? City { get; set; }
    [MaxLength(100)] public string? CountryName { get; set; }
    [MaxLength(200)] public string? Org { get; set; }
    public long UpBytes { get; set; }
    public long DownBytes { get; set; }
    public int Remotes { get; set; }
}

/// <summary>One point of the newest snapshot's traffic curve.</summary>
[Table("NetworkSnapshotBucket", Schema = "dbo")]
public class NetworkSnapshotBucket
{
    [Key] public int NetworkSnapshotBucketID_PK { get; set; }
    public int SnapshotID { get; set; }
    /// <summary>Unix seconds, as the curve arrives.</summary>
    public long T { get; set; }
    public long UpBytes { get; set; }
    public long DownBytes { get; set; }
}

/// <summary>
/// Five minutes of totals, plus older ranges home uploads in answer to a history
/// request. The window is unique per source, so a repeated push of the same window is
/// refused rather than duplicated. 30 days of retention, pruned by the site.
/// </summary>
[Table("NetworkRollup", Schema = "dbo")]
public class NetworkRollup
{
    [Key] public int RollupID_PK { get; set; }
    public DateTime WindowStart_Date { get; set; }
    public int WindowSeconds { get; set; }
    /// <summary>"rollup" for the periodic five-minute totals, "history" for an older range
    /// home uploaded in answer to a request.</summary>
    [MaxLength(20)] public string Source { get; set; } = "";
    public long UpBytes { get; set; }
    public long DownBytes { get; set; }
    public long Flows { get; set; }
    public int DeviceCount { get; set; }
    public int RemoteCount { get; set; }
    public int BlockedCount { get; set; }
    /// <summary>Set when this window answers a history request; null for periodic rollups.</summary>
    public int? HistoryRequestID { get; set; }
    public DateTime Cre_Date { get; set; }
    public List<NetworkRollupDevice> DeviceRows { get; set; } = [];
    public List<NetworkRollupOrg> Orgs { get; set; } = [];
    public List<NetworkRollupPoint> Points { get; set; } = [];
    public List<NetworkRollupService> Services { get; set; } = [];
    public List<NetworkRollupRemote> Remotes { get; set; } = [];
}

/// <summary>One device row of a rollup window. Named and keyed, never addressed.</summary>
[Table("NetworkRollupDevice", Schema = "dbo")]
public class NetworkRollupDevice
{
    [Key] public int NetworkRollupDeviceID_PK { get; set; }
    public int RollupID { get; set; }
    /// <summary>The device's opaque key (char(16), lowercase hex); see
    /// <see cref="NetworkSnapshotDevice.DeviceKey"/>. Null for rows pushed before the
    /// key existed.</summary>
    [MaxLength(16)] public string? DeviceKey { get; set; }
    [MaxLength(200)] public string? Name { get; set; }
    public long UpBytes { get; set; }
    public long DownBytes { get; set; }
    public long Flows { get; set; }
    public int Remotes { get; set; }
}

/// <summary>One company row of a rollup window.</summary>
[Table("NetworkRollupOrg", Schema = "dbo")]
public class NetworkRollupOrg
{
    [Key] public int NetworkRollupOrgID_PK { get; set; }
    public int RollupID { get; set; }
    [MaxLength(200)] public string Org { get; set; } = "";
    [MaxLength(2)] public string? Country { get; set; }
    public long? Asn { get; set; }
    [MaxLength(100)] public string? CountryName { get; set; }
    public long UpBytes { get; set; }
    public long DownBytes { get; set; }
    public long Flows { get; set; }
    public int Remotes { get; set; }
}

/// <summary>One protocol/port row of the newest snapshot (the Services panel).</summary>
[Table("NetworkSnapshotService", Schema = "dbo")]
public class NetworkSnapshotService : NetworkServiceRow
{
    [Key] public int NetworkSnapshotServiceID_PK { get; set; }
    public int SnapshotID { get; set; }
}

/// <summary>One protocol/port row of a rollup window.</summary>
[Table("NetworkRollupService", Schema = "dbo")]
public class NetworkRollupService : NetworkServiceRow
{
    [Key] public int NetworkRollupServiceID_PK { get; set; }
    public int RollupID { get; set; }
}

/// <summary>Traffic on one protocol and port.</summary>
public abstract class NetworkServiceRow
{
    public int Proto { get; set; }
    public int Rport { get; set; }
    [MaxLength(60)] public string? Service { get; set; }
    [MaxLength(20)] public string? ProtoName { get; set; }
    public long UpBytes { get; set; }
    public long DownBytes { get; set; }
    public long Flows { get; set; }
    public int Devices { get; set; }
}

/// <summary>One busy remote host of the newest snapshot, as company, place and ports.</summary>
[Table("NetworkSnapshotRemote", Schema = "dbo")]
public class NetworkSnapshotRemote : NetworkRemoteRow
{
    [Key] public int NetworkSnapshotRemoteID_PK { get; set; }
    public int SnapshotID { get; set; }
}

/// <summary>One busy remote host of a rollup window.</summary>
[Table("NetworkRollupRemote", Schema = "dbo")]
public class NetworkRollupRemote : NetworkRemoteRow
{
    [Key] public int NetworkRollupRemoteID_PK { get; set; }
    public int RollupID { get; set; }
}

/// <summary>A remote host by company, place and ports. Never the address: RemoteKey is
/// an opaque per-install key (HMAC of the address at home), so the site can add one host
/// up across windows without holding its IP.</summary>
public abstract class NetworkRemoteRow
{
    [MaxLength(16)] public string RemoteKey { get; set; } = "";
    [MaxLength(200)] public string? Org { get; set; }
    [MaxLength(2)] public string? Country { get; set; }
    [MaxLength(100)] public string? City { get; set; }
    [MaxLength(100)] public string? CountryName { get; set; }
    public long UpBytes { get; set; }
    public long DownBytes { get; set; }
    /// <summary>Unix seconds of the last flow, when home gave it.</summary>
    public long? LastSeen { get; set; }
    /// <summary>The ports used, comma-separated.</summary>
    [MaxLength(100)] public string? Ports { get; set; }
}

/// <summary>One map pin of a rollup window, so the 7- and 30-day maps draw destinations.</summary>
[Table("NetworkRollupPoint", Schema = "dbo")]
public class NetworkRollupPoint
{
    [Key] public int NetworkRollupPointID_PK { get; set; }
    public int RollupID { get; set; }
    public double Lat { get; set; }
    public double Lon { get; set; }
    [MaxLength(2)] public string? Country { get; set; }
    [MaxLength(100)] public string? City { get; set; }
    [MaxLength(100)] public string? CountryName { get; set; }
    [MaxLength(200)] public string? Org { get; set; }
    public long UpBytes { get; set; }
    public long DownBytes { get; set; }
    public int Remotes { get; set; }
}

/// <summary>
/// One reading of one end of one radio link, for the Link tab. A radio is "a" or "b" and an
/// end "local" or "remote": no host name, no address, no MAC. Unique per radio, end and time,
/// so a reading pushed twice is stored once. 30 days of retention.
/// </summary>
[Table("NetworkLinkSample", Schema = "dbo")]
public class NetworkLinkSample
{
    [Key] public long NetworkLinkSampleID_PK { get; set; }
    [MaxLength(1)] public string Radio { get; set; } = "";
    [MaxLength(10)] public string EndName { get; set; } = "";
    /// <summary>Unix seconds of the reading.</summary>
    public long T { get; set; }
    [MaxLength(20)] public string? Source { get; set; }
    public double? SignalDbm { get; set; }
    public double? NoiseDbm { get; set; }
    public double? LinkScore { get; set; }
    public double? CapacityKbps { get; set; }
    public double? RxKbps { get; set; }
    public double? TxKbps { get; set; }
    [MaxLength(40)] public string? TxRate { get; set; }
    [MaxLength(40)] public string? RxRate { get; set; }
    public int? FrequencyMhz { get; set; }
    public int? ChannelMhz { get; set; }
    public int? DistanceM { get; set; }
    public long? UptimeS { get; set; }
    public int? EthMbps { get; set; }
}

/// <summary>
/// A firewall or syslog line as home pushed it. The addresses stay home; what crosses is
/// the country, the company and the message. 30 days of retention.
/// </summary>
[Table("NetworkEvent", Schema = "dbo")]
public class NetworkEvent
{
    [Key] public long NetworkEventID_PK { get; set; }
    public DateTime Event_Date { get; set; }
    [MaxLength(40)] public string Kind { get; set; } = "";
    public int? Severity { get; set; }
    [MaxLength(20)] public string? Action { get; set; }
    [MaxLength(20)] public string? Direction { get; set; }
    [MaxLength(100)] public string? Conn { get; set; }
    public int? Proto { get; set; }
    public int? Spt { get; set; }
    public int? Dpt { get; set; }
    [MaxLength(2)] public string? Country { get; set; }
    [MaxLength(200)] public string? Org { get; set; }
    [MaxLength(500)] public string? Message { get; set; }
}

/// <summary>
/// A range the page asked for, waiting for home to upload it. The site never calls home:
/// the request reaches home inside the answer to its next push, and home answers with a
/// 'history' kind rollup covering the range.
/// </summary>
[Table("NetworkHistoryRequest", Schema = "dbo")]
public class NetworkHistoryRequest
{
    [Key] public int HistoryRequestID_PK { get; set; }
    /// <summary>The identifier echoed back when the range is uploaded.</summary>
    [MaxLength(36)] public string RequestId { get; set; } = "";
    public DateTime From_Date { get; set; }
    public DateTime To_Date { get; set; }
    public DateTime Requested_Date { get; set; }
    /// <summary>Null until home has uploaded the range.</summary>
    public DateTime? Filled_Date { get; set; }
}

/// <summary>
/// The device inventory's addresses: one row per device_key (the opaque per-install key
/// home derives from the MAC), with the IP the device holds now and its MAC. This is the
/// one table that carries addresses - the design says home sends the site everything a
/// remote viewer needs, IP and MAC included, so the site can show an address to an
/// administrator on demand. Home pushes them as a separate 'addresses' kind when the
/// inventory changes, and otherwise at most every 5 minutes. The live page never reads
/// this table; only the admin-only reveal endpoint does, one value per call. Upserted,
/// not appended; a row not updated for 30 days is pruned.
/// </summary>
[Table("NetworkDeviceAddresses", Schema = "dbo")]
public class NetworkDeviceAddresses
{
    [Key] public int NetworkDeviceAddressID_PK { get; set; }
    /// <summary>The device's opaque key (char(16), lowercase hex): what the reveal
    /// endpoint looks a device up by, and what ties the address rows to the device rows
    /// the snapshot and rollup carry.</summary>
    [MaxLength(16)] public string DeviceKey { get; set; } = "";
    /// <summary>The IP the device holds now. varchar(45) covers IPv6 as well as IPv4.</summary>
    [MaxLength(45)] public string Ip { get; set; } = "";
    /// <summary>The MAC again, as home sent it. Kept so a revealed value is exactly what
    /// home holds, without a second lookup.</summary>
    [MaxLength(17)] public string Mac { get; set; } = "";
    public DateTime Updated_Date { get; set; }
}

/// <summary>
/// One raise of an alert: the site's own "home has gone quiet", or one home pushed. Open while
/// Cleared_Date is null. Names only - never a LAN address or a MAC. Kept 365 days.
/// </summary>
[Table("NetworkAlert", Schema = "dbo")]
public class NetworkAlert
{
    [Key] public long NetworkAlertID_PK { get; set; }
    /// <summary>What is alerting, for debounce and rate limits: "home-silent", "wan-down:1".</summary>
    [MaxLength(80)] public string AlertKey { get; set; } = "";
    /// <summary>"site" (raised here) or "home" (pushed by home).</summary>
    [MaxLength(10)] public string Source { get; set; } = "";
    [MaxLength(40)] public string RuleName { get; set; } = "";
    /// <summary>"info", "warning" or "critical".</summary>
    [MaxLength(10)] public string Severity { get; set; } = "";
    [MaxLength(200)] public string Title { get; set; } = "";
    [MaxLength(1000)] public string? Detail { get; set; }
    public DateTime Raised_Date { get; set; }
    public DateTime? Cleared_Date { get; set; }
    [MaxLength(1000)] public string? ClearDetail { get; set; }
    /// <summary>Home's own id for an alert it pushed; null for the site's own.</summary>
    [MaxLength(40)] public string? HomeAlertId { get; set; }
    public DateTime? RaiseEmail_Date { get; set; }
    [MaxLength(200)] public string? RaiseEmailNote { get; set; }
    public int RaiseEmailAttempts { get; set; }
    public DateTime? ClearEmail_Date { get; set; }
    [MaxLength(200)] public string? ClearEmailNote { get; set; }
    public int ClearEmailAttempts { get; set; }
}
