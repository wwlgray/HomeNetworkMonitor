using HomeNetworkMonitor.Core;
using Microsoft.Data.Sqlite;

namespace HomeNetworkMonitor.Database;

/// <summary>
/// The monitor's SQLite database. The schema is created in code on first start - there are no
/// migration files and no EF, on purpose: this is one small table set on one machine, and a
/// developer running <c>dotnet run</c> against a fresh file should not have to remember a step.
///
/// <see cref="SchemaVersion"/> is bumped by hand when the shape changes; <see cref="Migrate"/> then
/// brings an old file up. Everything runs inside a transaction, so a failed migration leaves the
/// database as it was.
/// </summary>
public sealed class Store : IDisposable
{
    /// <summary>The shape this build expects. Bump it, and add a step to <see cref="Migrate"/>.</summary>
    public const int SchemaVersion = 9;

    private readonly SqliteConnection _connection;
    private readonly object _gate = new();

    /// <summary>The reader the last query handed out, if the caller has not disposed it yet.</summary>
    private SqliteDataReader? _reader;

    public Store(string databasePath)
    {
        ArgumentNullException.ThrowIfNull(databasePath);
        var directory = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        // No Cache=Shared: it makes Microsoft.Data.Sqlite pool the underlying handle, and a pooled
        // handle outlives Dispose(), so the file stays locked and cannot be deleted afterwards.
        // For one process on one machine, pooling buys nothing.
        _connection = new SqliteConnection($"Data Source={databasePath};Foreign Keys=True;");
        _connection.Open();
        using ( var pragma = Command("PRAGMA journal_mode=WAL;") ) pragma.ExecuteNonQuery();
        using ( var pragma = Command("PRAGMA foreign_keys=ON;") ) pragma.ExecuteNonQuery();
        using ( var pragma = Command("PRAGMA busy_timeout=5000;") ) pragma.ExecuteNonQuery();
        Migrate();
    }

    /// <summary>Opens or creates a database in memory. For tests.</summary>
    public static Store InMemory() => new(":memory:");

    private SqliteCommand Command(string sql)
    {
        var command = _connection.CreateCommand();
        command.CommandText = sql;
        return command;
    }

    /// <summary>
    /// Runs one command under the gate and hands the caller its reader. SQLite writes are serialised;
    /// reads may share. The reader is disposed when the query is done, or when the store is.
    /// </summary>
    public T Query<T>(string sql, Func<SqliteDataReader, T> read, params (string Name, object? Value)[] parameters)
    {
        lock (_gate)
        {
            using var command = Command(sql);
            Bind(command, parameters);
            var reader = command.ExecuteReader();
            _reader?.Dispose();
            _reader = reader;
            try { return read(reader); }
            finally { reader.Dispose(); _reader = null; }
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> inside one transaction on the store's connection. Used by the
    /// legacy import, which writes millions of rows and cannot afford one transaction per row.
    /// The work must not call back into <see cref="Query"/>, <see cref="Execute"/> or any other
    /// method of this store: the gate is held for the whole run.
    /// </summary>
    public void InTransaction(Action<SqliteConnection> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            try
            {
                work(_connection);
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }
    }


    public int Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        lock (_gate)
        {
            using var command = Command(sql);
            Bind(command, parameters);
            return command.ExecuteNonQuery();
        }
    }

    private static void Bind(SqliteCommand command, (string Name, object? Value)[] parameters)
    {
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
    }

    // ---------------------------------------------------------------- schema

    private void Migrate()
    {
        lock (_gate)
        {
            using var transaction = _connection.BeginTransaction();
            var current = ReadVersion();
            for (var step = current; step < SchemaVersion; step++) Apply(step, transaction);
            WriteVersion(SchemaVersion, transaction);
            transaction.Commit();
        }
    }

    private int ReadVersion()
    {
        using var command = Command("PRAGMA user_version;");
        return Convert.ToInt32(command.ExecuteScalar() ?? 0);
    }

    private void WriteVersion(int version, SqliteTransaction transaction)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA user_version={version};";
        command.ExecuteNonQuery();
    }

    private void Apply(int fromVersion, SqliteTransaction transaction)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = fromVersion switch
        {
            0 => SchemaV1,
            1 => SchemaV2,
            2 => SchemaV3,
            3 => SchemaV4,
            4 => SchemaV5,
            5 => SchemaV6,
            6 => SchemaV7,
            7 => SchemaV8,
            8 => SchemaV9,
            _ => throw new InvalidOperationException($"No migration from schema version {fromVersion}."),
        };
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Version 1: settings, the admin user, and snapshots.
    ///
    /// Secrets are stored in <c>settings</c> with <c>is_secret=1</c>. The settings API never reads
    /// those rows back out; it reports only whether one is set.
    /// </summary>
    private const string SchemaV1 = """
        CREATE TABLE IF NOT EXISTS settings (
            key         TEXT PRIMARY KEY,
            value       TEXT,
            is_secret   INTEGER NOT NULL DEFAULT 0,
            updated_at  TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now'))
        );

        CREATE TABLE IF NOT EXISTS admin (
            id              INTEGER PRIMARY KEY CHECK (id = 1),
            user_name       TEXT NOT NULL,
            password_hash   TEXT NOT NULL,
            updated_at      TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ','now'))
        );

        CREATE TABLE IF NOT EXISTS snapshots (
            id          INTEGER PRIMARY KEY AUTOINCREMENT,
            taken_at    TEXT NOT NULL,
            window_s    INTEGER NOT NULL,
            router      TEXT NOT NULL,
            payload     TEXT NOT NULL,
            signature   TEXT NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_snapshots_taken ON snapshots (taken_at DESC);
        """;

    /// <summary>
    /// Version 5: the push state, for the website channel (phase 3). The service only ever sends,
    /// so a history request can only reach it inside the answer to a push - which means the
    /// requests it has already filled have to be remembered here, or the same range would be
    /// uploaded again on every push.
    ///
    /// <c>push_history</c> is that memory: one row per request the site filed, with the range it
    /// asked for and the moment the range was uploaded. The site's own copy of the data is the
    /// source of truth; this row only says "answered", so an answered request is never re-sent.
    /// </summary>
    /// <summary>
    /// Version 6: the radio link. One row per radio end per poll: the local radio's view ("local")
    /// and what it reports about the far end ("remote"). Kept without limit, like the raw traffic
    /// minutes; the charts bucket it. No address of any kind - a radio is "a" or "b".
    /// </summary>
    private const string SchemaV6 = """
        CREATE TABLE IF NOT EXISTS radio_samples (
            t              INTEGER NOT NULL,
            radio          TEXT    NOT NULL,
            end_name       TEXT    NOT NULL,
            source         TEXT    NOT NULL,
            signal_dbm     REAL,
            noise_dbm      REAL,
            link_score     REAL,
            capacity_kbps  REAL,
            rx_kbps        REAL,
            tx_kbps        REAL,
            tx_rate        TEXT,
            rx_rate        TEXT,
            frequency_mhz  INTEGER,
            channel_mhz    INTEGER,
            distance_m     INTEGER,
            uptime_s       INTEGER,
            eth_mbps       INTEGER,
            PRIMARY KEY (radio, end_name, t)
        );
        """;

