namespace HomeNetworkMonitor.Ingest;

/// <summary>
/// Classifies decoded flows into (LAN device, remote host) pairs and accumulates them into the
/// traffic tables, with rollups per minute, hour and day. Port of <c>app/flows.py</c>
/// (classify + TrafficAgg) with one deliberate change: raw retention is unlimited, by the
/// owner's decision - minute rows are never deleted. The rollup folds them into the hourly and
/// daily rows and marks them folded, so the totals are never double-counted.
/// </summary>
public sealed class TrafficAggregator
{
    private readonly Database.Store _store;
    private readonly GeoIp _geo;
    private readonly Dictionary<MinuteKey, Pending> _pending = new();
    private readonly HashSet<string> _knownRemotes;
    private readonly object _gate = new();

    /// <summary>When the last flow was accepted, or null. Shown on the health page.</summary>
    public DateTimeOffset? LastFlow { get; private set; }

    /// <summary>
    /// Fires once per record, right after it lands in a pending bucket. The tests use it as the
    /// "the receive loop has processed this datagram" signal, so a wait on the database is a
    /// wait on a real event, not on a clock.
    /// </summary>
    public event Action<FlowRecord>? OnRecord;

    public TrafficAggregator(Database.Store store, GeoIp geo)
    {
        _store = store;
        _geo = geo;
        _knownRemotes = new HashSet<string>(
            store.Query<string[]>("SELECT ip FROM remotes;", rows =>
            {
                var ips = new List<string>();
                while (rows.Read()) ips.Add(rows.GetString(0));
                return ips.ToArray();
            }) ?? []);
    }

    /// <summary>
    /// Adds one decoded record. Returns the classified pair, or null when neither side is a
    /// LAN device talking to a public host (router-to-router chatter, both-private, etc.).
    /// </summary>
    public FlowClassification? Add(FlowRecord record, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(record);
        var classified = Classify(record);
        if (classified is null) return null;
        var (lan, remote, rport, up, down, packets) = classified.Value;

        // Only TCP and UDP keep a port; everything else aggregates on the port-0 bucket.
        if (record.Proto != 6 && record.Proto != 17) rport = 0;
        var minute = now.ToUnixTimeSeconds() / 60 * 60;

        lock (_gate)
        {
            var key = new MinuteKey(minute, lan, remote, record.Proto, rport);
            if (_pending.TryGetValue(key, out var pending))
            {
                pending.Up += up;
                pending.Down += down;
                pending.Packets += packets;
                pending.Flows++;
            }
            else
            {
                _pending[key] = new Pending(up, down, packets, 1);
            }

            if (_knownRemotes.Add(remote))
            {
                var geo = _geo.Lookup(remote);
                // A lookup that finds nothing (no GeoIP files yet, or an address they do not
                // cover) never blanks what the row already holds - the demo's seeded places, or
                // an imported row the set above did not know about.
                _store.Execute("""
                    INSERT INTO remotes (ip, cc, country, city, lat, lon, asn, org)
                    VALUES (@ip, @cc, @country, @city, @lat, @lon, @asn, @org)
                    ON CONFLICT(ip) DO UPDATE SET
                        cc = COALESCE(excluded.cc, remotes.cc), country = COALESCE(excluded.country, remotes.country),
                        city = COALESCE(excluded.city, remotes.city), lat = COALESCE(excluded.lat, remotes.lat),
                        lon = COALESCE(excluded.lon, remotes.lon), asn = COALESCE(excluded.asn, remotes.asn),
                        org = COALESCE(excluded.org, remotes.org)
                    """,
                    ("@ip", remote), ("@cc", geo.Cc), ("@country", geo.Country), ("@city", geo.City),
                    ("@lat", geo.Lat), ("@lon", geo.Lon), ("@asn", geo.Asn), ("@org", geo.Org));
            }
        }

        LastFlow = now;
        // The record is in a pending bucket; tell anyone waiting for it (the tests).
        OnRecord?.Invoke(record);
        return new FlowClassification(lan, remote, rport, record.Proto, up, down);
    }

    /// <summary>
    /// Writes the pending minute buckets into <c>traffic</c>. Called about once a second by the
    /// ingest loop, like the Python flusher.
    /// </summary>
    public void Flush()
    {
        List<KeyValuePair<MinuteKey, Pending>> snapshot;
        lock (_gate)
        {
            if (_pending.Count == 0) return;
            snapshot = [.. _pending];
            _pending.Clear();
        }
        foreach (var (key, pending) in snapshot)
        {
            _store.Execute("""
                INSERT INTO traffic (t, lan, remote, proto, rport, up, down, pkts, flows)
                VALUES (@t, @lan, @remote, @proto, @rport, @up, @down, @pkts, @flows)
                ON CONFLICT (t, lan, remote, proto, rport) DO UPDATE SET
                    up = up + excluded.up, down = down + excluded.down,
                    pkts = pkts + excluded.pkts, flows = flows + excluded.flows
                """,
                ("@t", key.Minute), ("@lan", key.Lan), ("@remote", key.Remote),
                ("@proto", key.Proto), ("@rport", key.Rport),
                ("@up", pending.Up), ("@down", pending.Down),
                ("@pkts", pending.Packets), ("@flows", pending.Flows));
        }
    }

