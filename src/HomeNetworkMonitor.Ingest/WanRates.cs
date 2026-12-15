using System.Net;
using Lextm.SharpSnmpLib;
using Lextm.SharpSnmpLib.Messaging;

namespace HomeNetworkMonitor.Ingest;

/// <summary>One reading of one WAN's interface counters: octets in from the WAN (download) and
/// out to it (upload), as the router's own 64-bit interface counters hold them.</summary>
public readonly record struct WanCounters(ulong InOctets, ulong OutOctets);

/// <summary>
/// Where the per-WAN octet counters come from. The Peplink's API reports no per-WAN rate, so the
/// router's interface counters are read instead - the same counters its own WAN graphs draw.
/// </summary>
public interface IWanCounterSource : IDisposable
{
    /// <summary>
    /// Reads the counters for the WANs given, keyed by WAN id. A WAN the source cannot match to an
    /// interface is left out, and named in <paramref name="unmatched"/> with the reason.
    /// </summary>
    Task<IReadOnlyDictionary<int, WanCounters>> ReadAsync(IReadOnlyList<WanStatus> wans,
        ICollection<string> unmatched, CancellationToken cancellation);
}

/// <summary>
/// Turns successive counter readings into rates. Pure arithmetic and a memory of the previous
/// reading: the first reading of a WAN gives no rate (there is nothing to subtract), a counter
/// that went backwards (a router reboot, an interface reset) gives no rate and starts over, and
/// a gap longer than <see cref="MaxGap"/> is too coarse to call "now".
/// </summary>
public sealed class WanRateTracker
{
    /// <summary>Two readings further apart than this give no rate.</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromMinutes(2);

    private readonly Dictionary<int, (WanCounters Counters, DateTimeOffset At)> _previous = [];

    /// <summary>Two readings further apart than this give no byte count either: the counters may
    /// have wrapped or reset unseen in between.</summary>
    public static readonly TimeSpan MaxUsageGap = TimeSpan.FromDays(1);

    /// <summary>Bytes each WAN moved between the previous reading and the last one folded in
    /// (down = in, up = out), for the data-use totals. Unlike the rate, a gap of up to
    /// <see cref="MaxUsageGap"/> still counts: the bytes are real even when the rate is too coarse
    /// to call "now". Empty for a WAN on its first reading or after a counter went backwards.</summary>
    public IReadOnlyDictionary<int, (long Down, long Up)> LastDeltas { get; private set; } =
        new Dictionary<int, (long, long)>();

    /// <summary>Folds one reading in. Returns each WAN's (down, up) rate in kbps, for the WANs
    /// that have one this time.</summary>
    public IReadOnlyDictionary<int, (double DownKbps, double UpKbps)> Update(
        IReadOnlyDictionary<int, WanCounters> reading, DateTimeOffset at)
    {
        var rates = new Dictionary<int, (double, double)>();
        var deltas = new Dictionary<int, (long, long)>();
        foreach (var (wan, counters) in reading)
        {
            if (_previous.TryGetValue(wan, out var before))
            {
                if (at > before.At && at - before.At <= MaxUsageGap &&
                    counters.InOctets >= before.Counters.InOctets && counters.OutOctets >= before.Counters.OutOctets)
                    deltas[wan] = ((long)(counters.InOctets - before.Counters.InOctets), (long)(counters.OutOctets - before.Counters.OutOctets));
                var seconds = (at - before.At).TotalSeconds;
                if (seconds > 0 && at - before.At <= MaxGap &&
                    counters.InOctets >= before.Counters.InOctets && counters.OutOctets >= before.Counters.OutOctets)
                {
                    var down = (counters.InOctets - before.Counters.InOctets) * 8.0 / 1000 / seconds;
                    var up = (counters.OutOctets - before.Counters.OutOctets) * 8.0 / 1000 / seconds;
                    rates[wan] = (down, up);
                }
            }
            _previous[wan] = (counters, at);
        }
        // A WAN that dropped out of the reading starts over when it comes back.
        foreach (var gone in _previous.Keys.Except(reading.Keys).ToList()) _previous.Remove(gone);
        LastDeltas = deltas;
        return rates;
    }
}

