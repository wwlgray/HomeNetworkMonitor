using System.Net;
using System.Net.Sockets;
using System.Text;

namespace HomeNetworkMonitor.Ingest;

/// <summary>
/// The UDP listener the router sends syslog to, port of <c>SyslogProtocol</c> in
/// <c>app/collector.py</c>. One datagram carries one or more lines; anything that does not
/// look like NetFlow is decoded as UTF-8 and parsed line by line.
///
/// Disabled by default: production runs the container on 5514, and the .NET service only takes
/// this port after the cutover. Tests use 5515 or an ephemeral port.
/// </summary>
public sealed class SyslogListener : IDisposable
{
    private readonly UdpClient _socket;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    // Interlocked needs a field; Received is the public read-only view of it.
    private long _receivedField;

    /// <summary>How many datagrams have been seen.</summary>
    public long Received => Interlocked.Read(ref _receivedField);

    /// <summary>When the last datagram arrived, or null. Shown on the health page.</summary>
    public DateTimeOffset? LastSyslog { get; private set; }

    /// <summary>One parsed line. <paramref name="sender"/> is the exporter's address.</summary>
    public event Action<SyslogEntry, string>? LineParsed;

    public SyslogListener(int port, IPAddress? address = null, Action<SyslogEntry, string>? onLine = null)
    {
        if (onLine is not null) LineParsed += onLine;
        var bindAddress = address ?? IPAddress.Any;
        _socket = new UdpClient(new IPEndPoint(bindAddress, port));
        _loop = Task.Run(() => ReceiveLoopAsync(_socket, _stop.Token));
    }

    /// <summary>
    /// Splits a datagram into lines. The Python collector decoded with errors="replace", so
    /// invalid bytes become U+FFFD rather than dropping the whole line. Public so the tests can
    /// check the splitting without a socket.
    /// </summary>
    public static string[] SplitLines(ReadOnlySpan<byte> datagram)
    {
        var text = Encoding.UTF8.GetString(datagram);
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var trimmed = new string[lines.Length];
        for (var i = 0; i < lines.Length; i++) trimmed[i] = lines[i].Trim();
        return trimmed;
    }

    private async Task ReceiveLoopAsync(UdpClient socket, CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await socket.ReceiveAsync(cancellation);
            }
            catch (OperationCanceledException) { break; }
            catch (SocketException) { break; } // socket closed mid-receive

            var sender = result.RemoteEndPoint.Address.ToString();
            var now = DateTimeOffset.UtcNow;
            Interlocked.Increment(ref _receivedField);
            LastSyslog = now;

            foreach (var line in SplitLines(result.Buffer))
                LineParsed?.Invoke(SyslogParser.Parse(line, now), sender);
        }
    }

    /// <summary>Stops the listener.</summary>
    public void Dispose()
    {
        _stop.Cancel();
        try { _loop.GetAwaiter().GetResult(); } catch { /* shutting down */ }
        _socket.Dispose();
    }
}