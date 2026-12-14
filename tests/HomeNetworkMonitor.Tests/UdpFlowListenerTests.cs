using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// The flow listener end to end: a real UDP socket, packets built in code, a real in-memory
/// Store. This is the "router exports flows" path minus the router.
/// </summary>
public class UdpFlowListenerTests : IDisposable
{
    private readonly Store _store = Store.InMemory();
    private readonly GeoIp _geo = new(Path.Combine(Path.GetTempPath(), "hnm-geo-udp-" + Guid.NewGuid().ToString("N")));

    public void Dispose()
    {
        _geo.Dispose();
        _store.Dispose();
    }

    private static int FreePort()
    {
        var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        probe.Dispose();
        return port;
    }


    /// <summary>Reads the one traffic row for the test device, or null when there is none.</summary>
    private (long Up, long Down, long Flows)? ReadTrafficRow(Store store) =>
        store.Query<(long Up, long Down, long Flows)?>(
            "SELECT up, down, flows FROM traffic WHERE lan='192.168.50.23';",
            r => r.Read() ? (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)) : null);

    /// <summary>
    /// Builds a v5 datagram with one record. Shared with FlowDecoderTests so both builders are
    /// checked against the same decoder.
    /// </summary>
    public static byte[] V5(string src, string dst, uint packets, uint octets, ushort sport, ushort dport, byte proto)
    {
        // Header (24) + one record (48). NetFlow v5 header layout: version(2) at 0, count(2)
        // at 2, syslog time(4) at 4, unix secs(4) at 8, sequence(4) at 12, engine type(1),
        // engine id(1), source id(4) at 16, source IP(4) at 20. The header's source address
        // is NOT at 0 - writing it there clobbers version and count.
        // Record fields live at 24 + recordOffset: src 24, dst 28, packets 40, octets 44,
        // sport 56, dport 58, proto 62.
        var packet = new byte[72];
        packet[0] = 0; packet[1] = 5;   // version 5
        packet[2] = 0; packet[3] = 1;   // one record
        packet[4] = 0; packet[5] = 0; packet[6] = 0; packet[7] = 72; // total length
        var srcBytes = IPAddress.Parse(src).GetAddressBytes();
        var dstBytes = IPAddress.Parse(dst).GetAddressBytes();
        for (var i = 0; i < 4; i++)
        {
            packet[8 + i] = srcBytes[i];    // header src (exporter side)
            packet[12 + i] = dstBytes[i];   // header dst
            packet[24 + i] = srcBytes[i];   // record src
            packet[28 + i] = dstBytes[i];   // record dst
        }
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(40, 4), packets); // record +16
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(44, 4), octets);  // record +20
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(56, 2), sport);   // record +32
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(58, 2), dport);   // record +34
        packet[62] = proto;                                                 // record +38
        return packet;
    }

    [Fact]
    public void A_sent_flow_reaches_the_store_after_flush()
    {
        var port = FreePort();
        var aggregator = new TrafficAggregator(_store, _geo);
        var live = new LiveState();
        var received = 0;
        aggregator.OnRecord += _ => Interlocked.Increment(ref received);
        using var listener = new UdpFlowListener(aggregator, port, IPAddress.Loopback,
            (record, when) =>
            {
                live.NoteFlow(when, record.Src ?? "?");
                var classified = TrafficAggregator.Classify(record);
                if (classified is not null)
                {
                    var (lan, remote, rport, up, down, packets) = classified.Value;
                    live.AddFlow(new FlowClassification(lan, remote, rport, record.Proto, up, down), when);
                    live.AddRate(when, up + down);
                }
                return Task.CompletedTask;
            });

        // The port-only UdpClient constructor is not connected, and Send(byte[]) needs a connection.
        using (var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            sender.Send(V5("192.168.50.23", "93.184.216.34", 12, 4800, 51234, 443, 6), new IPEndPoint(IPAddress.Loopback, port));

        // Wait for the receive loop to process the datagram - the aggregator's OnRecord event is
        // the signal that it did. No sleeping, no guessing.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref received) == 0 && DateTime.UtcNow < deadline) Thread.Sleep(25);
        Assert.True(Volatile.Read(ref received) >= 1, "the listener never saw the packet");

        // The record is in a pending bucket; flush and read. The row must exist - assert on Read().
        aggregator.Flush();
        var row = ReadTrafficRow(_store);
        Assert.True(row is not null, "the flow never reached the traffic table");
        Assert.Equal((4800L, 0L, 1L), row!.Value);

        // The live ticker saw it too.
        var recent = live.RecentFlows;
        Assert.Single(recent);
        Assert.Equal("93.184.216.34", recent[0].Remote);
        Assert.Equal(4800, recent[0].Up);
        Assert.NotNull(live.LastFlow);
        Assert.True(live.BitsPerSecond > 0);
    }

    [Fact]
    public void Dispose_flushes_what_is_still_pending()
    {
        var port = FreePort();
        var aggregator = new TrafficAggregator(_store, _geo);
        var received = 0;
        aggregator.OnRecord += _ => Interlocked.Increment(ref received);
        var listener = new UdpFlowListener(aggregator, port, IPAddress.Loopback);

        using (var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            sender.Send(V5("192.168.50.23", "93.184.216.34", 1, 100, 1000, 80, 6), new IPEndPoint(IPAddress.Loopback, port));

        // Wait for the receive loop to have processed the datagram - the event is the signal.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref received) == 0 && DateTime.UtcNow < deadline) Thread.Sleep(25);
        Assert.True(Volatile.Read(ref received) >= 1, "the listener never processed the datagram");

        listener.Dispose(); // must flush without the test calling Flush()

        var up = _store.Query("SELECT up FROM traffic;",
            r => r.Read() ? r.GetInt64(0) : throw new InvalidOperationException("no traffic row after Dispose flush"));
        Assert.Equal(100, up);
    }

    [Fact]
    public void Junk_datagrams_do_not_kill_the_listener()
    {
        var port = FreePort();
        var aggregator = new TrafficAggregator(_store, _geo);
        var received = 0;
        aggregator.OnRecord += _ => Interlocked.Increment(ref received);
        using var listener = new UdpFlowListener(aggregator, port, IPAddress.Loopback);

        using (var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            sender.Send(new byte[] { 1, 2, 3, 4, 5 }, new IPEndPoint(IPAddress.Loopback, port)); // too short, not a flow
            sender.Send(V5("192.168.50.23", "93.184.216.34", 1, 50, 1, 2, 6), new IPEndPoint(IPAddress.Loopback, port)); // a real one
        }

        // Wait for the real flow to be decoded and buffered - the aggregator's OnRecord event
        // fires only when the receive loop has actually processed it. The junk datagram never
        // decodes, so it never fires; one event means the real one arrived.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Volatile.Read(ref received) == 0 && DateTime.UtcNow < deadline) Thread.Sleep(25);
        Assert.True(Volatile.Read(ref received) >= 1, "the listener never processed the real flow");

        aggregator.Flush();
        var up = _store.Query("SELECT up FROM traffic;",
            r => r.Read() ? r.GetInt64(0) : throw new InvalidOperationException("no traffic row after flush"));
        Assert.Equal(50, up); // the junk was dropped, the real flow counted
    }
}