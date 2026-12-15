using HomeNetworkMonitor.Database;
namespace HomeNetworkMonitor.Ingest;

/// <summary>
/// Synthetic data for demo mode: the dashboard seen without production, exactly as the Python
/// collector's DEMO mode did. Everything here is invented - fake names, fake MACs on the
/// AA:BB:CC:00:00:xx block, fake IPs on 192.168.50.x and on public ranges that never route to
/// anything real. Demo mode writes ONLY to the throwaway database the console run was started
/// with; it never touches the production store, the container or the router.
///
/// What the generator does, mirroring the Python demo:
///   - seeds 30 days of traffic history (minute, hourly and daily rows) so the timeline and the
///     24h/7d/30d breakdowns are not empty on first paint;
///   - seeds the device inventory with fake devices, some online, some not, so "devices online"
///     and "new and returning" have something to show;
///   - seeds a few firewall events and router events;
///   - then keeps generating: a fake router poll every few seconds (two WANs, ten clients),
///     live flows into the aggregator and the live state, and occasional syslog events.
///
/// The generator is a plain object with a Start/Stop pair so the service owns its lifetime and
/// the tests can drive it deterministically.
/// </summary>
public sealed class DemoData : IDisposable
{
    /// <summary>Fake clients: (name, connection type, essid, base kbps). Invented names only.</summary>
    private static readonly (string Name, string Type, string? Essid, double BaseKbps)[] Clients =
    [
        ("Desk-Top", "ethernet", null, 900),
        ("Media-Server", "ethernet", null, 2500),
        ("Linux-Box", "ethernet", null, 300),
        ("Living-Room-TV", "wireless", "Home", 6000),
        ("Phone-One", "wireless", "Home", 400),
        ("Phone-Two", "wireless", "Home", 250),
        ("Doorbell", "wireless", "Home-IoT", 120),
        ("Printer", "wireless", "Home-IoT", 5),
        ("Thermostat", "wireless", "Home-IoT", 3),
        ("Laptop", "wireless", "Home", 800),
    ];

    /// <summary>Fake destinations: (ip, port, proto, weight, size multiplier). Public ranges
    /// borrowed from the Python demo table; none of them is a real host the demo talks to.</summary>
    private static readonly (string Ip, int Port, int Proto, int Weight, double Mult)[] Destinations =
    [
        ("45.57.40.1", 443, 6, 6, 40), ("198.38.120.130", 443, 6, 3, 40), ("142.250.80.46", 443, 17, 8, 6),
        ("172.217.12.110", 443, 6, 5, 3), ("104.16.132.229", 443, 6, 6, 1), ("52.94.236.248", 443, 6, 4, 1),
        ("13.107.42.14", 443, 6, 5, 1.5), ("20.190.159.0", 443, 6, 3, 0.4), ("17.253.144.10", 443, 6, 4, 2),
        ("157.240.229.35", 443, 6, 4, 2), ("23.215.0.136", 443, 6, 4, 3), ("140.82.112.3", 443, 6, 2, 0.5),
        ("160.79.104.10", 443, 6, 2, 0.3), ("151.101.1.140", 443, 6, 3, 1), ("149.154.167.51", 443, 6, 2, 0.3),
        ("31.13.71.36", 443, 6, 2, 1), ("185.199.108.153", 443, 6, 1, 0.3), ("155.133.248.34", 27015, 17, 2, 4),
        ("8.8.8.8", 53, 17, 3, 0.01), ("1.1.1.1", 853, 6, 2, 0.01), ("162.159.200.1", 123, 17, 1, 0.001),
        ("54.230.10.12", 443, 6, 3, 2), ("34.120.208.123", 443, 6, 2, 0.5), ("185.60.216.35", 443, 6, 1, 0.5),
        ("194.132.197.147", 443, 6, 1, 1), ("103.10.124.1", 27017, 17, 1, 0.2), ("91.198.174.192", 443, 6, 1, 0.2),
        ("212.82.100.150", 443, 6, 1, 0.1), ("49.51.233.10", 443, 6, 1, 0.1), ("200.147.67.142", 443, 6, 1, 0.05),
    ];