    /// <summary>
    /// Version 7: each device's speed, from the router's per-client speeds (status.client): one row
    /// per device per minute it was on the router's list, the minute's average in kbps. Keyed by
    /// MAC like the inventory; it never leaves home as a MAC - the device panel reads it by the
    /// device key. Kept <see cref="DeviceRateRetention"/>: the panel's longest chart is a day.
    /// </summary>
    private const string SchemaV7 = """
        CREATE TABLE IF NOT EXISTS device_rates (
            mac        TEXT    NOT NULL,
            t          INTEGER NOT NULL,
            down_kbps  REAL    NOT NULL,
            up_kbps    REAL    NOT NULL,
            PRIMARY KEY (mac, t)
        ) WITHOUT ROWID;
        """;

    /// <summary>
    /// Version 8: the Health tab. machine_checks - one row per key machine per check (every 30 s),
    /// up or down and how fast it answered, by the name given in Settings (the host stays in
    /// Settings); kept <see cref="MachineCheckRetention"/>. wan_usage - bytes each way per WAN per
    /// local day, from the router's interface counters. wan_events - each change of a WAN's state
    /// (up, standby, down, disabled): the failover timeline.
    /// </summary>
    private const string SchemaV8 = """
        CREATE TABLE IF NOT EXISTS machine_checks (
            name    TEXT    NOT NULL,
            t       INTEGER NOT NULL,
            up      INTEGER NOT NULL,
            rtt_ms  REAL,
            PRIMARY KEY (name, t)
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS wan_usage (
            wan_id      INTEGER NOT NULL,
            day         TEXT    NOT NULL,
            down_bytes  INTEGER NOT NULL DEFAULT 0,
            up_bytes    INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (wan_id, day)
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS wan_events (
            id      INTEGER PRIMARY KEY AUTOINCREMENT,
            t       INTEGER NOT NULL,
            wan_id  INTEGER NOT NULL,
            name    TEXT    NOT NULL,
            state   TEXT    NOT NULL,
            detail  TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_wan_events_t ON wan_events (t);
        """;

    /// <summary>
    /// Version 9: the alerts home raised - each raise one row, cleared when it recovers. Names only.
    /// Kept <see cref="AlertRetention"/>.
    /// </summary>
    private const string SchemaV9 = """
        CREATE TABLE IF NOT EXISTS alerts (
            id            TEXT    PRIMARY KEY,
            key           TEXT    NOT NULL,
            rule          TEXT    NOT NULL,
            severity      TEXT    NOT NULL,
            title         TEXT    NOT NULL,
            detail        TEXT,
            raised        INTEGER NOT NULL,
            cleared       INTEGER,
            clear_detail  TEXT
        );
        CREATE INDEX IF NOT EXISTS ix_alerts_raised ON alerts (raised DESC);
        CREATE INDEX IF NOT EXISTS ix_alerts_open ON alerts (cleared) WHERE cleared IS NULL;
        """;

    private const string SchemaV5 = """
        CREATE TABLE IF NOT EXISTS push_history (
            request_id  TEXT PRIMARY KEY,
            from_t      INTEGER NOT NULL,
            to_t        INTEGER NOT NULL,
            answered_at TEXT NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_push_history_from ON push_history (from_t);
        """;

    /// <summary>
    /// Version 4: the device inventory. Keyed by MAC, because a MAC follows a device across DHCP
    /// leases while an IP does not. <c>name</c> is a name the owner typed - always trusted. The
    /// router-reported names are not stored here: they are re-learned from every poll and filtered
    /// by the shared-name guard before they are shown.
    /// </summary>
    private const string SchemaV4 = """
        CREATE TABLE IF NOT EXISTS devices (
            mac          TEXT PRIMARY KEY,
            name         TEXT,
            vendor       TEXT,
            first_seen   TEXT NOT NULL,
            last_seen    TEXT NOT NULL,
            online       INTEGER NOT NULL DEFAULT 0,
            tags         TEXT,
            note         TEXT
        );

        CREATE INDEX IF NOT EXISTS ix_devices_last_seen ON devices (last_seen DESC);

        CREATE TABLE IF NOT EXISTS device_ips (
            mac        TEXT NOT NULL,
            ip         TEXT NOT NULL,
            first_seen TEXT NOT NULL,
            last_seen  TEXT NOT NULL,
            PRIMARY KEY (mac, ip)
        );

        CREATE INDEX IF NOT EXISTS ix_device_ips_ip ON device_ips (ip);
        """;

    /// <summary>
    /// Version 3: the traffic tables gain a <c>folded</c> flag. The rollup folds minute rows
    /// into the hourly rows and hourly rows into the daily rows, and marks what it summed
    /// folded instead of deleting it - raw rows are kept (the owner's call), and the flag
    /// keeps the fold idempotent: a row already in a rollup row is never summed twice.
    /// </summary>
    private const string SchemaV3 = """
        ALTER TABLE traffic   ADD COLUMN folded INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE traffic_h ADD COLUMN folded INTEGER NOT NULL DEFAULT 0;
        """;

