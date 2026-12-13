namespace HomeNetworkMonitor.Ingest;

/// <summary>
/// Owns the ingest side of the service: the GeoIP databases, the traffic aggregator, the event
/// store, the live state, and the background loops that flush and roll up. Port of the Python
/// collector's <c>flusher</c> and <c>geo_refresher</c> tasks.
///
/// The UDP listeners are NOT owned here - the service starts and stops them itself, because the
/// settings page can turn them on and off at runtime and a port may be busy at startup.
/// </summary>
public sealed class IngestHost : IDisposable
{
    private readonly Database.Store _store;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _flusher;
    private readonly Task _rollup;
    private readonly Task _geoRefresher;

    public GeoIp Geo { get; }
    public TrafficAggregator Traffic { get; }
    public EventStore Events { get; }
    public LiveState Live { get; }

    public IngestHost(Database.Store store, GeoIp geo, LiveState? live = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        Geo = geo ?? throw new ArgumentNullException(nameof(geo));
        Live = live ?? new LiveState();
        Traffic = new TrafficAggregator(store, geo);
        Events = new EventStore(store);

        _flusher = Task.Run(() => FlushLoopAsync(_stop.Token));
        // Hourly rollup, like the Python flusher's once-an-hour pass; no pruning, ever.
        _rollup = Task.Run(() => RollupLoopAsync(_stop.Token));
        _geoRefresher = Task.Run(() => GeoLoopAsync(_stop.Token));
    }

    /// <summary>Makes sure the GeoIP files exist and are fresh, then loads them. Call once at start.</summary>
    public void EnsureGeo() => Geo.Ensure();

    private async Task FlushLoopAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(1), cancellation); }
            catch (OperationCanceledException) { break; }
            try
            {
                Traffic.Flush();
                Events.Flush();
            }
            catch (Exception)
            {
                // A failed flush must not kill the loop: the pending rows stay pending.
            }
        }
    }

    private async Task RollupLoopAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromHours(1), cancellation); }
            catch (OperationCanceledException) { break; }
            try { Traffic.Rollup(DateTimeOffset.UtcNow); }
            catch (Exception) { /* try again next hour */ }
        }
    }

    private async Task GeoLoopAsync(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromDays(1), cancellation); }
            catch (OperationCanceledException) { break; }
            try { Geo.Ensure(); }
            catch (Exception) { /* no internet: keep the files we have */ }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { Task.WaitAll(_flusher, _rollup, _geoRefresher); } catch { /* shutting down */ }
        // One last flush so nothing buffered at shutdown is lost.
        try { Traffic.Flush(); } catch { /* shutting down */ }
        try { Events.Flush(); } catch { /* shutting down */ }
        Geo.Dispose();
        _stop.Dispose();
    }
}