    /// <summary>Fake geolocation for the demo destinations: (cc, country, city, lat, lon, org).
    /// Coordinates are the real cities' - the map needs somewhere to draw - but the orgs are
    /// invented and no lookup is performed.</summary>
    private static readonly Dictionary<string, (string Cc, string Country, string City, double Lat, double Lon, string Org)> Geo =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["45.57.40.1"] = ("US", "United States", "Ashburn", 39.04, -77.49, "Demo Cloud"),
            ["198.38.120.130"] = ("US", "United States", "Dallas", 32.78, -96.80, "Demo CDN"),
            ["142.250.80.46"] = ("US", "United States", "Mountain View", 37.39, -122.08, "Demo Search"),
            ["172.217.12.110"] = ("US", "United States", "Los Angeles", 34.05, -118.24, "Demo Video"),
            ["104.16.132.229"] = ("US", "United States", "San Francisco", 37.77, -122.42, "Demo Edge"),
            ["52.94.236.248"] = ("US", "United States", "Seattle", 47.61, -122.33, "Demo Storage"),
            ["13.107.42.14"] = ("US", "United States", "Redmond", 47.67, -122.12, "Demo Office"),
            ["20.190.159.0"] = ("US", "United States", "Boydton", 36.67, -78.39, "Demo Mail"),
            ["17.253.144.10"] = ("US", "United States", "Cupertino", 37.32, -122.03, "Demo Phones"),
            ["157.240.229.35"] = ("IE", "Ireland", "Dublin", 53.35, -6.26, "Demo Social"),
            ["23.215.0.136"] = ("US", "United States", "New York", 40.71, -74.01, "Demo News"),
            ["140.82.112.3"] = ("DE", "Germany", "Frankfurt", 50.11, 8.68, "Demo Code"),
            ["160.79.104.10"] = ("US", "United States", "New York", 40.71, -74.01, "Demo Docs"),
            ["151.101.1.140"] = ("US", "United States", "San Jose", 37.34, -121.89, "Demo CDN"),
            ["149.154.167.51"] = ("GB", "United Kingdom", "London", 51.51, -0.13, "Demo Chat"),
            ["31.13.71.36"] = ("IE", "Ireland", "Dublin", 53.35, -6.26, "Demo Social"),
            ["185.199.108.153"] = ("NL", "Netherlands", "Amsterdam", 52.37, 4.90, "Demo Pages"),
            ["155.133.248.34"] = ("SE", "Sweden", "Stockholm", 59.33, 18.07, "Demo Games"),
            ["8.8.8.8"] = ("US", "United States", "Ashburn", 39.04, -77.49, "Demo DNS"),
            ["1.1.1.1"] = ("AU", "Australia", "Sydney", -33.87, 151.21, "Demo DNS"),
            ["162.159.200.1"] = ("US", "United States", "Chicago", 41.88, -87.63, "Demo Time"),
            ["54.230.10.12"] = ("US", "United States", "Ashburn", 39.04, -77.49, "Demo Cloud"),
            ["34.120.208.123"] = ("US", "United States", "Kansas City", 39.10, -94.58, "Demo Cloud"),
            ["185.60.216.35"] = ("IE", "Ireland", "Dublin", 53.35, -6.26, "Demo Social"),
            ["194.132.197.147"] = ("DE", "Germany", "Berlin", 52.52, 13.40, "Demo Code"),
            ["103.10.124.1"] = ("SG", "Singapore", "Singapore", 1.35, 103.82, "Demo Games"),
            ["91.198.174.192"] = ("NL", "Netherlands", "Amsterdam", 52.37, 4.90, "Demo Pages"),
            ["212.82.100.150"] = ("GB", "United Kingdom", "London", 51.51, -0.13, "Demo Search"),
            ["49.51.233.10"] = ("SG", "Singapore", "Singapore", 1.35, 103.82, "Demo Cloud"),
            ["200.147.67.142"] = ("BR", "Brazil", "Sao Paulo", -23.55, -46.63, "Demo Media"),
        };

    private readonly Database.Store _store;
    private readonly TrafficAggregator _traffic;
    private readonly LiveState _live;
    private readonly DeviceInventory _inventory;
    private readonly EventStore _events;
    private readonly TimeProvider _clock;
    private readonly Random _random = new(20261213); // fixed seed: the demo looks the same every run
    private CancellationTokenSource? _stop;
    private Task? _loop;

    /// <summary>Where the demo puts "home" on the map: the same spot the Python demo used
    /// (28.3, -81.6). Invented coordinates, no real address.</summary>
    public static (double Lat, double Lon) Home { get; } = (28.3, -81.6);

    /// <summary>The fake WAN public IP the demo shows. An example residential address, never
    /// routed anywhere; the Python demo used the same trick.</summary>
    public const string WanIp = "73.211.14.88";

    /// <summary>The throwaway admin password demo mode seeds into a database that has no admin
    /// yet, so the demo can be signed into. It is a placeholder in a database that lives only in
    /// the demo run's data directory - never used anywhere else, and never a real credential.
    /// The runbook tells you to type it.</summary>
    public const string DemoAdminPassword = "demo-only-not-real-123";

    public DemoData(Database.Store store, TrafficAggregator traffic, LiveState live,
                    DeviceInventory inventory, EventStore events, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        _store = store;
        _traffic = traffic;
        _live = live;
        _inventory = inventory;
        _events = events;
    }

    /// <summary>Seeds the history once (idempotent: a second call sees the rows and skips),
    /// then starts the background generator. Call once.</summary>
    public void Start()
    {
        if (_loop is not null) return;
        Seed();
        _stop = new CancellationTokenSource();
        _loop = Task.Run(() => LoopAsync(_stop.Token));
    }

    public void Stop()
    {
        _stop?.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(5)); } catch { /* shutting down */ }
        _loop = null;
        _stop?.Dispose();
        _stop = null;
    }

    // ---------------------------------------------------------------- seeding

    /// <summary>
    /// The instant the seed ran. Tests that build a snapshot right after seeding measure their
    /// window from this, not from their own now: a slow machine can spend seconds between the
    /// seed and the build, and a window measured from the build's now can miss the newest row.
    /// Zero until a seed has run.
    /// </summary>
    public DateTimeOffset SeededAt { get; private set; }

    /// <summary>
    /// Seeds 30 days of history and the inventory. Idempotent: when the traffic table already
    /// holds rows the seed is skipped, so restarting the console run does not double the data.
    /// </summary>
    public void Seed()
    {
        var existing = _store.Query("SELECT COUNT(*) FROM traffic;", r => { r.Read(); return r.GetInt64(0); });
        if (existing > 0) return;
        // One moment for the whole seed: each step reading the clock on its own could land on
        // either side of an hour or a day, and the steps would disagree about "now".
        SeededAt = _clock.GetUtcNow();
        SeedDevices(SeededAt);
        SeedRemotes();
        SeedTraffic(SeededAt);
        SeedEvents(SeededAt);
    }

    /// <summary>
    /// Seeds the device inventory: ten fake devices, keyed by fake MACs, with staggered first
    /// sightings. Two are genuinely "new" (first seen today) and the rest have been steady. Two
    /// more are "returning" (first seen weeks ago, seen again a few days ago, gone since): they
    /// are NOT in the poller's client list, so the poll's fold never touches their last_seen.
    /// The timestamps are ISO-8601 round-trip ("O") strings, the same form every other writer of
    /// these columns uses, because the dashboard reads them back as unix seconds.
    /// </summary>
    public void SeedDevices(DateTimeOffset? at = null)
    {
        var now = at ?? _clock.GetUtcNow();

        for (var i = 0; i < Clients.Length; i++)
        {
            var (name, _, _, _) = Clients[i];
            var mac = DemoMac(i);
            var ip = DemoIp(i);
            var firstSeen = i == 6 ? now.AddHours(-3)                        // new: first seen today
                          : i == 8 ? now.AddHours(-6)                        // new: first seen today
                          : now.AddDays(-(30 - i));                          // staggered first sightings
            var lastSeen = i is 6 or 8 ? now.AddHours(-1)                    // new: seen recently
                         : now.AddMinutes(-_random.Next(1, 120));            // steady: seen recently
            _store.Execute("""
                INSERT INTO devices (mac, name, vendor, first_seen, last_seen, online)
                VALUES (@mac, @name, @vendor, @first, @last, 1)
                """,
                ("@mac", mac), ("@name", name), ("@vendor", DemoVendor(i)),
                ("@first", firstSeen.ToString("O")), ("@last", lastSeen.ToString("O")));
            _store.Execute("""
                INSERT INTO device_ips (mac, ip, first_seen, last_seen) VALUES (@mac, @ip, @first, @last)
                """,
                ("@mac", mac), ("@ip", ip),
                ("@first", firstSeen.ToString("O")), ("@last", lastSeen.ToString("O")));
        }

        // Two devices outside the poller's client list: first seen weeks ago, seen again three
        // days ago, gone since. The poller's fold never touches them, so they keep the last_seen
        // written here and stay "returning" on the panel.
        for (var i = 10; i <= 11; i++)
        {
            _store.Execute("""
                INSERT INTO devices (mac, name, vendor, first_seen, last_seen, online)
                VALUES (@mac, @name, @vendor, @first, @last, 0)
                """,
                ("@mac", DemoMac(i)), ("@name", i == 10 ? "Old-Tablet" : "Spare-Phone"),
                ("@vendor", DemoVendor(i)),
                ("@first", now.AddDays(-20).ToString("O")),
                ("@last", now.AddDays(-3).ToString("O")));
        }

        // The fake router reports every client, so every client device is online.
        _inventory.ApplyClients(Poll().Clients, now);
    }

    /// <summary>Seeds the fake destinations with their fake geolocation, so the country/org/
    /// service breakdowns and the map have data without any mmdb lookup.</summary>
    public void SeedRemotes()
    {
        foreach (var (ip, _, _, _, _) in Destinations)
        {
            if (!Geo.TryGetValue(ip, out var geo)) continue;
            _store.Execute("""
                INSERT OR REPLACE INTO remotes (ip, cc, country, city, lat, lon, asn, org)
                VALUES (@ip, @cc, @country, @city, @lat, @lon, @asn, @org)
                """,
                ("@ip", ip), ("@cc", geo.Cc), ("@country", geo.Country), ("@city", geo.City),
                ("@lat", geo.Lat), ("@lon", geo.Lon), ("@asn", (long)(_random.Next(1000, 65000))),
                ("@org", geo.Org));
        }
    }

    /// <summary>Seeds 30 days of minute traffic and folds it into hourly and daily rows with the
    /// production rollup.</summary>
    public void SeedTraffic(DateTimeOffset? at = null)
    {
        var now = at ?? _clock.GetUtcNow();
        var nowSec = now.ToUnixTimeSeconds();
        var weights = Destinations.Select(d => (double)d.Weight).ToArray();
        var totalWeight = weights.Sum();
        var deviceWeights = new double[] { 9.0, 3.0, 2.0, 1.5, 0.8, 0.6, 0.3, 0.5, 0.05, 0.02 };
        var deviceTotal = deviceWeights.Sum();
        _store.InTransaction(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO traffic (t, lan, remote, proto, rport, up, down, pkts, flows)
                VALUES (@t, @lan, @remote, @proto, @rport, @up, @down, @pkts, 1)
                ON CONFLICT (t, lan, remote, proto, rport) DO UPDATE SET
                    up = up + excluded.up, down = down + excluded.down,
                    pkts = pkts + excluded.pkts, flows = flows + excluded.flows
                """;
            var tParam = command.Parameters.Add("@t", Microsoft.Data.Sqlite.SqliteType.Integer);
            var lanParam = command.Parameters.Add("@lan", Microsoft.Data.Sqlite.SqliteType.Text);
            var remoteParam = command.Parameters.Add("@remote", Microsoft.Data.Sqlite.SqliteType.Text);
            var protoParam = command.Parameters.Add("@proto", Microsoft.Data.Sqlite.SqliteType.Integer);
            var portParam = command.Parameters.Add("@rport", Microsoft.Data.Sqlite.SqliteType.Integer);
            var upParam = command.Parameters.Add("@up", Microsoft.Data.Sqlite.SqliteType.Integer);
            var downParam = command.Parameters.Add("@down", Microsoft.Data.Sqlite.SqliteType.Integer);
            var pktsParam = command.Parameters.Add("@pkts", Microsoft.Data.Sqlite.SqliteType.Integer);
            for (var minute = 0; minute < 30 * 24 * 60; minute++)
            {
                var t = nowSec - (30 * 24 * 60 - minute) * 60;
                // Busy hours (evening) carry more traffic than the middle of the night.
                var hourOfDay = (int)(t % 86400) / 3600;
                var dayFactor = hourOfDay >= 18 || (hourOfDay >= 7 && hourOfDay <= 9) ? 1.8 : 0.5;
                var conversations = _random.Next(2, 6);
                for (var c = 0; c < conversations; c++)
                {
                    var lan = PickDevice(deviceWeights, deviceTotal);
                    var (destIp, port, proto, _, mult) = PickWeightedDest(weights, totalWeight);
                    var down = (long)(Exponential(400_000 * mult) * dayFactor) + 200;
                    var up = (long)(down * (0.02 + _random.NextDouble() * 0.13)) + 100;
                    tParam.Value = t / 60 * 60;
                    lanParam.Value = DemoIp(lan);
                    remoteParam.Value = destIp;
                    protoParam.Value = proto;
                    portParam.Value = port;
                    upParam.Value = up;
                    downParam.Value = down;
                    pktsParam.Value = up / 900 + down / 1200 + 1;
                    command.ExecuteNonQuery();
                }
            }
        });

        // Fold the minute rows into hourly and daily rows with the production rollup. The
        // cutoffs mirror IngestHost's hourly pass: everything older than 48h folds hourly,
        // everything whose day is complete folds daily.
        _traffic.Rollup(now, olderThan: TimeSpan.FromHours(48), dailyCutoff: TimeSpan.FromDays(7));
    }

    /// <summary>Seeds a few firewall denies and router messages, spread over the last day.</summary>
    public void SeedEvents(DateTimeOffset? at = null)
    {
        var nowSec = (at ?? _clock.GetUtcNow()).ToUnixTimeSeconds();
        for (var i = 0; i < 40; i++)
        {
            var t = nowSec - _random.Next(0, 86400);
            var (srcIp, dpt) = DeniedExample();
            _store.Execute("""
                INSERT INTO events (t, kind, severity, action, direction, conn, src, dst, proto, spt, dpt, message)
                VALUES (@t, 'fw', NULL, 'Denied', 'in', 'wan', @src, @dst, @proto, @spt, @dpt, NULL)
                """,
                ("@t", t), ("@src", srcIp), ("@dst", WanIp), ("@proto", "TCP"),
                ("@spt", _random.Next(1024, 65535)), ("@dpt", dpt));
        }
        _store.Execute("""
            INSERT INTO events (t, kind, severity, message) VALUES
                (@t1, 'event', 5, 'WAN 1 connected'),
                (@t2, 'event', 6, 'Firmware check: up to date');
            """,
            ("@t1", nowSec - 3600), ("@t2", nowSec - 7200));
    }

    // ---------------------------------------------------------------- the live loop

    private async Task LoopAsync(CancellationToken cancellation)
    {
        var tick = 0;
        while (!cancellation.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(5), cancellation); }
            catch (OperationCanceledException) { break; }
            tick++;

            // Live flows: a few conversations per tick, into the aggregator and the live state.
            for (var i = 0; i < _random.Next(1, 4); i++) AddLiveFlow();

            // Syslog-ish events every ~40 ticks, like the Python demo's periodic messages.
            if (tick % 40 == 0)
            {
                var (srcIp, dpt) = DeniedExample();
                _events.Add(new SyslogEntry
                {
                    Kind = "fw", ReceivedAt = DateTimeOffset.UtcNow, Action = "Denied", Direction = "in",
                    Conn = "wan", Src = srcIp, Dst = WanIp, Proto = "TCP",
                    Spt = _random.Next(1024, 65535), Dpt = dpt,
                });
            }
        }
    }

    /// <summary>One live conversation: picks a device and a destination, writes the flow
    /// through the aggregator (so the minute rows keep growing) and records it in the live
    /// state (so top talkers and the ticker move).</summary>
    public void AddLiveFlow()
    {
        var weights = Destinations.Select(d => (double)d.Weight).ToArray();
        var totalWeight = weights.Sum();
        var deviceWeights = new double[] { 9.0, 3.0, 2.0, 1.5, 0.8, 0.6, 0.3, 0.5, 0.05, 0.02 };
        var deviceTotal = deviceWeights.Sum();
        var lanIndex = PickDevice(deviceWeights, deviceTotal);
        var (destIp, port, proto, _, mult) = PickWeightedDest(weights, totalWeight);
        var down = (long)(Exponential(400_000 * mult)) + 200;
        var up = (long)(down * (0.02 + _random.NextDouble() * 0.13)) + 100;
        var now = DateTimeOffset.UtcNow;

        var record = new FlowRecord
        {
            Src = DemoIp(lanIndex), Dst = destIp,
            Sport = _random.Next(30000, 65000), Dport = port, Proto = proto,
            Octets = up, Packets = (int)(up / 900 + 1), RevOctets = down, RevPackets = (int)(down / 1200 + 1),
        };
        _traffic.Add(record, now);
        var classified = TrafficAggregator.Classify(record);
        if (classified is not null)
        {
            var (lan, remote, rport, u, d, _) = classified.Value;
            _live.AddFlow(new FlowClassification(lan, remote, rport, record.Proto, u, d), now);
            _live.AddRateBoth(now, u, d);
        }
    }

    /// <summary>
    /// One fake router poll: two WANs and the ten clients, with speeds that wander around
    /// their bases. The dashboard's live WAN panel and devices-online list read this through
    /// the same <see cref="RouterState"/> a real poll produces.
    /// </summary>
    /// <summary>
    /// A synthetic reading of one demo radio link: a 150-metre 5 GHz hop, signal wandering a few
    /// dB with the time of day, the far end of radio B on a 100 Mbps switch port so the tab's
    /// warning has something to show. Deterministic in <paramref name="t"/>.
    /// </summary>
    public static (RadioSample Local, RadioSample? Remote) LinkReading(string radio, long t)
    {
        var phase = (t % 86400) / 86400.0 * 2 * Math.PI;
        var offset = radio == "a" ? 0 : 6;
        double Wobble(double amp, int salt) => Math.Round(amp * Math.Sin(phase + salt) + amp / 3 * Math.Sin(t / 977.0 + salt), 1);
        var busy = 0.5 + 0.5 * Math.Sin(phase - 1.2);
        RadioSample End(string end, double signal, double noise, double capacity, int eth) => new(
            t, radio, end, "demo", signal + Wobble(2.5, end.Length), noise + Wobble(1, end.Length + 3),
            Math.Clamp(92 + Wobble(6, 5), 0, 100), capacity + Wobble(40000, 7),
            Math.Round(capacity * 0.08 * busy + 2000, 0), Math.Round(capacity * 0.01 * busy + 300, 0),
            "MCS 9 x2", "MCS 8 x2", 5500 + offset * 10, 80, 150 + offset, 264888 + t % 100000, eth);
        return (End("local", -59 - offset, -89, 560000, 1000), End("remote", -58 - offset, -90, 640000, radio == "b" ? 100 : 1000));
    }

    /// <summary>The demo radios' details for the PTP Link cards: invented model, firmware and
    /// counters; documentation-range MACs (02:00:5E is the documentation OUI).</summary>
    public static Core.RadioInfo LinkInfo(string radio, long t)
    {
        var n = radio == "a" ? 1 : 2;
        var busy = 0.5 + 0.5 * Math.Sin((t % 86400) / 86400.0 * 2 * Math.PI - 1.2);
        Core.RadioEndInfo End(bool local) => new()
        {
            Model = "Demo PTP 5AC", Firmware = local ? "v8.7.18" : "WA.ar934x.v8.7.18",
            NetworkMode = "bridge", WirelessMode = local ? "ap-ptp" : "sta-ptp",
            TxPowerDbm = local ? 14 : 13, CinrDb = local ? 31 : 30,
            CpuPercent = Math.Round((local ? 8 : 3) + 6 * busy, 1), MemoryPercent = local ? 74 : 64,
            Security = local ? "WPA2" : null, LatencyMs = local ? 1 : null,
            ChainDbm = local ? [-61, -63] : [-60, -62], ExpectedRxRate = local ? "MCS 9" : null,
            CableSnrDb = 30,
            TxBytes = 5_000_000_000L + t % 1_000_000 * 1000, RxBytes = 200_000_000_000L + t % 1_000_000 * 40_000,
            CableLengthM = local ? 18 : 14,
            Mac = $"02:00:5E:10:0{n}:{(local ? "A2" : "B2")}",
        };
        return new Core.RadioInfo
        {
            Radio = radio, T = t, Ssid = $"DemoLink-{radio.ToUpperInvariant()}",
            AirtimePercent = Math.Round(10 + 40 * busy, 1), Local = End(true), Remote = End(false),
        };
    }

    /// <summary>Thirty days of link history for both demo radios, every ten minutes.</summary>
    public void SeedLink(DateTimeOffset now)
    {
        var end = now.ToUnixTimeSeconds() / 600 * 600;
        foreach (var radio in new[] { "a", "b" })
            for (var t = end - 30L * 86400; t <= end; t += 600)
            {
                var (local, remote) = LinkReading(radio, t);
                _store.AddRadioSample(local);
                if (remote is not null) _store.AddRadioSample(remote);
            }
    }

    /// <summary>
    /// A day of per-minute speeds for the ten demo clients, the shape the router poll leaves in
    /// device_rates, so the device panel's 1-hour and 24-hour charts have something to draw. Busy
    /// in the evening, quiet at night, like the seeded traffic. Skipped when the table already
    /// holds rows older than an hour - a restart. The newest minutes do not count: the poller
    /// may have written its first minute before this runs.
    /// </summary>
    public void SeedDeviceRates(DateTimeOffset now)
    {
        var existing = _store.Query("SELECT COUNT(*) FROM device_rates WHERE t < @before;",
            r => { r.Read(); return r.GetInt64(0); }, ("@before", now.ToUnixTimeSeconds() - 3600));
        if (existing > 0) return;
        var end = now.ToUnixTimeSeconds() / 60 * 60;
        for (var t = end - 86400; t < end; t += 60)
        {
            var hourOfDay = (int)(t % 86400) / 3600;
            var dayFactor = hourOfDay >= 18 || (hourOfDay >= 7 && hourOfDay <= 9) ? 1.6 : 0.4;
            var rows = new List<(string, double, double)>();
            for (var i = 0; i < Clients.Length; i++)
            {
                var (_, _, _, baseKbps) = Clients[i];
                var spike = (t / 300 + i) % 9 == 0 ? 3.0 : 1.0;
                var d = Math.Max(0, Gaussian(baseKbps, baseKbps * 0.4)) * dayFactor * spike;
                rows.Add((DemoMac(i), d, d * (0.05 + _random.NextDouble() * 0.2)));
            }
            _store.AddDeviceRates(t, rows);
        }
    }

    public RouterState Poll()
    {
        var tick = Environment.TickCount / 5000;
        var clients = new List<ClientInfo>(Clients.Length);
        var down = 0.0;
        var up = 0.0;
        for (var i = 0; i < Clients.Length; i++)
        {
            var (name, type, essid, baseKbps) = Clients[i];
            var spike = (tick / 8 + i) % 7 == 0 ? 3.0 : 1.0; // occasional burst, like the Python demo
            var d = Math.Max(0, Gaussian(baseKbps, baseKbps * 0.5)) * spike;
            var u = d * (0.05 + _random.NextDouble() * 0.25);
            down += d;
            up += u;
            clients.Add(new ClientInfo
            {
                Ip = DemoIp(i), Name = name, Mac = DemoMac(i), Type = type, Essid = essid,
                Active = true, DownKbps = Math.Round(d, 1), UpKbps = Math.Round(u, 1),
                Signal = type == "wireless" ? _random.Next(-70, -35) : null,
            });
        }
        clients.Sort((a, b) => (b.DownKbps + b.UpKbps).CompareTo(a.DownKbps + a.UpKbps));

        // The router's own per-WAN rate: every client rides WAN 1, so the WAN sum equals the
        // client sum exactly. The Total card reads this, the per-WAN cards read the same
        // numbers - the two cards can never disagree.
        return new RouterState
        {
            Ok = true,
            Updated = DateTimeOffset.UtcNow,
            Wan =
            [
                new WanStatus { Id = 1, Name = "WAN 1 · Cable", Status = "Connected", Led = "green",
                    Ip = WanIp, Type = "ethernet", Uptime = 86400 * 3 + tick * 5, Enable = true, Priority = 1,
                    DownKbps = Math.Round(down, 1), UpKbps = Math.Round(up, 1) },
                new WanStatus { Id = 2, Name = "WAN 2 · LTE backup", Status = "Standby", Led = "yellow",
                    Ip = null, Type = "cellular", Uptime = null, Enable = true, Priority = 2 },
            ],
            Clients = clients,
            DownKbps = Math.Round(down, 1),
            UpKbps = Math.Round(up, 1),
            // The router's own total: the sum of the WAN rates above. Same numbers as the
            // per-WAN cards, so the Total card and the cards can never disagree.
            WanDownKbps = Math.Round(down, 1),
            WanUpKbps = Math.Round(up, 1),
        };
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>A fake MAC on the AA:BB:CC:00:00:xx block. Invented; never a real device.</summary>
    public static string DemoMac(int index) => $"AABBCC0000{index:X2}";

    /// <summary>A fake LAN IP: 192.168.50.(10 + index). The brief allows 192.168.50.x examples.</summary>
    public static string DemoIp(int index) => $"192.168.50.{10 + index}";

    private static string DemoVendor(int index) => index switch
    {
        0 => "Demo Devices Inc.",
        1 => "Demo Networks Ltd.",
        2 => "Demo Systems GmbH",
        3 => "Demo Electronics KK",
        _ => "Demo Vendor Co.",
    };

    /// <summary>Picks a device index by weight (the weights array parallels <see cref="Clients"/>).</summary>
    private int PickDevice(double[] weights, double total)
    {
        var roll = _random.NextDouble() * total;
        var acc = 0.0;
        for (var i = 0; i < weights.Length; i++)
        {
            acc += weights[i];
            if (roll <= acc) return i;
        }
        return weights.Length - 1;
    }

    private (string Ip, int Port, int Proto, int Weight, double Mult) PickWeightedDest(double[] weights, double total)
    {
        var roll = _random.NextDouble() * total;
        var acc = 0.0;
        for (var i = 0; i < weights.Length; i++)
        {
            acc += weights[i];
            if (roll <= acc) return Destinations[i];
        }
        return Destinations[^1];
    }

    private double Exponential(double mean) => -mean * Math.Log(1 - _random.NextDouble());

    private double Gaussian(double mean, double sd) =>
        mean + sd * Math.Sqrt(-2 * Math.Log(1 - _random.NextDouble())) * Math.Cos(2 * Math.PI * _random.NextDouble());

    /// <summary>A fake denied connection for the events: a public source from the demo table
    /// and a port from the Python demo's deny list.</summary>
    private (string Ip, int Port) DeniedExample()
    {
        var prefixes = new[] { "167.94.138.", "162.142.125.", "45.148.10.", "80.82.77.", "89.248.165.",
                               "193.163.125.", "185.224.128.", "218.92.0.", "61.177.172.", "222.186.30." };
        var ports = new[] { 23, 22, 3389, 445, 80, 443, 8080, 1433, 5060, 2323 };
        return (prefixes[_random.Next(prefixes.Length)] + _random.Next(2, 250), ports[_random.Next(ports.Length)]);
    }

    public void Dispose() => Stop();
}