    /// <summary>
    /// Version 2: the ingest tables - decoded flows, router events, traffic rollups and the
    /// remote-host geolocation cache. Same shape as the Python collector's tables so the
    /// production database can be imported into these (step 3 of phase 2).
    ///
    /// Raw retention is unlimited (the owner's call): minute rows are kept, hourly rows are folded
    /// from them, daily rows from hourly. Nothing here is pruned.
    /// </summary>
    private const string SchemaV2 = """
        CREATE TABLE IF NOT EXISTS flows (
            id        INTEGER PRIMARY KEY AUTOINCREMENT,
            t         INTEGER NOT NULL,
            lan       TEXT NOT NULL,
            remote    TEXT NOT NULL,
            proto     INTEGER NOT NULL,
            rport     INTEGER NOT NULL DEFAULT 0,
            up        INTEGER NOT NULL DEFAULT 0,
            down      INTEGER NOT NULL DEFAULT 0,
            pkts      INTEGER NOT NULL DEFAULT 0,
            flows     INTEGER NOT NULL DEFAULT 1
        );

        CREATE INDEX IF NOT EXISTS ix_flows_t ON flows (t);
        CREATE INDEX IF NOT EXISTS ix_flows_lan ON flows (lan, t);

        CREATE TABLE IF NOT EXISTS traffic (
            t        INTEGER NOT NULL,
            lan      TEXT NOT NULL,
            remote   TEXT NOT NULL,
            proto    INTEGER NOT NULL,
            rport    INTEGER NOT NULL DEFAULT 0,
            up       INTEGER NOT NULL DEFAULT 0,
            down     INTEGER NOT NULL DEFAULT 0,
            pkts     INTEGER NOT NULL DEFAULT 0,
            flows    INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (t, lan, remote, proto, rport)
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS traffic_h (
            t        INTEGER NOT NULL,
            lan      TEXT NOT NULL,
            remote   TEXT NOT NULL,
            proto    INTEGER NOT NULL,
            rport    INTEGER NOT NULL DEFAULT 0,
            up       INTEGER NOT NULL DEFAULT 0,
            down     INTEGER NOT NULL DEFAULT 0,
            pkts     INTEGER NOT NULL DEFAULT 0,
            flows    INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (t, lan, remote, proto, rport)
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS traffic_d (
            t        INTEGER NOT NULL,
            lan      TEXT NOT NULL,
            remote   TEXT NOT NULL,
            proto    INTEGER NOT NULL,
            rport    INTEGER NOT NULL DEFAULT 0,
            up       INTEGER NOT NULL DEFAULT 0,
            down     INTEGER NOT NULL DEFAULT 0,
            pkts     INTEGER NOT NULL DEFAULT 0,
            flows    INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (t, lan, remote, proto, rport)
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS events (
            id        INTEGER PRIMARY KEY AUTOINCREMENT,
            t         INTEGER NOT NULL,
            kind      TEXT NOT NULL,
            severity  INTEGER,
            action    TEXT,
            direction TEXT,
            conn      TEXT,
            src       TEXT,
            dst       TEXT,
            proto     TEXT,
            spt       INTEGER,
            dpt       INTEGER,
            len       INTEGER,
            ttl       INTEGER,
            message   TEXT
        );

        CREATE INDEX IF NOT EXISTS ix_events_t ON events (t);

        CREATE TABLE IF NOT EXISTS remotes (
            ip       TEXT PRIMARY KEY,
            cc       TEXT,
            country  TEXT,
            city     TEXT,
            lat      REAL,
            lon      REAL,
            asn      INTEGER,
            org      TEXT
        );
        """;

    // ---------------------------------------------------------------- settings

    /// <summary>Stores one setting. A null value removes it.</summary>
    public void SetSetting(string key, string? value, bool isSecret = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        Execute("""
            INSERT INTO settings (key, value, is_secret) VALUES (@key, @value, @secret)
            ON CONFLICT(key) DO UPDATE SET
                value = excluded.value,
                is_secret = excluded.is_secret,
                updated_at = strftime('%Y-%m-%dT%H:%M:%fZ','now')
            """,
            ("@key", key), ("@value", value), ("@secret", isSecret ? 1 : 0));
    }

    public string? GetSetting(string key) =>
        // The column is nullable: a setting can be stored with no value. IsDBNull first, or reading
        // a null out throws.
        Query("SELECT value FROM settings WHERE key=@key;",
              r => r.Read() && !r.IsDBNull(0) ? r.GetString(0) : null, ("@key", key));

    /// <summary>
    /// Every setting whose value is not null, secrets included - the caller decides what to expose.
    /// Use <see cref="GetSetting"/> for one key rather than filtering this list.
    /// </summary>
    public IReadOnlyDictionary<string, string?> AllSettings() =>
        Query("SELECT key, value FROM settings ORDER BY key;", r =>
        {
            var map = new Dictionary<string, string?>();
            while (r.Read()) map[r.GetString(0)] = r.IsDBNull(1) ? null : r.GetString(1);
            return map;
        });

    /// <summary>The keys stored as secrets. The settings page shows "set", never the value.</summary>
    public IReadOnlyList<string> SecretKeys() =>
        Query("SELECT key FROM settings WHERE is_secret=1 ORDER BY key;", r =>
        {
            var keys = new List<string>();
            while (r.Read()) keys.Add(r.GetString(0));
            return keys;
        });

    // ---------------------------------------------------------------- admin

