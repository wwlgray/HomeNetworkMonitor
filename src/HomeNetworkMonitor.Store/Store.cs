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
    public const int SchemaVersion = 3;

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