/// <summary>
/// A router backend with per-WAN rates added: polls the inner backend (the Peplink API), then
/// reads the WAN interface counters and fills each WAN's rate. When every connected WAN has a
/// rate, the Total card's rate becomes their sum, so the total and the cards agree; otherwise
/// the inner backend's total (the clients' live speeds) stands and the cards without a rate show
/// a dash. A counter source that fails never fails the poll - the rates are an extra.
/// </summary>
public sealed class WanRateBackend(IRouterBackendOwner inner, IWanCounterSource counters,
                                   Func<DateTimeOffset>? clock = null) : IRouterBackendOwner
{
    private readonly WanRateTracker _tracker = new();
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly object _gate = new();
    private IReadOnlyList<string> _unmatched = [];
    private string? _lastError;

    public string Name => inner.Name;

    /// <summary>WANs the counter source could not match on the last poll, with the reason; and
    /// the last error it gave. For the health page.</summary>
    public (IReadOnlyList<string> Unmatched, string? LastError) Status
    {
        get { lock (_gate) return (_unmatched, _lastError); }
    }

    public async Task<RouterState> PollAsync(CancellationToken cancellation = default)
    {
        var state = await inner.PollAsync(cancellation);
        if (!state.Ok || state.Wan.Count == 0) return state;
        var unmatched = new List<string>();
        try
        {
            var reading = await counters.ReadAsync(state.Wan, unmatched, cancellation);
            var rates = _tracker.Update(reading, _clock());
            var deltas = _tracker.LastDeltas;
            foreach (var wan in state.Wan)
            {
                if (deltas.TryGetValue(wan.Id, out var delta)) { wan.DeltaDownBytes = delta.Down; wan.DeltaUpBytes = delta.Up; }
                if (!rates.TryGetValue(wan.Id, out var rate)) continue;
                wan.DownKbps = rate.DownKbps;
                wan.UpKbps = rate.UpKbps;
            }
            var enabled = state.Wan.Where(w => w.Enable != false).ToList();
            if (enabled.Count > 0 && enabled.All(w => rates.ContainsKey(w.Id)))
            {
                state.WanDownKbps = enabled.Sum(w => w.DownKbps);
                state.WanUpKbps = enabled.Sum(w => w.UpKbps);
            }
            lock (_gate) { _unmatched = unmatched; _lastError = null; }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var message = ex.Message.Length > 200 ? ex.Message[..200] : ex.Message;
            lock (_gate) { _unmatched = unmatched; _lastError = message; }
        }
        return state;
    }

    public void Dispose()
    {
        inner.Dispose();
        counters.Dispose();
    }
}

