using System.Net;
using System.Text.RegularExpressions;

namespace HomeNetworkMonitor.Ingest;

/// <summary>
/// Parses the router's syslog lines: firewall events ("Denied CONN=wan SRC=... DST=...") and
/// everything else (WAN up/down, admin logins) as a plain router event. Port of
/// <c>parse_line</c> in <c>app/collector.py</c>, same rules, same output fields.
/// </summary>
public static partial class SyslogParser
{
    [GeneratedRegex(@"\b([A-Z]{2,6})=(\S*)")]
    private static partial Regex KeyValueRegex();

    [GeneratedRegex(@"\b(Allowed|Denied|Dropped|Rejected|Blocked|Accepted)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ActionRegex();

    [GeneratedRegex(@"^<(\d{1,3})>")]
    private static partial Regex PriorityRegex();

    [GeneratedRegex(@"^[A-Z][a-z]{2}\s+\d+\s+[\d:]{8}\s+")]
    private static partial Regex BsdTimestampRegex();

    /// <summary>Parses one syslog line. Never throws: anything unparseable becomes an event.</summary>
    public static SyslogEntry Parse(string raw, DateTimeOffset receivedAt)
    {
        var line = raw.Trim();
        int? severity = null;
        var priority = PriorityRegex().Match(line);
        if (priority.Success)
        {
            severity = int.Parse(priority.Groups[1].Value) & 7;
            line = line[priority.Length..];
        }

        var kv = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in KeyValueRegex().Matches(line))
            kv[match.Groups[1].Value] = match.Groups[2].Value; // last one wins, like the Python dict

        if (kv.TryGetValue("SRC", out var src) && kv.TryGetValue("DST", out var dst))
        {
            var action = "Logged";
            var actionMatch = ActionRegex().Match(line);
            if (actionMatch.Success)
            {
                action = char.ToUpperInvariant(actionMatch.Groups[1].Value[0]) +
                         actionMatch.Groups[1].Value[1..].ToLowerInvariant();
                if (action is "Dropped" or "Rejected" or "Blocked") action = "Denied";
                if (action == "Accepted") action = "Allowed";
            }

            kv.TryGetValue("CONN", out var connRaw);
            var conn = connRaw?.ToLowerInvariant();
            var srcPublic = IsPublic(src);
            var dstPublic = IsPublic(dst);
            string direction;
            if (conn == "wan" || (srcPublic && !dstPublic)) direction = "in";
            else if (dstPublic && !srcPublic) direction = "out";
            else direction = srcPublic ? "in" : "local";

            return new SyslogEntry
            {
                Kind = "fw",
                ReceivedAt = receivedAt,
                Severity = severity,
                Action = action,
                Direction = direction,
                Conn = string.IsNullOrEmpty(conn) ? null : conn,
                Src = src,
                Dst = dst,
                Proto = kv.TryGetValue("PROTO", out var proto) && proto.Length > 0 ? proto.ToUpperInvariant() : null,
                Spt = TryInt(kv.GetValueOrDefault("SPT")),
                Dpt = TryInt(kv.GetValueOrDefault("DPT")),
                Len = TryInt(kv.GetValueOrDefault("LEN")),
                Ttl = TryInt(kv.GetValueOrDefault("TTL")),
                Message = null,
            };
        }

        // Not a firewall line: keep as a router event, with any BSD timestamp stripped.
        var message = BsdTimestampRegex().Replace(line, "");
        if (message.Length > 500) message = message[..500];
        return new SyslogEntry
        {
            Kind = "event",
            ReceivedAt = receivedAt,
            Severity = severity,
            Message = message,
        };
    }

    private static int? TryInt(string? text) => int.TryParse(text, out var value) ? value : null;

    /// <summary>
    /// Globally reachable and unicast - Python's <c>is_global</c> for IPv4, which is what the
    /// collector's direction rules and flow classification relied on. The reserved blocks are
    /// listed explicitly rather than approximated, because "close to global" would silently
    /// misclassify traffic.
    /// </summary>
    public static bool IsPublic(string? ip) =>
        IPAddress.TryParse(ip, out var address) && IsPublic(address);

    public static bool IsPublic(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            if (bytes[0] is 0 or 10 or 127) return false;                       // this/host, RFC 1918, loopback
            if (bytes[0] == 100 && bytes[1] is >= 64 and <= 127) return false;  // RFC 6598 CGNAT
            if (bytes[0] == 169 && bytes[1] == 254) return false;               // link-local
            if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) return false;   // RFC 1918
            if (bytes[0] == 192 && bytes[1] == 168) return false;               // RFC 1918
            if (bytes[0] == 192 && bytes[1] == 0) return false;                 // 192.0.0.0/24, 192.0.2.0/24, ...
            if (bytes[0] == 198 && (bytes[1] is 18 or 19 or 51)) return false;  // benchmarking, documentation
            if (bytes[0] == 203 && bytes[1] == 0 && bytes[2] == 113) return false; // 203.0.113.0/24 documentation
            if (bytes[0] >= 224) return false;                                  // multicast + reserved
            return true;
        }
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IsLoopback(address)) return false;
            if ((bytes[0] & 0xFE) == 0xFC) return false; // fc00::/7 unique local
            if ((bytes[0] & 0xFE) == 0xFF) return false; // ff00::/8 multicast
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x0d && bytes[3] == 0xb8)
                return false; // 2001:db8::/32 documentation
            // 2000::/3 is the only globally reachable block; 3ffe::/16 was old site-local and is
            // not global per ipaddress either.
            return bytes[0] == 0x20 && bytes[1] != 0x3F;
        }
        return false;
    }

    /// <summary>
    /// Python's <c>is_local</c>: not global and not multicast. Flow classification uses this to
    /// decide which side of a pair is the LAN device.
    /// </summary>
    public static bool IsLocal(string? ip) =>
        IPAddress.TryParse(ip, out var address) && IsLocal(address);

    public static bool IsLocal(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            if (bytes[0] >= 224) return true; // multicast counts as local
            return !IsPublic(address);
        }
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if ((bytes[0] & 0xFE) == 0xFF) return true; // ff00::/8 multicast
            return !IsPublic(address);
        }
        return false;
    }
}

/// <summary>One parsed syslog line: a firewall event or a plain router event.</summary>
public sealed class SyslogEntry
{
    /// <summary>"fw" for a firewall event, "event" for anything else.</summary>
    public required string Kind { get; init; }

    public DateTimeOffset ReceivedAt { get; init; }
    public int? Severity { get; init; }

    // Firewall fields.
    public string? Action { get; init; }
    public string? Direction { get; init; }
    public string? Conn { get; init; }
    public string? Src { get; init; }
    public string? Dst { get; init; }
    public string? Proto { get; init; }
    public int? Spt { get; init; }
    public int? Dpt { get; init; }
    public int? Len { get; init; }
    public int? Ttl { get; init; }

    // Event field.
    public string? Message { get; init; }
}