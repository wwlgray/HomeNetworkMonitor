using System.Text.Json;
using HomeNetworkMonitor.Database;
using Microsoft.Data.Sqlite;

namespace HomeNetworkMonitor.Import;

/// <summary>
/// Reads a COPY of the Python collector's production database (the one the Docker container runs)
/// and maps it onto the new schema. The copy is made with <c>docker cp</c> into a throwaway folder,
/// exactly as the phase 2 brief prescribes; the tool never touches the container or its volume.
///
/// What is portable:
/// - the owner's names: the <c>kv</c> row "names", a JSON map IP -> name, which becomes owner-typed
///   names on the MAC-keyed inventory - but only where the IP-to-MAC mapping is clean;
/// - the traffic history: minute rows (<c>traffic</c>) and hourly rows (<c>traffic_h</c>), keyed
///   by IP, which become MAC-keyed rows wherever the IP belongs to exactly one device;
/// - the remote-host geolocation cache (<c>remotes</c>), already keyed the same way;
/// - the syslog history (<c>fw</c> + <c>events</c>), which becomes <c>events</c> rows.
///
/// What is deliberately not imported: anything ambiguous. An IP that maps to more than one device,
/// or to none, is skipped for history and counted as skipped - the brief says "history where the
/// mapping is clean". The report prints counts only: never names, never MACs, never real IPs.
///
/// Every write runs inside one transaction per section, not one per row: the minute table alone
/// holds over a million rows, and a transaction per row takes hours.
/// </summary>
public static class LegacyImport
{
    /// <summary>What the import did. Every number is a count; nothing here names a device.</summary>
    public sealed record Report(
        int NamesFound,
        int NamesImported,
        int NamesSkippedAmbiguous,
        int NamesSkippedNoMapping,
        int TrafficMinuteRows,
        int TrafficHourRows,
        int TrafficRowsSkipped,
        int RemotesImported,
        int EventsImported,
        int EventsSkipped,
        int DevicesCreated);