/// <summary>
/// The router's interface counters over SNMP v2c, read-only. Each WAN is matched to its interface
/// by MAC: <c>status.wan.connection</c> reports the WAN's MAC, IF-MIB's <c>ifPhysAddress</c>
/// reports each interface's. The match is re-learned every few minutes (an interface table can
/// renumber after a firmware update). The counters are IF-MIB's 64-bit <c>ifHCInOctets</c> and
/// <c>ifHCOutOctets</c>, so a busy WAN does not wrap between polls.
/// </summary>
public sealed class SnmpWanCounters(string host, string community, int port = 161,
                                    TimeSpan? timeout = null) : IWanCounterSource
{
    private static readonly ObjectIdentifier IfPhysAddress = new("1.3.6.1.2.1.2.2.1.6");
    private static readonly ObjectIdentifier IpAdEntIfIndex = new(WanInterfaceMap.IpAdEntIfIndexOid);
    private static readonly ObjectIdentifier IfName = new(WanInterfaceMap.IfNameOid);
    private const string IfHcInOctets = "1.3.6.1.2.1.31.1.1.1.6";
    private const string IfHcOutOctets = "1.3.6.1.2.1.31.1.1.1.10";
    private static readonly TimeSpan Relearn = TimeSpan.FromMinutes(5);

    private readonly int _timeoutMs = (int)(timeout ?? TimeSpan.FromSeconds(3)).TotalMilliseconds;
    private Dictionary<string, int>? _ifIndexByMac;
    private Dictionary<string, int> _ifIndexByIp = [];
    private Dictionary<string, int> _ifIndexByName = [];
    private DateTimeOffset _learnedAt;

    public async Task<IReadOnlyDictionary<int, WanCounters>> ReadAsync(IReadOnlyList<WanStatus> wans,
        ICollection<string> unmatched, CancellationToken cancellation)
    {
        var endpoint = await EndpointAsync(cancellation);
        var secret = new OctetString(community);
        if (_ifIndexByMac is null || DateTimeOffset.UtcNow - _learnedAt > Relearn)
        {
            var table = new List<Variable>();
            await Task.Run(() => Messenger.Walk(VersionCode.V2, endpoint, secret, IfPhysAddress, table,
                _timeoutMs, WalkMode.WithinSubtree), cancellation);
            _ifIndexByMac = WanInterfaceMap.FromIfPhysAddress(
                table.Select(v => (v.Id.ToString(), v.Data is OctetString o ? o.GetRaw() : [])));
            // The Peplink's status.wan.connection gives no MAC, so the WANs are also matched by
            // their IP (IP-MIB's address table) and, last, by interface name.
            var ips = new List<Variable>();
            await Task.Run(() => Messenger.Walk(VersionCode.V2, endpoint, secret, IpAdEntIfIndex, ips,
                _timeoutMs, WalkMode.WithinSubtree), cancellation);
            _ifIndexByIp = WanInterfaceMap.FromIpAddrTable(
                ips.Select(v => (v.Id.ToString(), v.Data is Integer32 i ? i.ToInt32() : -1)));
            var names = new List<Variable>();
            await Task.Run(() => Messenger.Walk(VersionCode.V2, endpoint, secret, IfName, names,
                _timeoutMs, WalkMode.WithinSubtree), cancellation);
            _ifIndexByName = WanInterfaceMap.FromIfName(names.Select(v => (v.Id.ToString(), v.Data.ToString())));
            _learnedAt = DateTimeOffset.UtcNow;
        }

        var matched = WanInterfaceMap.Match(wans, _ifIndexByMac, unmatched, _ifIndexByIp, _ifIndexByName);
        if (matched.Count == 0) return new Dictionary<int, WanCounters>();
        var request = matched.Values
            .SelectMany(i => new[] { new Variable(new ObjectIdentifier($"{IfHcInOctets}.{i}")),
                                     new Variable(new ObjectIdentifier($"{IfHcOutOctets}.{i}")) })
            .ToList();
        var answer = await Task.Run(() => Messenger.Get(VersionCode.V2, endpoint, secret, request, _timeoutMs), cancellation);
        var values = answer.ToDictionary(v => v.Id.ToString(), v => v.Data);
        var result = new Dictionary<int, WanCounters>();
        foreach (var (wanId, ifIndex) in matched)
        {
            if (values.GetValueOrDefault($"{IfHcInOctets}.{ifIndex}") is Counter64 inOctets &&
                values.GetValueOrDefault($"{IfHcOutOctets}.{ifIndex}") is Counter64 outOctets)
                result[wanId] = new WanCounters(inOctets.ToUInt64(), outOctets.ToUInt64());
            else
                unmatched.Add($"WAN {wanId}: the router gave no 64-bit counters for interface {ifIndex}");
        }
        return result;
    }

    private async Task<IPEndPoint> EndpointAsync(CancellationToken cancellation)
    {
        if (IPAddress.TryParse(host, out var address)) return new IPEndPoint(address, port);
        var addresses = await Dns.GetHostAddressesAsync(host, cancellation);
        var v4 = addresses.FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                 ?? throw new InvalidOperationException($"no IPv4 address for {host}");
        return new IPEndPoint(v4, port);
    }

    public void Dispose() { }
}

/// <summary>
/// Matching WANs to interfaces by MAC - the part of the SNMP reader worth testing on its own,
/// because it is where a router that numbers its interfaces its own way would go wrong.
/// </summary>
public static class WanInterfaceMap
{
    /// <summary>IP-MIB ipAdEntIfIndex: the row index is the address, the value its ifIndex.</summary>
    public const string IpAdEntIfIndexOid = "1.3.6.1.2.1.4.20.1.2";

    /// <summary>IF-MIB ifName.</summary>
    public const string IfNameOid = "1.3.6.1.2.1.31.1.1.1.1";

