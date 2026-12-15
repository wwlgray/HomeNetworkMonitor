using System.Text;
using System.Text.Json;
using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Database;

namespace HomeNetworkMonitor.Tests;

public class StoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"hnm-tests-{Guid.NewGuid():N}.db");
    private readonly List<Database.Store> _open = [];

    /// <summary>
    /// Opens the test database and tracks it. On Windows an open file cannot be deleted, so every
    /// connection has to be closed before the files go - that is what <see cref="Dispose"/> does.
    /// </summary>
    private Database.Store Open()
    {
        var store = new Database.Store(_path);
        _open.Add(store);
        return store;
    }

    public void Dispose()
    {
        foreach (var store in _open) store.Dispose();
        _open.Clear();

        // Microsoft.Data.Sqlite does not let go of the file handle when the connection is disposed -
        // it keeps it for reuse - and on Windows a file in use cannot be deleted. The database file
        // and its WAL sidecars are scratch for the next run anyway, so they go on the next start
        // rather than here. What matters is that nothing is left holding them.
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
            TryDelete(file);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { /* still held; the next run's Open() replaces it */ }
    }

    [Fact]
    public void The_schema_is_created_and_versioned()
    {
        using (var store = Open())
        {
            Assert.Equal(Store.SchemaVersion, store.Query("PRAGMA user_version;", r => { r.Read(); return r.GetInt64(0); }));
            Assert.False(store.AdminIsSet);
            Assert.Equal(0, store.SnapshotCount);
        }

        // Reopening the same file must not rebuild anything: the version is already where it belongs.
        using (var store = Open())
            Assert.Equal(Store.SchemaVersion, store.Query("PRAGMA user_version;", r => { r.Read(); return r.GetInt64(0); }));
    }

    [Fact]
    public void The_expected_tables_exist()
    {
        using var store = Open();
        var tables = store.Query(
            "SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name;",
            r => { var names = new List<string>(); while (r.Read()) names.Add(r.GetString(0)); return names; });
        // v2 adds the ingest tables: flows, traffic rollups, events and the remote cache.
        // v4 adds the device inventory: devices and their IP history.
        // v5 adds the push history: the memory of which history requests were answered.
        // v6 adds the radio link's readings; v7 each device's per-minute speed; v8 the Health tab's
        // key-machine checks, daily WAN use and WAN state changes.
        // v9 the alerts home raised.
        Assert.Equal(["admin", "alerts", "device_ips", "device_rates", "devices", "events", "flows", "machine_checks", "push_history", "radio_samples", "remotes",
                      "settings", "snapshots", "traffic", "traffic_d", "traffic_h", "wan_events", "wan_usage"], tables);
    }

    [Fact]
    public void A_setting_is_stored_and_replaced()
    {
        using var store = Open();
        store.SetSetting("title", "First");
        Assert.Equal("First", store.GetSetting("title"));
        store.SetSetting("title", "Second");
        Assert.Equal("Second", store.GetSetting("title"));
        Assert.Equal("Second", store.AllSettings()["title"]);
    }

    [Fact]
    public void A_null_setting_removes_its_value()
    {
        using var store = Open();
        store.SetSetting("router_address", "https://192.168.50.1");
        store.SetSetting("router_address", null);
        Assert.Null(store.GetSetting("router_address"));
    }

    [Fact]
    public void Secrets_are_marked_so_the_page_can_tell_they_are_set()
    {
        using var store = Open();
        store.SetSetting("router_password", "hunter2-hunter2", isSecret: true);
        store.SetSetting("title", "Home Network Monitor");
        Assert.Equal(["router_password"], store.SecretKeys());
        Assert.Equal(2, store.AllSettings().Count);
    }

    [Fact]
    public void The_admin_is_one_row_and_can_be_replaced()
    {
        using var store = Open();
        Assert.Null(store.GetAdmin());

        var hash = PasswordHash.Hash("correct horse battery staple", iterations: PasswordHash.MinimumIterations);
        store.SetAdmin("admin", hash);
        Assert.True(store.AdminIsSet);
        Assert.Equal(("admin", hash), store.GetAdmin());

        store.SetAdmin("root", hash);
        Assert.Equal(("root", hash), store.GetAdmin());
        Assert.Equal(1, store.Query("SELECT COUNT(*) FROM admin;", r => { r.Read(); return r.GetInt32(0); }));
    }

    [Fact]
    public void A_snapshot_comes_back_out_in_the_order_it_went_in()
    {
        using var store = Open();
        var key = Encoding.UTF8.GetBytes(SnapshotSigner.NewKey());
        var first = Sample(new DateTimeOffset(2026, 12, 13, 9, 0, 0, TimeSpan.Zero));
        var second = Sample(new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero));

        store.AddSnapshot(first, SignedSnapshot.Create(first, key).Signature);
        store.AddSnapshot(second, SignedSnapshot.Create(second, key).Signature);
        Assert.Equal(2, store.SnapshotCount);

        var latest = store.LatestSnapshot();
        Assert.NotNull(latest);
        Assert.Equal(second.TakenAt, latest.Value.TakenAt);
        // The payload as raw bytes, the signature as the base64 string the database holds.
        Assert.True(SnapshotSigner.Verify(key, Encoding.UTF8.GetBytes(latest.Value.Payload), latest.Value.Signature));

        // A snapshot comes back out as the same values it went in as. The collections are compared
        // element by element because the JSON reader hands back List<T>, not the array that went in.
        var back = JsonSerializer.Deserialize<Snapshot>(latest.Value.Payload, Snapshot.Json);
        Assert.Equal(second.TakenAt, back!.TakenAt);
        Assert.Equal(second.WindowSeconds, back.WindowSeconds);
        Assert.Equal(second.Router, back.Router);
        Assert.Equal(second.Totals, back.Totals);
        Assert.Equal(second.Devices, back.Devices);
        Assert.Equal(second.Router_.Ok, back.Router_.Ok);
        Assert.Equal(second.Router_.Error, back.Router_.Error);
        Assert.Equal(second.Router_.Wan, back.Router_.Wan);
        Assert.Equal(second.Router_.DownKbps, back.Router_.DownKbps);
        Assert.Equal(second.Router_.UpKbps, back.Router_.UpKbps);

        // An empty database has no newest snapshot, and says so rather than throwing.
        using (var empty = Database.Store.InMemory())
            Assert.Null(empty.LatestSnapshot());
    }

    [Fact]
    public void Pruning_keeps_the_newest_and_drops_the_rest()
    {
        using var store = Open();
        var key = Encoding.UTF8.GetBytes(SnapshotSigner.NewKey());
        for (var i = 0; i < 5; i++)
        {
            var snapshot = Sample(new DateTimeOffset(2026, 12, 13, i, 0, 0, TimeSpan.Zero));
            store.AddSnapshot(snapshot, SignedSnapshot.Create(snapshot, key).Signature);
        }

        // Keep 2 newest, drop anything older than 02:00 - so 00:00 and 01:00 go.
        var remaining = store.PruneSnapshots(2, new DateTimeOffset(2026, 12, 13, 2, 0, 0, TimeSpan.Zero));
        Assert.Equal(3, remaining);
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 4, 0, 0, TimeSpan.Zero), store.LatestSnapshot()!.Value.TakenAt);
    }

    private static Snapshot Sample(DateTimeOffset takenAt) => new()
    {
        TakenAt = takenAt,
        WindowSeconds = 300,
        Router = "none",
        Totals = new SnapshotTotals { UpBytes = 0, DownBytes = 0, Flows = 0, Devices = 0, Remotes = 0, Blocked = 0 },
        Devices = [],
        Router_ = new SnapshotRouter { Ok = false, Error = "not polled", DownKbps = 0, UpKbps = 0 },
    };
}