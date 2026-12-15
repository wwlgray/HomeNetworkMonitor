using System.Net;
using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Web.Controllers;
using HomeNetworkMonitor.Web.Data;
using HomeNetworkMonitor.Web.Database;
using HomeNetworkMonitor.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace HomeNetworkMonitor.Web.Tests;

/// <summary>
/// The SQL Server half, on LocalDB: the SQL Server scripts on an empty database (twice), and the
/// paths that differ by provider - the nonce claim's raw SQL (a replay must be a 401, not a 500)
/// and the dashboard's queries, translated by SQL Server rather than SQLite. Each run makes its own
/// throwaway database and drops it. LocalDB only, never a real server: on a machine without
/// LocalDB these tests pass without running, and say so on the console.
/// </summary>
public sealed class SqlServerTests : IAsyncLifetime
{
    private const string Server = @"(localdb)\MSSQLLocalDB";
    private readonly string _name = "HnmTest_" + Guid.NewGuid().ToString("N");
    private bool _available;

    private string Master => new SqlConnectionStringBuilder { DataSource = Server, InitialCatalog = "master", IntegratedSecurity = true, ConnectTimeout = 15 }.ConnectionString;
    private string Database => new SqlConnectionStringBuilder { DataSource = Server, InitialCatalog = _name, IntegratedSecurity = true, ConnectTimeout = 15 }.ConnectionString;

    public async Task InitializeAsync()
    {
        try
        {
            await using var master = new SqlConnection(Master);
            await master.OpenAsync();
            await using var create = new SqlCommand($"CREATE DATABASE [{_name}]", master);
            await create.ExecuteNonQueryAsync();
            _available = true;
        }
        catch (Exception ex) when (ex is SqlException or PlatformNotSupportedException or InvalidOperationException or ArgumentException)
        {
            // No LocalDB (Linux CI, a machine without it): nothing to run against.
            Console.WriteLine($"SqlServerTests: LocalDB not available here ({ex.GetType().Name}); skipped.");
        }
    }

    public async Task DisposeAsync()
    {
        if (!_available) return;
        SqlConnection.ClearAllPools();
        await using var master = new SqlConnection(Master);
        await master.OpenAsync();
        await using var drop = new SqlCommand($"ALTER DATABASE [{_name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_name}];", master);
        await drop.ExecuteNonQueryAsync();
    }

    private async Task<HnmDbContext> ReadyAsync()
    {
        await using (var connection = new SqlConnection(Database))
        {
            await connection.OpenAsync();
            var folder = SchemaScripts.Folder(AppContext.BaseDirectory, DatabaseProvider.SqlServer);
            await SchemaScripts.ApplyAsync(connection, DatabaseProvider.SqlServer, folder);
            // The runner skips recorded scripts, so forget them and run every one again: the SQL
            // Server scripts must stay safe to run by hand a second time.
            await using (var forget = connection.CreateCommand())
            {
                forget.CommandText = "DELETE FROM dbo.SiteSchemaScript";
                await forget.ExecuteNonQueryAsync();
            }
            await SchemaScripts.ApplyAsync(connection, DatabaseProvider.SqlServer, folder);
        }
        var options = new DbContextOptionsBuilder<HnmDbContext>();
        SiteDatabase.Configure(options, DatabaseProvider.SqlServer, Database);
        return new HnmDbContext(options.Options);
    }

    [Fact]
    public async Task The_scripts_apply_twice_and_record_themselves()
    {
        if (!_available) return;
        await using var db = await ReadyAsync();
        var applied = await db.Database.SqlQueryRaw<string>("SELECT Script AS Value FROM dbo.SiteSchemaScript").ToListAsync();
        Assert.Equal(["001_CreateSiteTables", "002_CreateNetworkTables", "003_AddDeviceFirstSeen"], applied.Order());
        // The model reads every table the scripts made, and the columns later scripts added.
        Assert.Equal(0, await db.NetworkSnapshots.CountAsync());
        Assert.Equal(0, await db.Set<NetworkSnapshotDevice>().CountAsync(d => d.FirstSeenUnix != null));
        Assert.Equal(0, await db.SiteAdmins.CountAsync());
        Assert.Equal(0, await db.SiteSettings.CountAsync());
    }

    [Fact]
    public async Task A_replayed_push_is_a_401_and_the_dashboard_reads_what_was_pushed()
    {
        if (!_available) return;
        await using var db = await ReadyAsync();
        var keys = PushSigner.GenerateKeyPair();
        db.NetworkPushKeys.Add(new NetworkPushKey { Name = "Home", PublicKeyPem = keys.PublicKeyPem, Mod_Date = DateTime.UtcNow, Mod_User = "test" });
        await db.SaveChangesAsync();

        var (app, address) = await NetworkPushTests.StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var snapshot = new SnapshotPush
            {
                TakenAt = DateTimeOffset.UtcNow, WindowSeconds = 30, Router = "peplink", RouterOk = true,
                Totals = new SnapshotTotals { UpBytes = 100, DownBytes = 200, Flows = 5, Devices = 1, Remotes = 1, Blocked = 0 },
                Router_ = new SnapshotRouter { Ok = true, Wan = [new SnapshotWan { Id = 1, Name = "WAN 1", Status = "Connected", Led = "green" }] },
                Devices = [new PushDevice { DeviceKey = "0123456789abcdef", Name = "laptop", UpBytes = 60, DownBytes = 120, Flows = 3, Remotes = 1, Online = true }],
            };
            var envelope = NetworkPushTests.Envelope(PushKinds.Snapshot, PushPayloadJson.Write(snapshot), keys.PrivateKeyPem, nonce: "sql-server-nonce-1");
            var body = await envelope.ReadAsByteArrayAsync();
            HttpContent Again() => new ByteArrayContent(body) { Headers = { { "Content-Type", "application/json" } } };

            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(NetworkPushController.PushPath, Again())).StatusCode);
            var replay = await client.PostAsync(NetworkPushController.PushPath, Again());
            Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);

            var rollup = new RollupPush
            {
                WindowStart = DateTimeOffset.UtcNow.AddMinutes(-10), WindowSeconds = 300,
                Totals = new SnapshotTotals { UpBytes = 5, DownBytes = 6, Flows = 1, Devices = 1, Remotes = 1, Blocked = 0 },
                Devices = [new PushDevice { DeviceKey = "0123456789abcdef", Name = "laptop", UpBytes = 5, DownBytes = 6, Flows = 1, Remotes = 1 }],
            };
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(NetworkPushController.PushPath,
                NetworkPushTests.Envelope(PushKinds.Rollup, PushPayloadJson.Write(rollup), keys.PrivateKeyPem))).StatusCode);
        }
        finally { await app.StopAsync(); }

        // The dashboard's queries, translated by SQL Server: stats (with the 30-day inventory
        // join), the status line, the link tab.
        db.ChangeTracker.Clear();
        var controller = new NetworkLiveController(db, new SiteSettings(db, TimeProvider.System))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
        var stats = Assert.IsType<JsonResult>(await controller.DashboardStats("24h", CancellationToken.None));
        var json = System.Text.Json.JsonSerializer.Serialize(stats.Value);
        Assert.Contains("\"device_key\":\"0123456789abcdef\"", json);
        Assert.IsType<ContentResult>(await controller.Status(CancellationToken.None));
        Assert.IsType<JsonResult>(await controller.Link("24h", CancellationToken.None));

        // And the prune runs on SQL Server too.
        var settings = new SiteSettings(db, TimeProvider.System);
        Assert.True(await new NetworkRetention(db, settings, TimeProvider.System).PruneAsync() >= 0);
    }
}