    /// <summary>Builds IP -> ifIndex from an ipAdEntIfIndex walk: the last four arcs of each OID
    /// are the address.</summary>
    public static Dictionary<string, int> FromIpAddrTable(IEnumerable<(string Oid, int IfIndex)> walk)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (oid, ifIndex) in walk)
        {
            if (ifIndex <= 0 || !oid.StartsWith(IpAdEntIfIndexOid + ".", StringComparison.Ordinal)) continue;
            var address = oid[(IpAdEntIfIndexOid.Length + 1)..];
            if (System.Net.IPAddress.TryParse(address, out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                map[ip.ToString()] = ifIndex;
        }
        return map;
    }

    /// <summary>Builds name -> ifIndex from an ifName walk (names compared without case). A name
    /// two interfaces share cannot pick one out and is dropped.</summary>
    public static Dictionary<string, int> FromIfName(IEnumerable<(string Oid, string Name)> walk)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var shared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (oid, name) in walk)
        {
            var dot = oid.LastIndexOf('.');
            if (dot < 0 || !int.TryParse(oid[(dot + 1)..], out var ifIndex) || string.IsNullOrWhiteSpace(name)) continue;
            if (!map.TryAdd(name.Trim(), ifIndex)) shared.Add(name.Trim());
        }
        foreach (var name in shared) map.Remove(name);
        return map;
    }

    /// <summary>Builds MAC -> ifIndex from an <c>ifPhysAddress</c> walk (OID, raw bytes). An
    /// interface without a six-byte address (loopback, tunnels) is skipped; a MAC two interfaces
    /// share (a bridge and its port) is dropped, because it cannot pick one WAN out.</summary>
    public static Dictionary<string, int> FromIfPhysAddress(IEnumerable<(string Oid, byte[] Address)> walk)
    {
        var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var shared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (oid, address) in walk)
        {
            if (address.Length != 6 || address.All(b => b == 0)) continue;
            var dot = oid.LastIndexOf('.');
            if (dot < 0 || !int.TryParse(oid[(dot + 1)..], out var ifIndex)) continue;
            var mac = Convert.ToHexString(address);
            if (!seen.TryAdd(mac, ifIndex)) shared.Add(mac);
        }
        foreach (var mac in shared) seen.Remove(mac);
        return seen;
    }

    /// <summary>
    /// WAN id -> ifIndex. Each WAN is matched by its MAC first, then by its IP (IP-MIB's address
    /// table), then by an interface whose name is the WAN's name. A WAN none of them place is named
    /// in <paramref name="unmatched"/> with what was tried.
    /// </summary>
    public static Dictionary<int, int> Match(IReadOnlyList<WanStatus> wans, IReadOnlyDictionary<string, int> ifIndexByMac,
                                             ICollection<string> unmatched,
                                             IReadOnlyDictionary<string, int>? ifIndexByIp = null,
                                             IReadOnlyDictionary<string, int>? ifIndexByName = null)
    {
        var matched = new Dictionary<int, int>();
        foreach (var wan in wans)
        {
            if (wan.Enable == false) continue;
            if (DeviceInventory.NormalizeMac(wan.Mac) is { } mac && ifIndexByMac.TryGetValue(mac, out var byMac))
            { matched[wan.Id] = byMac; continue; }
            if (ifIndexByIp is not null && !string.IsNullOrWhiteSpace(wan.Ip) && ifIndexByIp.TryGetValue(wan.Ip.Trim(), out var byIp))
            { matched[wan.Id] = byIp; continue; }
            if (ifIndexByName is not null && !string.IsNullOrWhiteSpace(wan.Name) && ifIndexByName.TryGetValue(wan.Name.Trim(), out var byName))
            { matched[wan.Id] = byName; continue; }
            var tried = new List<string>();
            tried.Add(wan.Mac is null ? "the router reported no MAC" : "no interface carries its MAC");
            tried.Add(string.IsNullOrWhiteSpace(wan.Ip) ? "no IP reported" : "no interface holds its IP");
            tried.Add("no interface has its name");
            unmatched.Add($"WAN {wan.Id}: {string.Join("; ", tried)}");
        }
        return matched;
    }
}
