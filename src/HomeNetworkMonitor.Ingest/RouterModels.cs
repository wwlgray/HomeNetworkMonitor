namespace HomeNetworkMonitor.Ingest;

/// <summary>
/// The shapes a router backend reports, mirroring the Python collector's <c>STATE.router</c>
/// payload (app/routers/peplink.py). The service fills one of these from the chosen backend and
/// the dashboard renders it; a backend that is not configured leaves <see cref="Ok"/> false.
/// </summary>
public sealed class RouterState
{
    /// <summary>Whether the last poll succeeded.</summary>
    public bool Ok { get; set; }

    /// <summary>What went wrong on the last failed poll, for the health line. Null when ok.</summary>
    public string? Error { get; set; }

    /// <summary>When the last successful poll finished.</summary>
    public DateTimeOffset? Updated { get; set; }

    public IReadOnlyList<WanStatus> Wan { get; set; } = [];

    public IReadOnlyList<ClientInfo> Clients { get; set; } = [];

    /// <summary>Sum of every client's live speed, in kbps. Zero when nothing was polled.</summary>
    public double DownKbps { get; set; }

    public double UpKbps { get; set; }

    /// <summary>
    /// The router's own live rate, in kbps: what the WAN connections themselves report, summed
    /// across the WANs that are up. The Total card shows this - and it is the sum of the same
    /// per-WAN numbers the per-WAN cards render, so the two always agree. Zero when the backend
    /// does not report rates (a real poll today; the demo generator fills it).
    /// </summary>
    public double WanDownKbps { get; set; }

    public double WanUpKbps { get; set; }
}

/// <summary>One WAN connection, as <c>status.wan.connection</c> reports it.</summary>
public sealed class WanStatus
{
    public required int Id { get; init; }
    public string? Name { get; init; }

    /// <summary>The router's own status message, e.g. "Connected".</summary>
    public string? Status { get; init; }

    /// <summary>The port's LED state: "green", "amber", "red"...</summary>
    public string? Led { get; init; }

    /// <summary>The WAN's public IP, when it has one.</summary>
    public string? Ip { get; init; }

    public string? Type { get; init; }
    public long? Uptime { get; set; }
    public bool? Enable { get; set; }
    public int? Priority { get; set; }

    /// <summary>
    /// Live rate this WAN carries, in kbps, as the router reports it per connection. The sum
    /// across the WANs that are up is what the Total card shows - the same source as the
    /// per-WAN cards, so the two can never disagree.
    /// </summary>
    public double DownKbps { get; set; }

    public double UpKbps { get; set; }
}

/// <summary>One connected client, as <c>status.client</c> reports it.</summary>
public sealed class ClientInfo
{
    public string? Ip { get; init; }

    /// <summary>The name the router reports. May be null, and may be untrusted (see NameGuard).</summary>
    public string? Name { get; init; }

    public string? Mac { get; init; }

    /// <summary>"ethernet" or "wireless".</summary>
    public string? Type { get; init; }

    public string? Essid { get; set; }
    public bool? Active { get; set; }

    /// <summary>Live speed in kbps, already normalised to kbps regardless of the router's unit.</summary>
    public double DownKbps { get; set; }

    public double UpKbps { get; set; }

    /// <summary>Wireless signal level in dBm, when the router reports one.</summary>
    public int? Signal { get; set; }
}