    /// <summary>
    /// Folds minute rows older than <paramref name="olderThan"/> into <c>traffic_h</c>, then
    /// hourly rows older than <paramref name="dailyCutoff"/> into <c>traffic_d</c>. Raw
    /// retention is unlimited (the owner's call): minute rows are NEVER deleted - each fold
    /// sums the unfolded rows and marks them folded (traffic.folded = 1) so a second run adds
    /// nothing. Hourly rows are the same idea at the day boundary: the daily fold sums every
    /// hourly row whose day is complete, marks it folded, and the hourly rows stay too.
    /// </summary>
    public void Rollup(DateTimeOffset now, TimeSpan? olderThan = null, TimeSpan? dailyCutoff = null)
    {
        var hourCutoff = now - (olderThan ?? TimeSpan.FromHours(48));
        var dayCutoff = now - (dailyCutoff ?? TimeSpan.FromDays(7));

        // The Python collector floors both cutoffs to hour/day boundaries, so the fold never
        // eats into a partially elapsed hour or day. Floor here too: a raw cutoff lands
        // mid-hour and would fold the current hour's early minutes into a half-summed hour row.
        var hourCutoffSec = hourCutoff.ToUnixTimeSeconds() / 3600 * 3600;
        var dayCutoffSec = dayCutoff.ToUnixTimeSeconds() / 86400 * 86400;

        // Fold 1: unfolded minute rows older than the floored hour cutoff, summed into their
        // hour bucket. The mark happens in the same statement set, so a row is never summed
        // twice even if two folds race.
        _store.Execute("""
            INSERT INTO traffic_h (t, lan, remote, proto, rport, up, down, pkts, flows)
            SELECT (t / 3600) * 3600, lan, remote, proto, rport,
                   SUM(up), SUM(down), SUM(pkts), SUM(flows)
            FROM traffic WHERE t < @cutoff AND folded = 0
            GROUP BY (t / 3600) * 3600, lan, remote, proto, rport
            ON CONFLICT (t, lan, remote, proto, rport) DO UPDATE SET
                up = up + excluded.up, down = down + excluded.down,
                pkts = pkts + excluded.pkts, flows = flows + excluded.flows
            """, ("@cutoff", hourCutoffSec));
        _store.Execute("UPDATE traffic SET folded = 1 WHERE t < @cutoff AND folded = 0;",
            ("@cutoff", hourCutoffSec));

        // Fold 2: hourly rows whose DAY is complete (t < dayCutoffSec) and not yet folded,
        // summed into their day bucket. The hour rows are kept; only the flag changes.
        _store.Execute("""
            INSERT INTO traffic_d (t, lan, remote, proto, rport, up, down, pkts, flows)
            SELECT (t / 86400) * 86400, lan, remote, proto, rport,
                   SUM(up), SUM(down), SUM(pkts), SUM(flows)
            FROM traffic_h WHERE t < @cutoff AND folded = 0
            GROUP BY (t / 86400) * 86400, lan, remote, proto, rport
            ON CONFLICT (t, lan, remote, proto, rport) DO UPDATE SET
                up = up + excluded.up, down = down + excluded.down,
                pkts = pkts + excluded.pkts, flows = flows + excluded.flows
            """, ("@cutoff", dayCutoffSec));
        _store.Execute("UPDATE traffic_h SET folded = 1 WHERE t < @cutoff AND folded = 0;",
            ("@cutoff", dayCutoffSec));
    }

    /// <summary>
    /// Splits one record into (lan, remote, remote port, up bytes, down bytes, packets), or null
    /// when the pair is not a LAN device talking to the public internet. Port of classify().
    /// </summary>
    public static (string Lan, string Remote, int RPort, long Up, long Down, long Packets)? Classify(FlowRecord record)
    {
        var src = record.Src;
        var dst = record.Dst;
        if (src is null || dst is null) return null;
        var octets = record.Octets;
        var reverse = record.RevOctets;
        var packets = record.Packets + record.RevPackets;

        if (SyslogParser.IsLocal(src) && SyslogParser.IsPublic(dst))
            return (src, dst, record.Dport, octets, reverse, packets);
        if (SyslogParser.IsPublic(src) && SyslogParser.IsLocal(dst))
            return (dst, src, record.Sport, reverse, octets, packets);
        return null;
    }

    private readonly record struct MinuteKey(long Minute, string Lan, string Remote, int Proto, int Rport);

    private sealed class Pending(long up, long down, long packets, long flows)
    {
        public long Up { get; set; } = up;
        public long Down { get; set; } = down;
        public long Packets { get; set; } = packets;
        public long Flows { get; set; } = flows;
    }
}

/// <summary>One classified flow, as the live ticker and the stats endpoints consume it.</summary>
public sealed record FlowClassification(
    string Lan, string Remote, int RPort, int Proto, long Up, long Down);