namespace HomeNetworkMonitor.Ingest;

/// <summary>
/// The router abstraction: one poll = one <see cref="RouterState"/>. The Python collector had the
/// same shape - <c>ROUTERS["peplink"]["poller"]</c> filling <c>STATE.router</c> - with UniFi as
/// the second backend. Phase 2 ports Peplink; UniFi follows later behind this same interface.
///
/// The poller is the only thing that talks to the router. Everything downstream (the inventory,
/// the dashboard) reads the state it produces.
/// </summary>
public interface IRouterBackend
{
    /// <summary>Which backend this is, e.g. "peplink". Matches the settings page's choice.</summary>
    string Name { get; }

    /// <summary>
    /// One poll. Never throws: a router that is down, slow or refusing comes back as
    /// <c>Ok = false</c> with the error, the same way the Python poller caught everything and
    /// reported it on the health line.
    /// </summary>
    Task<RouterState> PollAsync(CancellationToken cancellation = default);
}

/// <summary>
/// A backend that holds resources (PeplinkClient owns an HttpClient and a cookie container) is
/// disposable. The service owns the backend it builds and disposes it when the settings change.
/// </summary>
public interface IRouterBackendOwner : IRouterBackend, IDisposable
{
}