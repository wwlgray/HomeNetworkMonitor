using System.Text.Json;
using HomeNetworkMonitor.Database;
using HomeNetworkMonitor.Import;
using Microsoft.Data.Sqlite;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// The legacy import, against a small synthetic database in the Python collector's shape:
/// kv "names" (IP -> name), traffic minute rows, traffic_h hourly rows, remotes, fw and events.
/// Everything here is fake data on 192.168.50.x - no real IPs, MACs or names.
/// </summary>
public class LegacyImportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "hnm-import-tests", Guid.NewGuid().ToString("N"));
    private readonly string _legacyPath;

    public LegacyImportTests()
    {
        Directory.CreateDirectory(_dir);
        _legacyPath = Path.Combine(_dir, "legacy.db");
        BuildLegacy();
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    /// <summary>Builds a fake legacy database: two named devices, one unnamed IP with traffic,
    /// one remote, one firewall row and one router event.</summary>
    private void BuildLegacy()
    {
        using var db = new SqliteConnection($"Data Source={_legacyPath};Pooling=False;");
        db.Open();
        Execute(db, """
            CREATE TABLE kv (k TEXT PRIMARY KEY, v TEXT);
            CREATE TABLE traffic (t INTEGER, lan TEXT, remote TEXT, proto INTEGER, rport INTEGER,
                up INTEGER, down INTEGER, pkts INTEGER, flows INTEGER,
                PRIMARY KEY (t, lan, remote, proto, rport)) WITHOUT ROWID;
            CREATE TABLE traffic_h (t INTEGER, lan TEXT, remote TEXT, proto INTEGER, rport INTEGER,
                up INTEGER, down INTEGER, pkts INTEGER, flows INTEGER,
                PRIMARY KEY (t, lan, remote, proto, rport)) WITHOUT ROWID;
            CREATE TABLE remotes (ip TEXT PRIMARY KEY, cc TEXT, country TEXT, city TEXT, lat REAL, lon REAL, asn INTEGER, org TEXT);
            CREATE TABLE fw (ts REAL, action TEXT, dir TEXT, src TEXT, dst TEXT, proto TEXT,
                spt INTEGER, dpt INTEGER, cc TEXT, country TEXT, city TEXT, region TEXT,
                lat REAL, lon REAL, asn INTEGER, org TEXT);
            CREATE TABLE events (ts REAL, severity INTEGER, msg TEXT);
            """);
        var names = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["192.168.50.10"] = "Desk",
            ["192.168.50.11"] = "Tablet",
        });
        Execute(db, "INSERT INTO kv VALUES ('names', @v);", ("@v", names));
        // Minute rows for both devices, plus one row from an IP with no name.
        Execute(db, "INSERT INTO traffic VALUES (1797033600, '192.168.50.10', '1.1.1.1', 6, 443, 100, 200, 10, 2);");
        Execute(db, "INSERT INTO traffic VALUES (1797033660, '192.168.50.11', '1.1.1.1', 17, 53, 50, 60, 4, 1);");
        Execute(db, "INSERT INTO traffic VALUES (1797033720, '192.168.50.99', '9.9.9.9', 6, 80, 1, 2, 1, 1);");
        // Hourly rows: one per named device, plus one for an IP that no minute row ever held.
        Execute(db, "INSERT INTO traffic_h VALUES (1796410800, '192.168.50.10', '1.1.1.1', 6, 443, 5000, 6000, 100, 50);");
        Execute(db, "INSERT INTO traffic_h VALUES (1796410800, '192.168.50.11', '1.1.1.1', 17, 53, 70, 80, 6, 2);");
        Execute(db, "INSERT INTO traffic_h VALUES (1796410800, '10.99.99.99', '1.1.1.1', 6, 443, 10, 20, 1, 1);");
        Execute(db, "INSERT INTO remotes VALUES ('1.1.1.1', 'AU', 'Australia', 'Sydney', -33.87, 151.21, 13335, 'Test Net');");
        Execute(db, "INSERT INTO fw VALUES (1796720935.5, 'Denied', 'in', '203.0.113.7', '192.168.50.10', 'UDP', 67, 68, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL);");
        Execute(db, "INSERT INTO events VALUES (1796411756.25, 5, 'WAN up');");
    }

    private static void Execute(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Each test gets its own target file. A test that runs the import twice uses the SAME file,
    /// which is the point: a re-run must be safe against the database it already wrote.
    /// </summary>
    private Store OpenTarget(string? name = null) => new(Path.Combine(_dir, name ?? Guid.NewGuid().ToString("N")));

    [Fact]
    public void Names_land_on_the_inventory_where_the_ip_maps_to_exactly_one_device()
    {
        using var target = OpenTarget();
        var report = LegacyImport.Run(_legacyPath, target);

        // Two names, both on IPs that appear in traffic, so both map cleanly.
        Assert.Equal(2, report.NamesFound);
        Assert.Equal(2, report.NamesImported);
        Assert.Equal(0, report.NamesSkippedAmbiguous);
        Assert.Equal(0, report.NamesSkippedNoMapping);

        // The names are owner-typed names on the device rows, keyed by the IP stand-in.
        var desk = target.Devices().Single(d => d.Name == "Desk");
        Assert.Equal("192.168.50.10", desk.Mac); // the key IS the IP until a real MAC arrives
        var tablet = target.Devices().Single(d => d.Name == "Tablet");
        Assert.Equal("192.168.50.11", tablet.Mac);
    }

    [Fact]
    public void A_name_whose_ip_is_unknown_is_counted_not_imported()
    {
        // A third name whose IP was never seen in traffic: no device row, counted, skipped.
        using (var db = new SqliteConnection($"Data Source={_legacyPath};Pooling=False;"))
        {
            db.Open();
            var names = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["192.168.50.10"] = "Desk",
                ["192.168.50.77"] = "Ghost", // never seen in traffic -> no device row
            });
            Execute(db, "UPDATE kv SET v = @v WHERE k = 'names';", ("@v", names));
        }

        using var target = OpenTarget();
        var report = LegacyImport.Run(_legacyPath, target);

        Assert.Equal(2, report.NamesFound);
        Assert.Equal(1, report.NamesImported);
        Assert.Equal(0, report.NamesSkippedAmbiguous);
        Assert.Equal(1, report.NamesSkippedNoMapping);
        // The ghost IP has no device row at all: nothing was invented for it.
        Assert.DoesNotContain("192.168.50.77", target.Devices().Select(d => d.Mac));
    }

    [Fact]
    public void Every_traffic_row_moves_under_its_device_key()
    {
        using var target = OpenTarget();
        var report = LegacyImport.Run(_legacyPath, target);

        // Three minute rows: .10, .11 and .99 all get device rows (every distinct lan IP in
        // either traffic table does), so all three move. All three hourly rows move too,
        // including 10.99.99.99, which only ever appears in the hourly table. Nothing skipped.
        Assert.Equal(3, report.TrafficMinuteRows);
        Assert.Equal(3, report.TrafficHourRows);
        Assert.Equal(0, report.TrafficRowsSkipped);

        // The minute row for .11 is now keyed by "192.168.50.11".
        var rows = target.Query("SELECT COUNT(*) FROM traffic WHERE lan = '192.168.50.11';",
            r => r.Read() ? r.GetInt32(0) : 0);
        Assert.Equal(1, rows);
    }

    [Fact]
    public void An_ip_already_held_by_a_real_mac_is_ambiguous_and_its_rows_are_skipped()
    {
        // Pre-seed the target with a device that already holds 192.168.50.10 under a real MAC.
        // The legacy IP now belongs to two devices: the import must skip it, not guess.
        using var target = OpenTarget();
        target.TouchDevice("001B63AABBCC", "192.168.50.10", DateTimeOffset.UtcNow.AddHours(-1));

        var report = LegacyImport.Run(_legacyPath, target);

        // The name for .10 is ambiguous (a real MAC row holds the IP): skipped.
        Assert.Equal(1, report.NamesSkippedAmbiguous);
        // Only the .10 rows are skipped: one minute row + one hourly row = two skipped.
        // .11 and .99 move; 10.99.99.99 moves too - the device pass reads BOTH traffic tables,
        // so an IP that only ever appears in the hourly table still gets a device row.
        Assert.Equal(2, report.TrafficMinuteRows);
        Assert.Equal(2, report.TrafficHourRows);
        Assert.Equal(2, report.TrafficRowsSkipped);

        // The pre-seeded device keeps its name untouched: the import never overwrites a real row.
        var desk = target.Devices().Single(d => d.Mac == "001B63AABBCC");
        Assert.Null(desk.Name);
    }

    [Fact]
    public void Remotes_and_events_move_over_with_counts()
    {
        using var target = OpenTarget();
        var report = LegacyImport.Run(_legacyPath, target);

        Assert.Equal(1, report.RemotesImported);
        Assert.Equal(2, report.EventsImported); // one fw row, one router event
        Assert.Equal(0, report.EventsSkipped);

        var fw = target.Query("SELECT COUNT(*) FROM events WHERE kind = 'fw';",
            r => r.Read() ? r.GetInt32(0) : 0);
        Assert.Equal(1, fw);
        var ev = target.Query("SELECT COUNT(*) FROM events WHERE kind = 'event';",
            r => r.Read() ? r.GetInt32(0) : 0);
        Assert.Equal(1, ev);
    }

    [Fact]
    public void The_legacy_file_is_never_written_to()
    {
        // The import opens the copy read-only, so it can only read. Compare the bytes after the
        // run: a write would change the file, and a failed read-only open would throw before
        // this point anyway. SQLite holds the file while the connection is open, so the
        // comparison happens after the store - and the import - are disposed.
        var before = File.ReadAllBytes(_legacyPath);
        using (var target = OpenTarget())
        {
            LegacyImport.Run(_legacyPath, target);
        }
        var after = File.ReadAllBytes(_legacyPath);
        Assert.Equal(before, after);
    }

    [Fact]
    public void Running_the_import_twice_replaces_not_doubles_the_rows()
    {
        // A re-run must be safe: the same legacy rows land on the same keys, and the upsert
        // replaces the values it already holds instead of adding to them. Both runs use the
        // same target file - that is the whole test.
        using (var target = OpenTarget("rerun")) LegacyImport.Run(_legacyPath, target);
        using (var target = OpenTarget("rerun"))
        {
            var report = LegacyImport.Run(_legacyPath, target);
            Assert.Equal(3, report.TrafficMinuteRows);

            var total = target.Query("SELECT up FROM traffic WHERE t = 1797033660 AND lan = '192.168.50.11';",
                r => r.Read() ? r.GetInt64(0) : -1);
            Assert.Equal(50, total); // still 50, not 100
        }
    }

    [Fact]
    public void DeviceKeyForIp_accepts_plain_ipv4_and_rejects_the_rest()
    {
        Assert.Equal("192.168.50.10", LegacyImport.DeviceKeyForIp("192.168.50.10"));
        Assert.Null(LegacyImport.DeviceKeyForIp(null));
        Assert.Null(LegacyImport.DeviceKeyForIp("not-an-ip"));
        Assert.Null(LegacyImport.DeviceKeyForIp("fe80::1"));
    }
}
