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
    public const int SchemaVersion = 5;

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
public sealed record DeviceRow(
    string Mac,
    string? Name,
    string? Vendor,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen,
    bool Online,
    string? Tags,
    string? Note);