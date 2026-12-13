using System.Net;

namespace HomeNetworkMonitor.Ingest;

/// <summary>
/// One decoded flow record, in the shape the Python collector produced: addresses as strings,
/// counters as numbers. The decoder fills this from NetFlow v5/v9 and IPFIX packets; the
/// aggregator classifies it into a (LAN device, remote host) pair.
/// </summary>
public sealed class FlowRecord
{
    /// <summary>Source address, dotted quad or IPv6. Null when the packet carried no usable address.</summary>
    public string? Src { get; set; }

    /// <summary>Destination address.</summary>
    public string? Dst { get; set; }

    public int Sport { get; set; }
    public int Dport { get; set; }

    /// <summary>IP protocol number (6 = TCP, 17 = UDP, 1 = ICMP...).</summary>
    public int Proto { get; set; }

    /// <summary>Bytes the source sent.</summary>
    public long Octets { get; set; }

    public long Packets { get; set; }

    /// <summary>Bytes the destination sent back (IPFIX reverse counters).</summary>
    public long RevOctets { get; set; }

    public long RevPackets { get; set; }

    /// <summary>Direction field (IPFIX IE 61), when the exporter sent one.</summary>
    public int? Direction { get; set; }

    public static bool TryParseAddress(string? text, out IPAddress? address)
    {
        address = IPAddress.TryParse(text, out var parsed) ? parsed : null;
        return address is not null;
    }
}