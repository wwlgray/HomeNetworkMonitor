using System.Buffers.Binary;
using System.Net;

namespace HomeNetworkMonitor.Ingest;

/// <summary>
/// Decodes NetFlow v5 datagrams into <see cref="FlowRecord"/>s. Port of <c>app/flows.py</c>
/// (FlowDecoder), same wire format, same tolerance: a truncated or malformed packet yields the
/// records it can, never an exception that takes the listener down.
///
/// NetFlow v9 and IPFIX are NOT decoded: the router here exports v5, and the brief said
/// v9/IPFIX only if cheap. If that ever changes, port <c>app/flows.py</c> _v9/_ipfix again -
/// remember that a template's variable-length field (length 0xFFFF) carries a 1-byte length
/// prefix on the wire, 2 bytes when that byte is 255, and the prefix is not part of the value.
/// Not thread-safe: one decoder per ingest loop, like the original.
/// </summary>
public sealed class FlowDecoder
{
    /// <summary>Running counters, as the Python decoder reported them (for /health).</summary>
    public long Packets { get; private set; }
    public long Records { get; private set; }
    public Dictionary<ushort, long> Versions { get; } = new();

    /// <summary>
    /// Cheap sniff: a datagram is a flow packet when its first two bytes are 5 (big endian).
    /// The Python check also rejected anything starting with "&lt;" (a syslog line); that
    /// cannot collide with a valid version number here, but the guard is kept so behaviour
    /// matches exactly.
    /// </summary>
    public static bool LooksLikeFlow(ReadOnlySpan<byte> data)
    {
        if (data.Length < 16 || data[0] == (byte)'<') return false;
        return BinaryPrimitives.ReadUInt16BigEndian(data) == 5;
    }

    /// <summary>Decodes one datagram. Returns the records it could read; never throws.</summary>
    public IReadOnlyList<FlowRecord> Decode(ReadOnlySpan<byte> data, string exporter)
    {
        if (data.Length < 2) return [];
        var version = BinaryPrimitives.ReadUInt16BigEndian(data);
        Packets++;
        Versions[version] = Versions.GetValueOrDefault(version) + 1;
        try
        {
            var records = version == 5 ? DecodeV5(data) : [];
            Records += records.Count;
            return records;
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or OverflowException)
        {
            // A malformed packet is normal on a shared UDP port; drop it.
            return [];
        }
    }

    // ------------------------------------------------------------------ v5

    private List<FlowRecord> DecodeV5(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4) return [];
        var count = BinaryPrimitives.ReadUInt16BigEndian(data[2..]);
        var outList = new List<FlowRecord>(count);
        for (var i = 0; i < count; i++)
        {
            var offset = 24 + i * 48;
            if (offset + 48 > data.Length) break;
            var record = data.Slice(offset, 48);
            outList.Add(new FlowRecord
            {
                Src = FormatAddress(record[0..4]),
                Dst = FormatAddress(record[4..8]),
                Packets = BinaryPrimitives.ReadUInt32BigEndian(record[16..]),
                Octets = BinaryPrimitives.ReadUInt32BigEndian(record[20..]),
                Sport = BinaryPrimitives.ReadUInt16BigEndian(record[32..]),
                Dport = BinaryPrimitives.ReadUInt16BigEndian(record[34..]),
                Proto = record[38],
            });
        }
        return outList;
    }

    private static string FormatAddress(ReadOnlySpan<byte> bytes) =>
        bytes.Length switch
        {
            // 4 bytes: IPv4, dotted quad.
            4 => new IPAddress(bytes).ToString(),
            // 16 bytes: IPv6, as the Python decoder's inet_ntop printed it.
            16 => new IPAddress(bytes).ToString(),
            _ => "",
        };
}