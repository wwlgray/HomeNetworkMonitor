using System.Buffers.Binary;
using System.Net;
using System.Text;
using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// Decoder tests. Every packet is built in code, byte by byte - no captures, no fixtures.
/// NetFlow v9/IPFIX are not decoded by the service (the router exports v5); see FlowDecoder.
/// </summary>
public class FlowDecoderTests
{
    // ------------------------------------------------------------------ helpers

    private static void WriteU16(byte[] buffer, int offset, ushort value) =>
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(offset, 2), value);

    private static void WriteU32(byte[] buffer, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(offset, 4), value);

    private static void WriteIp(byte[] buffer, int offset, string ip)
    {
        // Write as the wire carries it: network order, first octet first.
        foreach (var octet in IPAddress.Parse(ip).GetAddressBytes()) buffer[offset++] = octet;
    }

    // ------------------------------------------------------------------ v5

    private static byte[] BuildV5(params (string Src, string Dst, uint Packets, uint Octets, ushort Sport, ushort Dport, byte Proto)[] records)
    {
        var packet = new byte[24 + records.Length * 48];
        WriteU16(packet, 0, 5);
        WriteU16(packet, 2, (ushort)records.Length);
        WriteU32(packet, 4, (uint)(records.Length * 48 + 24)); // total length
        for (var i = 0; i < records.Length; i++)
        {
            var (src, dst, packets, octets, sport, dport, proto) = records[i];
            var r = 24 + i * 48;
            WriteIp(packet, r, src);
            WriteIp(packet, r + 4, dst);
            WriteU32(packet, r + 16, packets);
            WriteU32(packet, r + 20, octets);
            WriteU16(packet, r + 32, sport);
            WriteU16(packet, r + 34, dport);
            packet[r + 38] = proto;
        }
        return packet;
    }

    [Fact]
    public void V5_decodes_one_record()
    {
        var decoder = new FlowDecoder();
        var packet = BuildV5(("192.168.50.23", "93.184.216.34", 12, 4800, 51234, 443, 6));
        var records = decoder.Decode(packet, "192.168.50.1");
        Assert.Single(records);
        var record = records[0];
        Assert.Equal("192.168.50.23", record.Src);
        Assert.Equal("93.184.216.34", record.Dst);
        Assert.Equal(12L, record.Packets);
        Assert.Equal(4800L, record.Octets);
        Assert.Equal(51234, record.Sport);
        Assert.Equal(443, record.Dport);
        Assert.Equal(6, record.Proto);
        Assert.Equal(1, decoder.Packets);
        Assert.Equal(1, decoder.Records);

        // The listener test's builder must produce a packet the decoder reads the same way.
        var viaListener = UdpFlowListenerTests.V5("192.168.50.23", "93.184.216.34", 12, 4800, 51234, 443, 6);
        var viaDecoder = new FlowDecoder().Decode(viaListener, "192.168.50.1");
        Assert.True(viaDecoder.Count == 1,
            $"listener packet did not decode. HEX: {string.Join(" ", viaListener.Select(b => b.ToString("X2")))}");
        Assert.Equal(record.Src, viaDecoder[0].Src);
        Assert.Equal(record.Dst, viaDecoder[0].Dst);
        Assert.Equal(record.Octets, viaDecoder[0].Octets);
        Assert.Equal(record.Packets, viaDecoder[0].Packets);
        Assert.Equal(record.Sport, viaDecoder[0].Sport);
        Assert.Equal(record.Dport, viaDecoder[0].Dport);
        Assert.Equal(record.Proto, viaDecoder[0].Proto);
    }

    [Fact]
    public void V5_decodes_several_records()
    {
        var decoder = new FlowDecoder();
        var packet = BuildV5(
            ("192.168.50.23", "93.184.216.34", 12, 4800, 51234, 443, 6),
            ("192.168.50.40", "1.1.1.1", 4, 400, 40000, 53, 17));
        var records = decoder.Decode(packet, "192.168.50.1");
        Assert.Equal(2, records.Count);
        Assert.Equal("1.1.1.1", records[1].Dst);
        Assert.Equal(17, records[1].Proto);
    }

    [Fact]
    public void V5_truncated_record_is_not_invented()
    {
        var decoder = new FlowDecoder();
        var packet = BuildV5(("192.168.50.23", "93.184.216.34", 12, 4800, 51234, 443, 6));
        var truncated = packet[..(24 + 40)]; // header + 40 of 48 bytes of record
        Assert.Empty(decoder.Decode(truncated, "192.168.50.1"));
    }

    [Fact]
    public void LooksLikeFlow_rejects_syslog_and_short_packets()
    {
        Assert.False(FlowDecoder.LooksLikeFlow(Encoding.ASCII.GetBytes("<34>Dec 13 09:00:00 router something")));
        Assert.False(FlowDecoder.LooksLikeFlow([1, 2, 3]));
        Assert.True(FlowDecoder.LooksLikeFlow(BuildV5(("192.168.50.1", "93.184.216.34", 1, 100, 1, 2, 6))));
        // v9 and IPFIX are not decoded by the service, so the sniff does not claim them.
        var v9 = new byte[20];
        WriteU16(v9, 0, 9);
        Assert.False(FlowDecoder.LooksLikeFlow(v9));
    }

    [Fact]
    public void Non_v5_versions_count_but_decode_nothing()
    {
        var decoder = new FlowDecoder();
        // A v9 header: version 9. It must be counted and dropped, never throw.
        var v9 = new byte[24];
        WriteU16(v9, 0, 9);
        Assert.Empty(decoder.Decode(v9, "192.168.50.1"));
        Assert.Equal(1, decoder.Packets);
        Assert.Equal(0, decoder.Records);
        Assert.Equal(1, decoder.Versions[9]);
    }

    [Fact]
    public void Malformed_packet_does_not_throw()
    {
        var decoder = new FlowDecoder();
        // Random bytes claiming to be v5 with a huge record count.
        var junk = new byte[64];
        WriteU16(junk, 0, 5);
        WriteU16(junk, 2, 65535);
        for (var i = 4; i < junk.Length; i++) junk[i] = (byte)(i * 7 % 251);
        var records = decoder.Decode(junk, "192.168.50.1");
        Assert.Empty(records);
        Assert.Equal(1, decoder.Packets);
    }
}