    /// <summary>
    /// Imports from <paramref name="legacyDbPath"/> (the copied Python database) into
    /// <paramref name="target"/> (the new Store). The legacy file is opened read-only.
    /// </summary>
    public static Report Run(string legacyDbPath, Store target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(legacyDbPath);
        ArgumentNullException.ThrowIfNull(target);

        // Open the copy read-only: the import must never be able to write to it, and the
        // container's original stays untouched no matter what happens here. Pooling is off:
        // a pooled connection keeps the file handle alive after Dispose, which would block
        // the "delete the copy" step the brief prescribes.
        using var legacy = new SqliteConnection($"Data Source={legacyDbPath};Mode=ReadOnly;Pooling=False;");
        legacy.Open();

        var names = ReadNames(legacy);

        // Devices first: one transaction, because the names pass needs the finished inventory.
        var (devicesCreated, ipToMac) = ImportDevices(legacy, target);

        var (namesImported, namesSkippedAmbiguous, namesSkippedNoMapping) = ImportNames(target, names, ipToMac);
        var minute = CopyTraffic(legacy, target, "traffic", ipToMac, intoHourly: false);
        var hourly = CopyTraffic(legacy, target, "traffic_h", ipToMac, intoHourly: true);
        var remotes = ImportRemotes(legacy, target);
        var (eventsImported, eventsSkipped) = ImportEvents(legacy, target);

        return new Report(names.Count, namesImported, namesSkippedAmbiguous, namesSkippedNoMapping,
            minute.Imported, hourly.Imported, minute.Skipped + hourly.Skipped, remotes,
            eventsImported, eventsSkipped, devicesCreated);
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>Creates a command on the connection. Used inside <see cref="Store.InTransaction"/>
    /// so the statement is prepared once and rebound per row.</summary>
    private static SqliteCommand Prepare(this SqliteConnection connection, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        return command;
    }

    /// <summary>Binds parameters to a prepared command, replacing any previous set.</summary>
    private static void Bind(this SqliteCommand command, params (string Name, object? Value)[] parameters)
    {
        command.Parameters.Clear();
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    // ---------------------------------------------------------------- devices

    /// <summary>
    /// Builds the device inventory from the legacy traffic history: every distinct lan IP becomes
    /// a device row, keyed by the IP itself, with its first and last sighting taken from the
    /// traffic rows. The legacy database never stored MACs, so the key is the IP - a stable
    /// stand-in until the first live poll brings real MACs (the owner's names survive the swap).
    /// Returns the device rows created and the IP -> device map the rest of the import uses.
    ///
    /// The map is built from the legacy table alone, before any write: an IP maps to exactly one
    /// device (the row keyed by that IP), or to none when the target already holds it under a
    /// different key. That is the whole ambiguity test - two device rows for one IP.
    /// </summary>
    private static (int Created, Dictionary<string, string?> IpToDevice) ImportDevices(
        SqliteConnection legacy, Store target)
    {
        // Distinct lan IPs with their first/last sighting, oldest first, taken from BOTH traffic
        // tables: an IP that only ever appears in the hourly table still needs a device row.
        // Read straight off the legacy connection with its own reader: Store.Query is for the
        // target store only.
        var sightings = new List<(string Ip, long First, long Last)>();
        foreach (var table in new[] { "traffic", "traffic_h" })
        {
            using var select = legacy.CreateCommand();
            select.CommandText = $"SELECT lan, MIN(t), MAX(t) FROM {table} GROUP BY lan;";
            using var reader = select.ExecuteReader();
            while (reader.Read()) sightings.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2)));
        }
        sightings = sightings
            .GroupBy(s => s.Ip, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Ip: g.Key, First: g.Min(s => s.First), Last: g.Max(s => s.Last)))
            .OrderBy(s => s.First)
            .ToList();

        // Which IPs the target already holds, and under which keys. An IP that is held by more
        // than one device key is ambiguous - the real-MAC case (a live poll already knows this IP
        // belongs to a MAC) and the two-devices-one-IP case. The key equal to the IP is this
        // import's own stand-in from an earlier run - the same device, so it is reused.
        var ipOwners = target.Query("SELECT ip, mac FROM device_ips;", rows =>
        {
            var owners = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            while (rows.Read())
            {
                if (!owners.TryGetValue(rows.GetString(0), out var list)) owners[rows.GetString(0)] = list = [];
                list.Add(rows.GetString(1));
            }
            return owners;
        });

        // The map, built before any write: one entry per distinct legacy IP.
        var ipToDevice = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (ip, _, _) in sightings)
        {
            var key = DeviceKeyForIp(ip);
            if (key is null)
            {
                ipToDevice[ip] = null; // not a keyable IPv4
                continue;
            }

            if (ipOwners.TryGetValue(ip, out var holders))
            {
                var distinct = holders.Where(h => !string.Equals(h, key, StringComparison.OrdinalIgnoreCase)).ToList();
                ipToDevice[ip] = distinct.Count > 0 ? null : key;
                continue;
            }
            ipToDevice[ip] = key;
        }
        var created = 0;
        target.InTransaction(connection =>
        {
            using var insertDevice = connection.Prepare("""
                INSERT INTO devices (mac, vendor, first_seen, last_seen, online)
                VALUES (@mac, @vendor, @first, @last, 0)
                ON CONFLICT(mac) DO UPDATE SET
                    first_seen = MIN(first_seen, excluded.first_seen),
                    last_seen  = MAX(last_seen, excluded.last_seen)
                """);
            using var insertIp = connection.Prepare("""
                INSERT INTO device_ips (mac, ip, first_seen, last_seen) VALUES (@mac, @ip, @first, @last)
                ON CONFLICT(mac, ip) DO UPDATE SET last_seen = excluded.last_seen
                """);
            foreach (var (ip, first, last) in sightings)
            {
                var key = DeviceKeyForIp(ip);
                if (key is null || !ipToDevice.TryGetValue(ip, out var device) || device is null) continue;

                var firstSeen = DateTimeOffset.FromUnixTimeSeconds(first);
                var lastSeen = DateTimeOffset.FromUnixTimeSeconds(last);
                insertDevice.Bind(
                    ("@mac", key), ("@vendor", (string?)null),
                    ("@first", firstSeen.ToString("O")), ("@last", lastSeen.ToString("O")));
                insertDevice.ExecuteNonQuery();
                insertIp.Bind(
                    ("@mac", key), ("@ip", ip),
                    ("@first", firstSeen.ToString("O")), ("@last", lastSeen.ToString("O")));
                insertIp.ExecuteNonQuery();
                created++;
            }
        });

        return (created, ipToDevice);
    }

    /// <summary>
    /// A stable key for a LAN IP, so the inventory has one row per device even though the legacy
    /// database never stored MACs. The key is the IPv4 address itself, in its normal dotted form
    /// ("192.168.50.10") - the same string the legacy traffic rows already use for <c>lan</c>, so
    /// the mapping cannot drift. When the first live poll arrives, the real MACs replace these
    /// keys (the owner's names are already on the rows and survive the swap). An IP that two
    /// device rows ever held maps to neither: the import counts that case and skips it, never
    /// hides it.
    /// </summary>
    internal static string? DeviceKeyForIp(string? ip) =>
        System.Net.IPAddress.TryParse(ip, out var address) &&
        address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? ip!.Trim()
            : null;

    // ---------------------------------------------------------------- names

    /// <summary>
    /// The owner's names from the legacy <c>kv</c> table: row "names", a JSON object of
    /// IP -> name. Malformed entries are skipped; a name is capped at 60 characters, the same
    /// limit the new store applies.
    /// </summary>
    private static Dictionary<string, string> ReadNames(SqliteConnection legacy)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var command = legacy.CreateCommand();
        command.CommandText = "SELECT v FROM kv WHERE k = 'names';";
        var text = command.ExecuteScalar() as string;
        if (text is null) return names;

        JsonElement root;
        try { root = JsonDocument.Parse(text).RootElement; }
        catch (JsonException) { return names; }
        if (root.ValueKind != JsonValueKind.Object) return names;

        foreach (var property in root.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String) continue;
            var name = property.Value.GetString()!.Trim();
            if (name.Length == 0) continue;
            if (name.Length > 60) name = name[..60];
            names[property.Name] = name;
        }
        return names;
    }

    private static (int Imported, int Ambiguous, int NoMapping) ImportNames(
        Store target, Dictionary<string, string> names, Dictionary<string, string?> ipToDevice)
    {
        var imported = 0;
        var ambiguous = 0;
        var noMapping = 0;
        foreach (var (ip, name) in names)
        {
            if (!ipToDevice.TryGetValue(ip, out var device)) { noMapping++; continue; }
            if (device is null) { ambiguous++; continue; }
            if (target.SetDeviceName(device, name)) imported++;
        }
        return (imported, ambiguous, noMapping);
    }

    // ---------------------------------------------------------------- traffic

    private readonly record struct CopyResult(int Imported, int Skipped);

    /// <summary>
    /// Copies one legacy traffic table (<c>traffic</c> or <c>traffic_h</c>) into the matching
    /// new table, re-keying each row's lan IP onto its device's key. Rows whose lan IP is
    /// ambiguous or unmapped are skipped and counted. All writes run in one transaction.
    /// </summary>
    private static CopyResult CopyTraffic(
        SqliteConnection legacy, Store target, string table, Dictionary<string, string?> ipToDevice, bool intoHourly)
    {
        var destination = intoHourly ? "traffic_h" : "traffic";
        var imported = 0;
        var skipped = 0;
        using var select = legacy.CreateCommand();
        select.CommandText = $"SELECT t, lan, remote, proto, rport, up, down, pkts, flows FROM {table};";

        target.InTransaction(connection =>
        {
            // REPLACE, not add: a re-run of the import must land the same rows on the same keys
            // with the same values, never doubled. One legacy row is one row here.
            using var insert = connection.Prepare($"""
                INSERT INTO {destination} (t, lan, remote, proto, rport, up, down, pkts, flows)
                VALUES (@t, @lan, @remote, @proto, @rport, @up, @down, @pkts, @flows)
                ON CONFLICT (t, lan, remote, proto, rport) DO UPDATE SET
                    up = excluded.up, down = excluded.down,
                    pkts = excluded.pkts, flows = excluded.flows
                """);
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                var lan = reader.GetString(1);
                if (!ipToDevice.TryGetValue(lan, out var device) || device is null) { skipped++; continue; }
                insert.Bind(
                    ("@t", reader.GetInt64(0)), ("@lan", device), ("@remote", reader.GetString(2)),
                    ("@proto", reader.GetInt32(3)), ("@rport", reader.GetInt32(4)),
                    ("@up", reader.GetInt64(5)), ("@down", reader.GetInt64(6)),
                    ("@pkts", reader.GetInt64(7)), ("@flows", reader.GetInt64(8)));
                insert.ExecuteNonQuery();
                imported++;
            }
        });

        return new CopyResult(imported, skipped);
    }

    // ---------------------------------------------------------------- remotes

    private static int ImportRemotes(SqliteConnection legacy, Store target)
    {
        var imported = 0;
        using var select = legacy.CreateCommand();
        select.CommandText = "SELECT ip, cc, country, city, lat, lon, asn, org FROM remotes;";

        target.InTransaction(connection =>
        {
            using var insert = connection.Prepare("""
                INSERT OR REPLACE INTO remotes (ip, cc, country, city, lat, lon, asn, org)
                VALUES (@ip, @cc, @country, @city, @lat, @lon, @asn, @org)
                """);
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                insert.Bind(
                    ("@ip", reader.GetString(0)),
                    ("@cc", reader.IsDBNull(1) ? null : reader.GetString(1)),
                    ("@country", reader.IsDBNull(2) ? null : reader.GetString(2)),
                    ("@city", reader.IsDBNull(3) ? null : reader.GetString(3)),
                    ("@lat", reader.IsDBNull(4) ? null : reader.GetDouble(4)),
                    ("@lon", reader.IsDBNull(5) ? null : reader.GetDouble(5)),
                    ("@asn", reader.IsDBNull(6) ? null : reader.GetInt64(6)),
                    ("@org", reader.IsDBNull(7) ? null : reader.GetString(7)));
                insert.ExecuteNonQuery();
                imported++;
            }
        });

        return imported;
    }

    // ---------------------------------------------------------------- events

    /// <summary>
    /// The legacy syslog history: <c>fw</c> rows (firewall events, with the geolocation columns
    /// the old collector baked in - the new shape keeps events raw and joins geolocation at
    /// query time, so those columns are dropped) and <c>events</c> rows (plain router messages).
    /// Both become <c>events</c> rows. The legacy timestamps are epoch seconds with fractions;
    /// the new table stores whole seconds, so they are floored. All writes run in one transaction.
    /// </summary>
    private static (int Imported, int Skipped) ImportEvents(SqliteConnection legacy, Store target)
    {
        var imported = 0;
        var skipped = 0;

        target.InTransaction(connection =>
        {
            using var insertFw = connection.Prepare("""
                INSERT INTO events (t, kind, severity, action, direction, conn, src, dst, proto, spt, dpt, len, ttl, message)
                VALUES (@t, 'fw', NULL, @action, @direction, NULL, @src, @dst, @proto, @spt, @dpt, NULL, NULL, NULL)
                """);
            using (var select = legacy.CreateCommand())
            {
                select.CommandText = "SELECT ts, action, dir, src, dst, proto, spt, dpt FROM fw;";
                using var reader = select.ExecuteReader();
                while (reader.Read())
                {
                    var ts = reader.GetDouble(0);
                    if (double.IsNaN(ts) || ts <= 0) { skipped++; continue; }
                    insertFw.Bind(
                        ("@t", (long)ts),
                        ("@action", reader.IsDBNull(1) ? null : reader.GetString(1)),
                        ("@direction", reader.IsDBNull(2) ? null : reader.GetString(2)),
                        ("@src", reader.IsDBNull(3) ? null : reader.GetString(3)),
                        ("@dst", reader.IsDBNull(4) ? null : reader.GetString(4)),
                        ("@proto", reader.IsDBNull(5) ? null : reader.GetString(5)),
                        ("@spt", reader.IsDBNull(6) ? null : (long?)reader.GetInt32(6)),
                        ("@dpt", reader.IsDBNull(7) ? null : (long?)reader.GetInt32(7)));
                    insertFw.ExecuteNonQuery();
                    imported++;
                }
            }

            using var insertEvent = connection.Prepare("""
                INSERT INTO events (t, kind, severity, message)
                VALUES (@t, 'event', @severity, @message)
                """);
            using (var select = legacy.CreateCommand())
            {
                select.CommandText = "SELECT ts, severity, msg FROM events;";
                using var reader = select.ExecuteReader();
                while (reader.Read())
                {
                    var ts = reader.GetDouble(0);
                    if (double.IsNaN(ts) || ts <= 0) { skipped++; continue; }
                    insertEvent.Bind(
                        ("@t", (long)ts),
                        ("@severity", reader.IsDBNull(1) ? null : (long?)reader.GetInt32(1)),
                        ("@message", reader.IsDBNull(2) ? null : reader.GetString(2)));
                    insertEvent.ExecuteNonQuery();
                    imported++;
                }
            }
        });

        return (imported, skipped);
    }
}
