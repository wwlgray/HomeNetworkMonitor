using System.Net;
using System.Net.Sockets;
using System.Text;
using HomeNetworkMonitor.Ingest;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// The syslog listener, exercised over a real UDP socket on an ephemeral port. The datagrams
/// are built in code, like the flow tests.
/// </summary>
public class SyslogListenerTests
{
    private static int FreePort()
    {
        var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
        probe.Dispose();
        return port;
    }

    // The port-only UdpClient constructor is not connected, and Send(string) needs a connection.
    // Bind explicitly to loopback so Send works.
    private static void Send(int port, string datagram)
    {
        using var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        sender.Send(Encoding.UTF8.GetBytes(datagram), new IPEndPoint(IPAddress.Loopback, port));
    }

    [Fact]
    public void One_datagram_yields_one_entry_per_line()
    {
        var port = FreePort();
        var seen = new List<SyslogEntry>();
        var gate = new ManualResetEventSlim(false);
        using var listener = new SyslogListener(port, IPAddress.Loopback,
            (entry, sender) => { lock (seen) { seen.Add(entry); gate.Set(); } });

        Send(port, "<34>Dec 13 12:00:00 router Denied CONN=wan SRC=93.184.216.34 DST=192.168.50.23 PROTO=TCP\n" +
                    "<13>Dec 13 12:00:01 router WAN up");

        Assert.True(gate.Wait(TimeSpan.FromSeconds(5)), "no lines arrived");
        // Both lines, however slow the machine: a blind sleep for the second one failed under load.
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline) { lock (seen) if (seen.Count >= 2) break; Thread.Sleep(20); }
        lock (seen)
        {
            Assert.Equal(2, seen.Count);
            Assert.Equal("fw", seen[0].Kind);
            Assert.Equal("event", seen[1].Kind);
        }
        Assert.True(listener.Received >= 1);
        Assert.NotNull(listener.LastSyslog);
    }

    [Fact]
    public void Empty_lines_are_skipped()
    {
        var port = FreePort();
        var count = 0;
        using var listener = new SyslogListener(port, IPAddress.Loopback,
            (_, _) => Interlocked.Increment(ref count));

        Send(port, "\n\n\r\n");
        Thread.Sleep(300);
        Assert.Equal(0, count);
    }

    [Fact]
    public void SplitLines_trims_and_splits_on_crlf_and_lf()
    {
        var lines = SyslogListener.SplitLines(Encoding.UTF8.GetBytes("one\r\ntwo\n\nthree"));
        Assert.Equal(["one", "two", "three"], lines);
    }

    [Fact]
    public void Invalid_bytes_do_not_drop_the_line()
    {
        // The Python collector decoded with errors="replace"; invalid bytes become U+FFFD.
        var port = FreePort();
        SyslogEntry? entry = null;
        var gate = new ManualResetEventSlim(false);
        using var listener = new SyslogListener(port, IPAddress.Loopback,
            (e, _) => { entry = e; gate.Set(); });

        using (var sender = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            sender.Send(new byte[] { (byte)'h', (byte)'i', 0xFF, (byte)'!' }, new IPEndPoint(IPAddress.Loopback, port));

        Assert.True(gate.Wait(TimeSpan.FromSeconds(5)));
        Assert.NotNull(entry);
        Assert.True(entry!.Message!.Contains('!'));
    }
}