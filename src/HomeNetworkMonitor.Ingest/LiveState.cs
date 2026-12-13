namespace HomeNetworkMonitor.Ingest;

/// <summary>
/// The in-memory live picture the dashboard and health page read: recent flows, the current
/// byte rate, the last packet seen from each source. Port of the relevant parts of Python's
/// <c>State</c> class - the sockets and site uplink are not part of this phase.
/// </summary>
public sealed class LiveState
{
    /// <summary>How many classified flows the ticker keeps (Python: deque maxlen=60).</summary>
    private const int RecentFlowCapacity = 60;

    /// <summary>How long the rate window covers (Python: deque maxlen=600 of per-second buckets).</summary>
    private const int RateWindowSeconds = 600;

    private readonly object _gate = new();
    private readonly LinkedList<LiveFlow> _recentFlows = new();
    private readonly Dictionary<long, long> _rateBuckets = new(); // unix second -> bytes in that second

    /// <summary>When the last flow packet was decoded, and from where. Python: <c>last_flow</c>.</summary>
    public (DateTimeOffset When, string From)? LastFlow { get; private set; }

    /// <summary>When the last syslog datagram arrived, and from where. Python: <c>last_syslog</c>.</summary>
    public (DateTimeOffset When, string From)? LastSyslog { get; private set; }

    public void NoteFlow(DateTimeOffset now, string from)
    {
        lock (_gate) LastFlow = (now, from);
    }

    public void NoteSyslog(DateTimeOffset now, string from)
    {
        lock (_gate) LastSyslog = (now, from);
    }

    /// <summary>
    /// Records one classified flow. Both directions of one connection are merged into a single
    /// live item, as <c>handle_flow_packet</c> did, so the ticker shows one line per conversation.
    /// </summary>
    public void AddFlow(FlowClassification flow, DateTimeOffset now)
    {
        lock (_gate)
        {
            var existing = _recentFlows.FirstOrDefault(f =>
                f.Lan == flow.Lan && f.Remote == flow.Remote && f.Proto == flow.Proto && f.RPort == flow.RPort);
            if (existing is not null)
            {
                _recentFlows.Remove(existing);
                existing.Up += flow.Up;
                existing.Down += flow.Down;
                existing.When = now;
                _recentFlows.AddFirst(existing);
            }
            else
            {
                _recentFlows.AddFirst(new LiveFlow(flow.Lan, flow.Remote, flow.Proto, flow.RPort,
                    flow.Up, flow.Down, now));
                while (_recentFlows.Count > RecentFlowCapacity) _recentFlows.RemoveLast();
            }
        }
    }

    /// <summary>Adds bytes to the per-second rate window (Python: <c>flow_rate</c>).</summary>
    public void AddRate(DateTimeOffset now, long bytes)
    {
        if (bytes <= 0) return;
        var second = now.ToUnixTimeSeconds();
        lock (_gate)
        {
            _rateBuckets[second] = _rateBuckets.GetValueOrDefault(second) + bytes;
            // Drop everything older than the window.
            var cutoff = second - RateWindowSeconds;
            foreach (var stale in _rateBuckets.Keys.Where(s => s < cutoff).ToList())
                _rateBuckets.Remove(stale);
        }
    }

    /// <summary>Bits per second over the last minute of the rate window, like the dashboard's live_bps.</summary>
    public double BitsPerSecond
    {
        get
        {
            lock (_gate)
            {
                if (_rateBuckets.Count == 0) return 0;
                var cutoff = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - RateWindowSeconds;
                var recent = _rateBuckets.Where(kv => kv.Key >= cutoff).Sum(kv => kv.Value);
                return recent * 8.0 / 60;
            }
        }
    }

    /// <summary>The recent flows, newest first.</summary>
    public List<LiveFlow> RecentFlows
    {
        get { lock (_gate) return [.. _recentFlows]; }
    }
}

/// <summary>One live flow item, as the ticker and top-talkers panel consume it.</summary>
public sealed class LiveFlow(string lan, string remote, int proto, int rport, long up, long down, DateTimeOffset when)
{
    public string Lan { get; } = lan;
    public string Remote { get; } = remote;
    public int Proto { get; } = proto;
    public int RPort { get; } = rport;
    public long Up { get; set; } = up;
    public long Down { get; set; } = down;
    public DateTimeOffset When { get; set; } = when;

    public long Total => Up + Down;
}