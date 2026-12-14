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
    private readonly Dictionary<long, long> _upBuckets = new();   // unix second -> upload bytes
    private readonly Dictionary<long, long> _downBuckets = new(); // unix second -> download bytes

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

    /// <summary>
    /// Bytes per second for the last 60 seconds, split by direction. The Python collector kept a
    /// deque of (timestamp, bytes) pairs per direction; this is the same window computed from the
    /// per-second buckets, which the dashboard's live WAN panel shows as two numbers.
    /// </summary>
    public (double UpBps, double DownBps) BytesPerSecondByDirection
    {
        get
        {
            lock (_gate)
            {
                if (_upBuckets.Count == 0 && _downBuckets.Count == 0) return (0, 0);
                var cutoff = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - RateWindowSeconds;
                var up = _upBuckets.Where(kv => kv.Key >= cutoff).Sum(kv => kv.Value);
                var down = _downBuckets.Where(kv => kv.Key >= cutoff).Sum(kv => kv.Value);
                return (up * 8.0 / 60, down * 8.0 / 60);
            }
        }
    }

    /// <summary>Records bytes in both direction windows at once. The demo generator uses this.</summary>
    public void AddRateBoth(DateTimeOffset now, long upBytes, long downBytes)
    {
        AddRate(now, upBytes);
        AddRate(now, downBytes);
        AddDirectionalRate(now, upBytes, downBytes);
    }

    /// <summary>
    /// Records bytes into the per-direction rate windows. Called by the flow callback with the
    /// up/down split of each classified flow; the plain <see cref="AddRate"/> window stays
    /// direction-agnostic for the health line.
    /// </summary>
    public void AddDirectionalRate(DateTimeOffset now, long upBytes, long downBytes)
    {
        var second = now.ToUnixTimeSeconds();
        lock (_gate)
        {
            if (upBytes > 0) _upBuckets[second] = _upBuckets.GetValueOrDefault(second) + upBytes;
            if (downBytes > 0) _downBuckets[second] = _downBuckets.GetValueOrDefault(second) + downBytes;
            var cutoff = second - RateWindowSeconds;
            foreach (var stale in _upBuckets.Keys.Where(s => s < cutoff).ToList())
                _upBuckets.Remove(stale);
            foreach (var stale in _downBuckets.Keys.Where(s => s < cutoff).ToList())
                _downBuckets.Remove(stale);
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

    /// <summary>Bytes per second this conversation has averaged over the last 60 seconds of
    /// its lifetime in the window. A flow that just arrived is fast; one that has been quiet
    /// for a minute has decayed to zero. The top-talkers panel sorts on this.</summary>
    public double BytesPerSecond(DateTimeOffset now)
    {
        var age = (now - When).TotalSeconds;
        if (age <= 0) return Total / 60.0; // just arrived: treat as one second of activity
        if (age > 60) return 0;            // older than the window: nothing recent
        return Total / Math.Max(1, age);
    }
}