    public void SetAdmin(string userName, string passwordHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userName);
        ArgumentException.ThrowIfNullOrWhiteSpace(passwordHash);
        Execute("""
            INSERT INTO admin (id, user_name, password_hash) VALUES (1, @user, @hash)
            ON CONFLICT(id) DO UPDATE SET
                user_name = excluded.user_name,
                password_hash = excluded.password_hash,
                updated_at = strftime('%Y-%m-%dT%H:%M:%fZ','now')
            """,
            ("@user", userName), ("@hash", passwordHash));
    }

    public (string UserName, string PasswordHash)? GetAdmin() =>
        Query<(string UserName, string PasswordHash)?>(
            "SELECT user_name, password_hash FROM admin WHERE id=1;",
            r => r.Read() ? (r.GetString(0), r.GetString(1)) : null);

    public bool AdminIsSet =>
        Query("SELECT COUNT(*) FROM admin WHERE id=1;", r => { r.Read(); return r.GetInt64(0) > 0; });

    // ---------------------------------------------------------------- snapshots

    public long AddSnapshot(Snapshot snapshot, string signatureBase64)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrWhiteSpace(signatureBase64);
        return Query("""
            INSERT INTO snapshots (taken_at, window_s, router, payload, signature)
            VALUES (@taken, @window, @router, @payload, @signature);
            SELECT last_insert_rowid();
            """,
            r => { r.Read(); return r.GetInt64(0); },
            ("@taken", snapshot.TakenAt.ToString("O")),
            ("@window", snapshot.WindowSeconds),
            ("@router", snapshot.Router),
            ("@payload", snapshot.ToJson()),
            ("@signature", signatureBase64));
    }

    /// <summary>The newest snapshot, or null. The website serves this when home is unreachable.</summary>
    public (string Payload, string Signature, DateTimeOffset TakenAt)? LatestSnapshot() =>
        Query<(string Payload, string Signature, DateTimeOffset TakenAt)?>(
            "SELECT payload, signature, taken_at FROM snapshots ORDER BY taken_at DESC, id DESC LIMIT 1;", r =>
            {
                if (!r.Read()) return null;
                var taken = DateTimeOffset.Parse(r.GetString(2), null, System.Globalization.DateTimeStyles.RoundtripKind);
                return (r.GetString(0), r.GetString(1), taken);
            });

    public int SnapshotCount =>
        Query("SELECT COUNT(*) FROM snapshots;", r => { r.Read(); return (int)r.GetInt64(0); });

    /// <summary>Drops snapshots older than the cutoff, keeping at least <paramref name="keep"/> newest.</summary>
    public int PruneSnapshots(int keep, DateTimeOffset olderThan)
    {
        if (keep < 0) throw new ArgumentOutOfRangeException(nameof(keep));
        Execute("DELETE FROM snapshots WHERE id NOT IN (SELECT id FROM snapshots ORDER BY taken_at DESC, id DESC LIMIT @keep) AND taken_at < @cutoff;",
            ("@keep", keep), ("@cutoff", olderThan.ToString("O")));
        return SnapshotCount;
    }

    // ---------------------------------------------------------------- devices

    /// <summary>
    /// Records that a device with this MAC was seen at <paramref name="seenAt"/> with this IP.
    /// The first sighting creates the row (first_seen, last_seen); every sighting moves
    /// last_seen and the IP's own first/last seen. The owner's name is never touched here.
    /// </summary>
    public void TouchDevice(string mac, string ip, DateTimeOffset seenAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mac);
        ArgumentException.ThrowIfNullOrWhiteSpace(ip);
        var now = seenAt.ToString("O");
        Execute("""
            INSERT INTO devices (mac, first_seen, last_seen, online) VALUES (@mac, @now, @now, 1)
            ON CONFLICT(mac) DO UPDATE SET
                last_seen = excluded.last_seen,
                online = 1
            """,
            ("@mac", mac), ("@now", now));
        Execute("""
            INSERT INTO device_ips (mac, ip, first_seen, last_seen) VALUES (@mac, @ip, @now, @now)
            ON CONFLICT(mac, ip) DO UPDATE SET last_seen = excluded.last_seen
            """,
            ("@mac", mac), ("@ip", ip), ("@now", now));
    }

    /// <summary>
    /// Marks devices that were NOT in <paramref name="seenMacs"/> as offline. Called after a full
    /// client-list poll: anything the router did not report is no longer connected.
    /// </summary>
    public int MarkOthersOffline(IEnumerable<string> seenMacs)
    {
        var macs = seenMacs as IReadOnlyCollection<string> ?? seenMacs.ToList();
        if (macs.Count == 0)
            return Execute("UPDATE devices SET online = 0 WHERE online = 1;");
        var placeholders = string.Join(",", macs.Select((_, i) => $"@m{i}"));
        var parameters = macs.Select((mac, i) => (Name: $"@m{i}", Value: (object?)mac)).ToArray();
        return Execute(
            $"UPDATE devices SET online = 0 WHERE online = 1 AND mac NOT IN ({placeholders});",
            parameters);
    }

    /// <summary>Sets a device's owner-typed name. An empty or null name clears it.</summary>
    public bool SetDeviceName(string mac, string? name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mac);
        var clean = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        if (clean is { Length: > 60 } tooLong) clean = clean[..60];
        return Execute("UPDATE devices SET name = @name WHERE mac = @mac;",
            ("@name", clean), ("@mac", mac)) > 0;
    }

    /// <summary>The most tags a device keeps, and the longest a tag may be.</summary>
    public const int MaxTags = 8, MaxTagLength = 24;

    /// <summary>
    /// Brings a set of tags to the stored form: trimmed, commas and control characters removed,
    /// at most <see cref="MaxTagLength"/> characters, duplicates dropped regardless of case (the
    /// first spelling wins), at most <see cref="MaxTags"/>. Stored comma-separated.
    /// </summary>
    public static IReadOnlyList<string> NormalizeTags(IEnumerable<string?>? tags)
    {
        var result = new List<string>();
        foreach (var raw in tags ?? [])
        {
            var tag = new string((raw ?? "").Where(c => c != ',' && !char.IsControl(c)).ToArray()).Trim();
            if (tag.Length == 0) continue;
            if (tag.Length > MaxTagLength) tag = tag[..MaxTagLength].TrimEnd();
            if (result.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase))) continue;
            result.Add(tag);
            if (result.Count == MaxTags) break;
        }
        return result;
    }

    /// <summary>Reads the stored tags column back into a list.</summary>
    public static IReadOnlyList<string> ParseTags(string? stored) =>
        string.IsNullOrWhiteSpace(stored) ? [] : NormalizeTags(stored.Split(','));

    /// <summary>Sets a device's tags (replacing the old set). False when the MAC is unknown.</summary>
    public bool SetDeviceTags(string mac, IEnumerable<string?>? tags)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mac);
        var clean = NormalizeTags(tags);
        return Execute("UPDATE devices SET tags = @tags WHERE mac = @mac;",
            ("@tags", clean.Count == 0 ? null : string.Join(",", clean)), ("@mac", mac)) > 0;
    }

    /// <summary>
    /// Every device row, newest first. The inventory page and the import both read through this.
    /// </summary>
    public IReadOnlyList<DeviceRow> Devices() =>
        Query("""
            SELECT mac, name, vendor, first_seen, last_seen, online, tags, note
            FROM devices ORDER BY last_seen DESC;
            """, r =>
            {
                var rows = new List<DeviceRow>();
                while (r.Read())
                {
                    rows.Add(new DeviceRow(
                        r.GetString(0),
                        r.IsDBNull(1) ? null : r.GetString(1),
                        r.IsDBNull(2) ? null : r.GetString(2),
                        DateTimeOffset.Parse(r.GetString(3), null, System.Globalization.DateTimeStyles.RoundtripKind),
                        DateTimeOffset.Parse(r.GetString(4), null, System.Globalization.DateTimeStyles.RoundtripKind),
                        !r.IsDBNull(5) && r.GetInt64(5) != 0,
                        r.IsDBNull(6) ? null : r.GetString(6),
                        r.IsDBNull(7) ? null : r.GetString(7)));
                }
                return rows;
            });

    /// <summary>The IPs ever seen for one device, oldest first. Empty for a null or blank MAC.</summary>
    public IReadOnlyList<(string Ip, DateTimeOffset FirstSeen, DateTimeOffset LastSeen)> DeviceIps(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return [];
        return Query("""
            SELECT ip, first_seen, last_seen FROM device_ips WHERE mac = @mac ORDER BY first_seen;
            """, r =>
            {
                var ips = new List<(string, DateTimeOffset, DateTimeOffset)>();
                while (r.Read())
                {
                    ips.Add((r.GetString(0),
                        DateTimeOffset.Parse(r.GetString(1), null, System.Globalization.DateTimeStyles.RoundtripKind),
                        DateTimeOffset.Parse(r.GetString(2), null, System.Globalization.DateTimeStyles.RoundtripKind)));
                }
                return ips;
            }, ("@mac", mac));
    }

    /// <summary>The device with this IP as its most recent one, or null. For flow attribution.
    /// A real device (MAC key) wins over a legacy stand-in keyed by the IP itself, whatever their
    /// last-seen order: the stand-in only ever meant "whoever had this IP".</summary>
    public string? DeviceForIp(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return null;
        return Query("""
            SELECT mac FROM device_ips WHERE ip = @ip
            ORDER BY CASE WHEN mac = ip THEN 1 ELSE 0 END, last_seen DESC LIMIT 1;
            """,
            r => r.Read() ? r.GetString(0) : null, ("@ip", ip));
    }

    /// <summary>
    /// True for a legacy device key: the legacy import had no MACs, so it keyed each device by its
    /// IPv4 address. Real keys are twelve hex digits with no dots, so a dot is the whole test.
    /// </summary>
    public static bool IsLegacyDeviceKey(string? key) =>
        !string.IsNullOrEmpty(key) && key.Contains('.') &&
        System.Net.IPAddress.TryParse(key, out var parsed) &&
        parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork;

    /// <summary>
    /// Folds the legacy stand-in for <paramref name="ip"/> (the device row keyed by the IP itself)
    /// into the real device <paramref name="mac"/> now holding that IP: the owner's name, tags and
    /// note carry over where the real device has none, first_seen becomes the earlier of the two,
    /// the stand-in's IP history moves across, and the stand-in is deleted. This is the swap the
    /// import promised: the owner's names survive the move from IP keys to MAC keys.
    /// Returns false when there is no stand-in for the IP, or the MAC is itself a legacy key.
    /// </summary>
    public bool MergeLegacyDevice(string ip, string mac)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ip);
        ArgumentException.ThrowIfNullOrWhiteSpace(mac);
        if (!IsLegacyDeviceKey(ip) || IsLegacyDeviceKey(mac) || string.Equals(ip, mac, StringComparison.OrdinalIgnoreCase))
            return false;
        var merged = false;
        InTransaction(connection =>
        {
            long Scalar(string sql, params (string Name, object? Value)[] parameters)
            {
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                Bind(command, parameters);
                return Convert.ToInt64(command.ExecuteScalar());
            }
            void Run(string sql, params (string Name, object? Value)[] parameters)
            {
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                Bind(command, parameters);
                command.ExecuteNonQuery();
            }

            if (Scalar("SELECT COUNT(*) FROM devices WHERE mac = @legacy;", ("@legacy", ip)) == 0) return;
            // The real device must exist before the stand-in's details can land on it.
            if (Scalar("SELECT COUNT(*) FROM devices WHERE mac = @mac;", ("@mac", mac)) == 0) return;

            Run("""
                UPDATE devices SET
                    name       = COALESCE(NULLIF(devices.name, ''), (SELECT NULLIF(name, '') FROM devices WHERE mac = @legacy)),
                    tags       = COALESCE(NULLIF(devices.tags, ''), (SELECT NULLIF(tags, '') FROM devices WHERE mac = @legacy)),
                    note       = COALESCE(NULLIF(devices.note, ''), (SELECT NULLIF(note, '') FROM devices WHERE mac = @legacy)),
                    first_seen = MIN(devices.first_seen, (SELECT first_seen FROM devices WHERE mac = @legacy))
                WHERE mac = @mac;
                """, ("@legacy", ip), ("@mac", mac));
            Run("""
                INSERT INTO device_ips (mac, ip, first_seen, last_seen)
                SELECT @mac, ip, first_seen, last_seen FROM device_ips WHERE mac = @legacy
                ON CONFLICT(mac, ip) DO UPDATE SET
                    first_seen = MIN(device_ips.first_seen, excluded.first_seen),
                    last_seen  = MAX(device_ips.last_seen, excluded.last_seen);
                """, ("@legacy", ip), ("@mac", mac));
            Run("DELETE FROM device_ips WHERE mac = @legacy;", ("@legacy", ip));
            Run("DELETE FROM devices WHERE mac = @legacy;", ("@legacy", ip));
            merged = true;
        });
        return merged;
    }

    /// <summary>
    /// Runs <see cref="MergeLegacyDevice"/> for every legacy stand-in whose IP a real device has
    /// held: the real device that held it most recently takes it. Run once at start-up, so a
    /// database imported before the first poll is put right without waiting for each IP to be
    /// seen again. Returns how many stand-ins were merged.
    /// </summary>
    public int MergeLegacyDevices()
    {
        var pairs = Query("""
            SELECT d.mac,
                   (SELECT i.mac FROM device_ips i
                    WHERE i.ip = d.mac AND i.mac <> d.mac
                    ORDER BY i.last_seen DESC LIMIT 1) holder
            FROM devices d;
            """, r =>
            {
                var rows = new List<(string Legacy, string? Holder)>();
                while (r.Read()) rows.Add((r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)));
                return rows;
            });
        var merged = 0;
        foreach (var (legacy, holder) in pairs)
        {
            if (holder is null || !IsLegacyDeviceKey(legacy) || IsLegacyDeviceKey(holder)) continue;
            if (MergeLegacyDevice(legacy, holder)) merged++;
        }
        return merged;
    }

    // ---------------------------------------------------------------- radio link

    /// <summary>Stores one radio end's reading. A second reading for the same radio, end and
    /// second replaces the first.</summary>
    public void AddRadioSample(RadioSample s)
    {
        ArgumentNullException.ThrowIfNull(s);
        Execute("""
            INSERT OR REPLACE INTO radio_samples (t, radio, end_name, source, signal_dbm, noise_dbm, link_score,
                capacity_kbps, rx_kbps, tx_kbps, tx_rate, rx_rate, frequency_mhz, channel_mhz, distance_m, uptime_s, eth_mbps)
            VALUES (@t, @radio, @end, @source, @signal, @noise, @score, @capacity, @rx, @tx, @txr, @rxr, @freq, @chan,
                @dist, @up, @eth)
            """,
            ("@t", s.T), ("@radio", s.Radio), ("@end", s.End), ("@source", s.Source), ("@signal", s.SignalDbm),
            ("@noise", s.NoiseDbm), ("@score", s.LinkScore), ("@capacity", s.CapacityKbps), ("@rx", s.RxKbps),
            ("@tx", s.TxKbps), ("@txr", s.TxRate), ("@rxr", s.RxRate), ("@freq", s.FrequencyMhz),
            ("@chan", s.ChannelMhz), ("@dist", s.DistanceM), ("@up", s.UptimeS), ("@eth", s.EthMbps));
    }

    /// <summary>The newest reading of each radio end.</summary>
    public IReadOnlyList<RadioSample> LatestRadioSamples() =>
        Query("""
            SELECT s.* FROM radio_samples s
            JOIN (SELECT radio, end_name, MAX(t) t FROM radio_samples GROUP BY radio, end_name) n
              ON n.radio = s.radio AND n.end_name = s.end_name AND n.t = s.t
            ORDER BY s.radio, s.end_name;
            """, ReadRadioSamples);

    /// <summary>One radio end's readings since <paramref name="since"/>, averaged into buckets of
    /// <paramref name="bucketSeconds"/> - what the 24-hour, 7-day and 30-day charts draw.</summary>
    public IReadOnlyList<RadioSample> RadioSeries(string radio, string end, long since, int bucketSeconds) =>
        Query("""
            SELECT (t / @bucket) * @bucket t, radio, end_name, MAX(source) source,
                   AVG(signal_dbm) signal_dbm, AVG(noise_dbm) noise_dbm, AVG(link_score) link_score,
                   AVG(capacity_kbps) capacity_kbps, AVG(rx_kbps) rx_kbps, AVG(tx_kbps) tx_kbps,
                   MAX(tx_rate) tx_rate, MAX(rx_rate) rx_rate, MAX(frequency_mhz) frequency_mhz,
                   MAX(channel_mhz) channel_mhz, MAX(distance_m) distance_m, MAX(uptime_s) uptime_s,
                   MIN(eth_mbps) eth_mbps
            FROM radio_samples WHERE radio = @radio AND end_name = @end AND t >= @since
            GROUP BY t / @bucket ORDER BY 1;
            """, ReadRadioSamples, ("@bucket", Math.Max(1, bucketSeconds)), ("@radio", radio), ("@end", end), ("@since", since));

    private static IReadOnlyList<RadioSample> ReadRadioSamples(SqliteDataReader r)
    {
        var rows = new List<RadioSample>();
        double? D(string c) => r.IsDBNull(r.GetOrdinal(c)) ? null : r.GetDouble(r.GetOrdinal(c));
        int? I(string c) => r.IsDBNull(r.GetOrdinal(c)) ? null : (int)r.GetInt64(r.GetOrdinal(c));
        string? S(string c) => r.IsDBNull(r.GetOrdinal(c)) ? null : r.GetString(r.GetOrdinal(c));
        while (r.Read())
            rows.Add(new RadioSample(r.GetInt64(r.GetOrdinal("t")), r.GetString(r.GetOrdinal("radio")),
                r.GetString(r.GetOrdinal("end_name")), r.GetString(r.GetOrdinal("source")),
                D("signal_dbm"), D("noise_dbm"), D("link_score"), D("capacity_kbps"), D("rx_kbps"), D("tx_kbps"),
                S("tx_rate"), S("rx_rate"), I("frequency_mhz"), I("channel_mhz"), I("distance_m"),
                r.IsDBNull(r.GetOrdinal("uptime_s")) ? null : r.GetInt64(r.GetOrdinal("uptime_s")), I("eth_mbps")));
        return rows;
    }

    // ---------------------------------------------------------------- device speeds

    /// <summary>How long the per-minute device speeds are kept. The device panel's longest chart is
    /// 24 hours; a week leaves room to look back without the table growing for ever.</summary>
    public static readonly TimeSpan DeviceRateRetention = TimeSpan.FromDays(7);

    /// <summary>Stores one minute's average speed for each device. A second write for the same
    /// device and minute replaces the first.</summary>
    public void AddDeviceRates(long minute, IEnumerable<(string Mac, double DownKbps, double UpKbps)> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var list = rows.ToList();
        if (list.Count == 0) return;
        InTransaction(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT OR REPLACE INTO device_rates (mac, t, down_kbps, up_kbps) VALUES (@mac, @t, @down, @up)
                """;
            var mac = command.Parameters.Add("@mac", SqliteType.Text);
            command.Parameters.AddWithValue("@t", minute);
            var down = command.Parameters.Add("@down", SqliteType.Real);
            var up = command.Parameters.Add("@up", SqliteType.Real);
            foreach (var row in list)
            {
                mac.Value = row.Mac;
                down.Value = Math.Round(row.DownKbps, 1);
                up.Value = Math.Round(row.UpKbps, 1);
                command.ExecuteNonQuery();
            }
        });
    }

    /// <summary>One device's speed since <paramref name="since"/>, averaged into buckets of
    /// <paramref name="bucketSeconds"/>: (bucket start, down kbps, up kbps), oldest first. Only the
    /// buckets that hold a reading; the caller fills the gaps.</summary>
    public IReadOnlyList<(long T, double DownKbps, double UpKbps)> DeviceRateSeries(string mac, long since, int bucketSeconds) =>
        Query("""
            SELECT (t / @bucket) * @bucket, AVG(down_kbps), AVG(up_kbps)
            FROM device_rates WHERE mac = @mac AND t >= @since
            GROUP BY t / @bucket ORDER BY 1;
            """, r =>
            {
                var rows = new List<(long, double, double)>();
                while (r.Read()) rows.Add((r.GetInt64(0), r.GetDouble(1), r.GetDouble(2)));
                return rows;
            }, ("@bucket", Math.Max(1, bucketSeconds)), ("@mac", mac), ("@since", since));

    /// <summary>Deletes device speeds older than <paramref name="before"/> (unix seconds). Returns
    /// how many rows went.</summary>
    public int PruneDeviceRates(long before) =>
        Execute("DELETE FROM device_rates WHERE t < @before;", ("@before", before));

    // ---------------------------------------------------------------- health

    /// <summary>How long key-machine checks are kept: the 7-day uptime plus a day.</summary>
    public static readonly TimeSpan MachineCheckRetention = TimeSpan.FromDays(8);

    /// <summary>How long the failover timeline is kept.</summary>
    public static readonly TimeSpan WanEventRetention = TimeSpan.FromDays(90);

    /// <summary>How long daily WAN usage is kept: a year and a bit.</summary>
    public const int WanUsageRetentionDays = 400;

    /// <summary>Stores one round of key-machine checks at <paramref name="t"/>.</summary>
    public void AddMachineChecks(long t, IEnumerable<(string Name, bool Up, double? RttMs)> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var list = rows.ToList();
        if (list.Count == 0) return;
        InTransaction(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT OR REPLACE INTO machine_checks (name, t, up, rtt_ms) VALUES (@name, @t, @up, @rtt)";
            var name = command.Parameters.Add("@name", SqliteType.Text);
            command.Parameters.AddWithValue("@t", t);
            var up = command.Parameters.Add("@up", SqliteType.Integer);
            var rtt = command.Parameters.Add("@rtt", SqliteType.Real);
            foreach (var row in list)
            {
                name.Value = row.Name;
                up.Value = row.Up ? 1 : 0;
                rtt.Value = row.RttMs is { } ms ? Math.Round(ms, 1) : DBNull.Value;
                command.ExecuteNonQuery();
            }
        });
    }

    /// <summary>Stores many checks at once, in one transaction (the demo's week of history).</summary>
    public void AddMachineChecks(IEnumerable<(long T, string Name, bool Up, double? RttMs)> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        InTransaction(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT OR REPLACE INTO machine_checks (name, t, up, rtt_ms) VALUES (@name, @t, @up, @rtt)";
            var name = command.Parameters.Add("@name", SqliteType.Text);
            var t = command.Parameters.Add("@t", SqliteType.Integer);
            var up = command.Parameters.Add("@up", SqliteType.Integer);
            var rtt = command.Parameters.Add("@rtt", SqliteType.Real);
            foreach (var row in rows)
            {
                name.Value = row.Name;
                t.Value = row.T;
                up.Value = row.Up ? 1 : 0;
                rtt.Value = row.RttMs is { } ms ? Math.Round(ms, 1) : DBNull.Value;
                command.ExecuteNonQuery();
            }
        });
    }

    /// <summary>One machine's checks since <paramref name="since"/>, oldest first.</summary>
    public IReadOnlyList<(long T, bool Up, double? RttMs)> MachineChecks(string name, long since) =>
        Query("SELECT t, up, rtt_ms FROM machine_checks WHERE name = @name AND t >= @since ORDER BY t;", r =>
        {
            var rows = new List<(long, bool, double?)>();
            while (r.Read()) rows.Add((r.GetInt64(0), r.GetInt64(1) != 0, r.IsDBNull(2) ? null : r.GetDouble(2)));
            return rows;
        }, ("@name", name), ("@since", since));

    /// <summary>One machine's share of answered checks since <paramref name="since"/>, 0 to 1, and
    /// how many checks that was. Null share with no checks.</summary>
    public (double? Share, long Checks) MachineUptime(string name, long since) =>
        Query("SELECT AVG(up), COUNT(*) FROM machine_checks WHERE name = @name AND t >= @since;",
            r => r.Read() ? (r.IsDBNull(0) ? (double?)null : r.GetDouble(0), r.GetInt64(1)) : (null, 0L),
            ("@name", name), ("@since", since));

    /// <summary>One machine's share of answered checks per bucket since <paramref name="since"/>:
    /// (bucket start, share 0 to 1), oldest first, only the buckets that hold a check.</summary>
    public IReadOnlyList<(long T, double Share)> MachineStrip(string name, long since, int bucketSeconds) =>
        Query("""
            SELECT (t / @bucket) * @bucket, AVG(up) FROM machine_checks
            WHERE name = @name AND t >= @since GROUP BY t / @bucket ORDER BY 1;
            """, r =>
            {
                var rows = new List<(long, double)>();
                while (r.Read()) rows.Add((r.GetInt64(0), r.GetDouble(1)));
                return rows;
            }, ("@bucket", Math.Max(1, bucketSeconds)), ("@name", name), ("@since", since));

    /// <summary>One machine's newest check, and since when it has been in that state (the first
    /// check after the last one that differed, as far back as the checks go). Null with none.</summary>
    public (long T, bool Up, double? RttMs, long Since)? MachineLatest(string name) =>
        Query("""
            WITH last AS (SELECT t, up, rtt_ms FROM machine_checks WHERE name = @name ORDER BY t DESC LIMIT 1)
            SELECT last.t, last.up, last.rtt_ms,
                   (SELECT MIN(c.t) FROM machine_checks c WHERE c.name = @name AND c.t >
                        COALESCE((SELECT MAX(d.t) FROM machine_checks d WHERE d.name = @name AND d.up != last.up), -1))
            FROM last;
            """, r => r.Read()
                ? ((long, bool, double?, long)?)(r.GetInt64(0), r.GetInt64(1) != 0, r.IsDBNull(2) ? null : r.GetDouble(2), r.GetInt64(3))
                : null, ("@name", name));

    /// <summary>Deletes key-machine checks older than <paramref name="before"/> (unix seconds).</summary>
    public int PruneMachineChecks(long before) =>
        Execute("DELETE FROM machine_checks WHERE t < @before;", ("@before", before));

    /// <summary>Adds bytes to a WAN's total for one local day (yyyy-MM-dd).</summary>
    public void AddWanUsage(int wanId, string day, long downBytes, long upBytes)
    {
        if (downBytes <= 0 && upBytes <= 0) return;
        Execute("""
            INSERT INTO wan_usage (wan_id, day, down_bytes, up_bytes) VALUES (@wan, @day, @down, @up)
            ON CONFLICT (wan_id, day) DO UPDATE SET down_bytes = down_bytes + @down, up_bytes = up_bytes + @up;
            """, ("@wan", wanId), ("@day", day), ("@down", Math.Max(0, downBytes)), ("@up", Math.Max(0, upBytes)));
    }

    /// <summary>Each WAN's bytes over the local days from <paramref name="fromDay"/> to
    /// <paramref name="toDay"/> inclusive (yyyy-MM-dd, which sorts as text).</summary>
    public IReadOnlyDictionary<int, (long Down, long Up)> WanUsage(string fromDay, string toDay) =>
        Query("""
            SELECT wan_id, SUM(down_bytes), SUM(up_bytes) FROM wan_usage
            WHERE day >= @from AND day <= @to GROUP BY wan_id;
            """, r =>
            {
                var map = new Dictionary<int, (long, long)>();
                while (r.Read()) map[(int)r.GetInt64(0)] = (r.GetInt64(1), r.GetInt64(2));
                return (IReadOnlyDictionary<int, (long, long)>)map;
            }, ("@from", fromDay), ("@to", toDay));

    /// <summary>Deletes daily WAN usage before <paramref name="beforeDay"/> (yyyy-MM-dd).</summary>
    public int PruneWanUsage(string beforeDay) =>
        Execute("DELETE FROM wan_usage WHERE day < @before;", ("@before", beforeDay));

    /// <summary>Records a WAN's change of state.</summary>
    public void AddWanEvent(long t, int wanId, string name, string state, string? detail) =>
        Execute("INSERT INTO wan_events (t, wan_id, name, state, detail) VALUES (@t, @wan, @name, @state, @detail);",
            ("@t", t), ("@wan", wanId), ("@name", name), ("@state", state), ("@detail", detail));

    /// <summary>The newest recorded state of each WAN: (state, since).</summary>
    public IReadOnlyDictionary<int, (string State, long T)> LatestWanStates() =>
        Query("""
            SELECT e.wan_id, e.state, e.t FROM wan_events e
            WHERE e.id = (SELECT MAX(id) FROM wan_events x WHERE x.wan_id = e.wan_id);
            """, r =>
            {
                var map = new Dictionary<int, (string, long)>();
                while (r.Read()) map[(int)r.GetInt64(0)] = (r.GetString(1), r.GetInt64(2));
                return (IReadOnlyDictionary<int, (string, long)>)map;
            });

    /// <summary>WAN state changes since <paramref name="since"/>, newest first, at most
    /// <paramref name="limit"/>.</summary>
    public IReadOnlyList<(long T, int WanId, string Name, string State, string? Detail)> WanEvents(long since, int limit) =>
        Query("""
            SELECT t, wan_id, name, state, detail FROM wan_events WHERE t >= @since
            ORDER BY t DESC, id DESC LIMIT @limit;
            """, r =>
            {
                var rows = new List<(long, int, string, string, string?)>();
                while (r.Read()) rows.Add((r.GetInt64(0), (int)r.GetInt64(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
                return rows;
            }, ("@since", since), ("@limit", Math.Max(1, limit)));

    /// <summary>The state each WAN was in just before <paramref name="t"/>, for the timeline's
    /// "from" on its oldest entry.</summary>
    public string? WanStateBefore(int wanId, long t) =>
        Query("SELECT state FROM wan_events WHERE wan_id = @wan AND t < @t ORDER BY t DESC, id DESC LIMIT 1;",
            r => r.Read() ? r.GetString(0) : null, ("@wan", wanId), ("@t", t));

    /// <summary>Deletes WAN state changes older than <paramref name="before"/> (unix seconds).</summary>
    public int PruneWanEvents(long before) =>
        Execute("DELETE FROM wan_events WHERE t < @before;", ("@before", before));

    // ---------------------------------------------------------------- alerts

    /// <summary>How long the alert history is kept.</summary>
    public static readonly TimeSpan AlertRetention = TimeSpan.FromDays(180);

    public void AddAlert(AlertRow alert) =>
        Execute("""
            INSERT INTO alerts (id, key, rule, severity, title, detail, raised, cleared, clear_detail)
            VALUES (@id, @key, @rule, @severity, @title, @detail, @raised, @cleared, @clear);
            """, ("@id", alert.Id), ("@key", alert.Key), ("@rule", alert.Rule), ("@severity", alert.Severity),
            ("@title", alert.Title), ("@detail", alert.Detail), ("@raised", alert.Raised), ("@cleared", alert.Cleared),
            ("@clear", alert.ClearDetail));

    /// <summary>Clears an open alert. False when it was not open.</summary>
    public bool ClearAlert(string id, long at, string? detail) =>
        Execute("UPDATE alerts SET cleared = @at, clear_detail = @detail WHERE id = @id AND cleared IS NULL;",
            ("@id", id), ("@at", at), ("@detail", detail)) > 0;

    public IReadOnlyList<AlertRow> OpenAlerts() =>
        Query("SELECT id, key, rule, severity, title, detail, raised, cleared, clear_detail FROM alerts WHERE cleared IS NULL ORDER BY raised;", ReadAlerts);

    /// <summary>The newest raises first, at most <paramref name="limit"/>.</summary>
    public IReadOnlyList<AlertRow> RecentAlerts(int limit) =>
        Query("SELECT id, key, rule, severity, title, detail, raised, cleared, clear_detail FROM alerts ORDER BY raised DESC, id LIMIT @limit;",
            ReadAlerts, ("@limit", Math.Max(1, limit)));

    /// <summary>Alerts cleared at or after <paramref name="since"/> (unix seconds).</summary>
    public IReadOnlyList<AlertRow> AlertsClearedSince(long since) =>
        Query("SELECT id, key, rule, severity, title, detail, raised, cleared, clear_detail FROM alerts WHERE cleared >= @since ORDER BY cleared;",
            ReadAlerts, ("@since", since));

    /// <summary>How many alerts were raised at or after <paramref name="since"/>.</summary>
    public long AlertsRaisedSince(long since) =>
        Query("SELECT COUNT(*) FROM alerts WHERE raised >= @since;", r => { r.Read(); return r.GetInt64(0); }, ("@since", since));

    public int PruneAlerts(long before) =>
        Execute("DELETE FROM alerts WHERE raised < @before AND cleared IS NOT NULL;", ("@before", before));

    private static IReadOnlyList<AlertRow> ReadAlerts(SqliteDataReader r)
    {
        var rows = new List<AlertRow>();
        while (r.Read())
            rows.Add(new AlertRow(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5), r.GetInt64(6), r.IsDBNull(7) ? null : r.GetInt64(7),
                r.IsDBNull(8) ? null : r.GetString(8)));
        return rows;
    }

    /// <summary>The newest-first one-minute upload averages per device, for the unusual-upload rule:
    /// each device's average over the recent window and over the baseline (the week before the last
    /// hour), with how many minutes each holds.</summary>
    public IReadOnlyList<(string Mac, double? RecentUp, long RecentMinutes, double? BaseUp, long BaseMinutes)> UploadBaselines(
        long recentSince, long baseSince, long baseUntil) =>
        Query("""
            SELECT mac,
                   AVG(CASE WHEN t >= @recent THEN up_kbps END), SUM(CASE WHEN t >= @recent THEN 1 ELSE 0 END),
                   AVG(CASE WHEN t < @until THEN up_kbps END),  SUM(CASE WHEN t < @until THEN 1 ELSE 0 END)
            FROM device_rates WHERE t >= @base GROUP BY mac;
            """, r =>
            {
                var rows = new List<(string, double?, long, double?, long)>();
                while (r.Read())
                    rows.Add((r.GetString(0), r.IsDBNull(1) ? null : r.GetDouble(1), r.GetInt64(2),
                        r.IsDBNull(3) ? null : r.GetDouble(3), r.GetInt64(4)));
                return rows;
            }, ("@recent", recentSince), ("@base", baseSince), ("@until", baseUntil));

    // ---------------------------------------------------------------- push history

    /// <summary>
    /// Records that a history request was answered. Idempotent: a re-delivered request lands on the
    /// same primary key and changes nothing, so a push answered twice does not upload the range twice.
    /// </summary>
    public void MarkHistoryAnswered(string requestId, DateTimeOffset from, DateTimeOffset to)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        Execute("""
            INSERT INTO push_history (request_id, from_t, to_t, answered_at)
            VALUES (@id, @from, @to, @answered)
            ON CONFLICT(request_id) DO NOTHING
            """,
            ("@id", requestId),
            ("@from", from.ToUnixTimeSeconds()),
            ("@to", to.ToUnixTimeSeconds()),
            ("@answered", DateTimeOffset.UtcNow.ToString("O")));
    }

    /// <summary>True when this request id has already been answered.</summary>
    public bool HistoryAnswered(string requestId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        return Query("SELECT COUNT(*) FROM push_history WHERE request_id=@id;",
            r => { r.Read(); return r.GetInt64(0) > 0; }, ("@id", requestId));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _reader?.Dispose();
            _reader = null;
            _connection.Dispose();
        }
    }
}

/// <summary>One row of the device inventory.</summary>
/// <summary>One alert home raised. Times in unix seconds; names only.</summary>
public sealed record AlertRow(string Id, string Key, string Rule, string Severity, string Title, string? Detail,
    long Raised, long? Cleared, string? ClearDetail);

public sealed record DeviceRow(
    string Mac,
    string? Name,
    string? Vendor,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen,
    bool Online,
    string? Tags,
    string? Note);

/// <summary>
/// One radio end's reading: the local radio ("local") or the far end as the local radio reports
/// it ("remote"). Signal and noise in dBm; capacity and throughput in kbps (rx is what this end
/// receives); rates as the radio reports them (an MCS index and stream count from airOS, a rate
/// from SNMP); distance in metres; the Ethernet port's speed in Mbps. Null where the source gave
/// nothing. No address.
/// </summary>
public sealed record RadioSample(
    long T, string Radio, string End, string Source,
    double? SignalDbm, double? NoiseDbm, double? LinkScore, double? CapacityKbps,
    double? RxKbps, double? TxKbps, string? TxRate, string? RxRate,
    int? FrequencyMhz, int? ChannelMhz, int? DistanceM, long? UptimeS, int? EthMbps)
{
    /// <summary>Signal above the noise floor, in dB.</summary>
    public double? MarginDb => SignalDbm is { } s && NoiseDbm is { } n ? s - n : null;
}
