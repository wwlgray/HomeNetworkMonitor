namespace HomeNetworkMonitor.Ingest;

/// <summary>
/// Writes parsed syslog lines into the Store's <c>events</c> table, with the same batching the
/// Python collector used: lines accumulate in memory and the flusher writes them once a second.
///
/// The Python collector enriched firewall rows with geolocation (country, city, org for the
/// source; lat/lon for an outbound destination) before storing. This one does not: geolocation
/// lives in the <c>remotes</c> table and is joined at query time, so an event row stays raw and
/// a later database refresh fixes old rows too.
/// </summary>
public sealed class EventStore
{
    private readonly Database.Store _store;
    private readonly List<SyslogEntry> _pending = [];
    private readonly object _gate = new();

    public EventStore(Database.Store store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <summary>Queues one parsed line. Never throws: a bad line is dropped, not fatal.</summary>
    public void Add(SyslogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_gate) _pending.Add(entry);
    }

    /// <summary>Queues every line of one datagram. Empty lines are skipped, as in Python.</summary>
    public void AddRange(IEnumerable<SyslogEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        lock (_gate)
            foreach (var entry in entries)
                if (!string.IsNullOrWhiteSpace(entry.Message) || entry.Kind == "fw")
                    _pending.Add(entry);
    }

    public int PendingCount { get { lock (_gate) return _pending.Count; } }

    /// <summary>Writes everything queued into <c>events</c>. Called by the flusher once a second.</summary>
    public int Flush()
    {
        SyslogEntry[] batch;
        lock (_gate)
        {
            if (_pending.Count == 0) return 0;
            batch = [.. _pending];
            _pending.Clear();
        }

        foreach (var entry in batch)
        {
            _store.Execute("""
                INSERT INTO events (t, kind, severity, action, direction, conn, src, dst, proto, spt, dpt, len, ttl, message)
                VALUES (@t, @kind, @severity, @action, @direction, @conn, @src, @dst, @proto, @spt, @dpt, @len, @ttl, @message)
                """,
                ("@t", entry.ReceivedAt.ToUnixTimeSeconds()),
                ("@kind", entry.Kind),
                ("@severity", entry.Severity),
                ("@action", entry.Action),
                ("@direction", entry.Direction),
                ("@conn", entry.Conn),
                ("@src", entry.Src),
                ("@dst", entry.Dst),
                ("@proto", entry.Proto),
                ("@spt", entry.Spt),
                ("@dpt", entry.Dpt),
                ("@len", entry.Len),
                ("@ttl", entry.Ttl),
                ("@message", entry.Message));
        }
        return batch.Length;
    }
}