using System.Net;
using System.Net.Sockets;

namespace HomeNetworkMonitor.Ingest;

/// <summary>
/// The UDP listener the router exports flows to. Disabled by default: production runs the
/// container on 5514, and the .NET service only takes this port after the cutover (the owner's
/// runbook says so). Tests use 5515 or an ephemeral port.
/// </summary>
public sealed class UdpFlowListener : IDisposable
{
    private readonly UdpClient _socket;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private readonly FlowDecoder _decoder = new();
    private readonly TrafficAggregator _aggregator;
    private readonly Func<FlowRecord, DateTimeOffset, Task>? _onFlow;

    /// <summary>How many datagrams the decoder has seen.</summary>
    public long Received => _decoder.Packets;

    public UdpFlowListener(TrafficAggregator aggregator, int port, IPAddress? address = null,
                           Func<FlowRecord, DateTimeOffset, Task>? onFlow = null)
    {
        _aggregator = aggregator ?? throw new ArgumentNullException(nameof(aggregator));
        _onFlow = onFlow;
        var bindAddress = address ?? IPAddress.Any;
        _socket = new UdpClient(new IPEndPoint(bindAddress, port));
        _loop = Task.Run(() => ReceiveLoopAsync(_socket, _stop.Token));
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

            var exporter = result.RemoteEndPoint.Address.ToString();
            var now = DateTimeOffset.UtcNow;
            foreach (var record in _decoder.Decode(result.Buffer, exporter))
            {
                // The aggregator counts every record that classifies. The hook is for observing
                // the stream (the live ticker), so it must NOT add the record again.
                _aggregator.Add(record, now);
                if (_onFlow is not null) await _onFlow(record, now);
            }
        }
    }

    /// <summary>Stops the listener and flushes whatever is still pending.</summary>
    public void Dispose()
    {
        _stop.Cancel();
        try { _loop.GetAwaiter().GetResult(); } catch { /* shutting down */ }
        _socket.Dispose();
        _aggregator.Flush();
    }
}