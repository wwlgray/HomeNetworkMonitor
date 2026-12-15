using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Web.Controllers;
using HomeNetworkMonitor.Web.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomeNetworkMonitor.Web.Tests;

/// <summary>
/// The push endpoint over HTTP: what home POSTs is verified (signature, freshness, nonce)
/// or refused with a 401 and nothing written; a verified push lands in the tables and the
/// answer carries the history requests home has not filled yet.
/// </summary>
public class NetworkPushTests : IDisposable
{
    private readonly (string Private, string Public) keys = PushSigner.GenerateKeyPair();
    private string PrivateKeyPem => keys.Private;
    private string PublicKeyPem => keys.Public;
    private readonly HnmDbContext db;

    public NetworkPushTests()
    {
        db = TestDb.Create(nameof(NetworkPushTests));
        db.NetworkPushKeys.Add(new NetworkPushKey
        {
            Name = "Home",
            PublicKeyPem = PublicKeyPem,
            Mod_Date = DateTime.UtcNow,
            Mod_User = "test",
        });
        db.SaveChanges();
    }

    public void Dispose() => db.Dispose();

    internal static async Task<(WebApplication App, string Address)> StartAsync(HnmDbContext db)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(NetworkPushController).Assembly);
        builder.Services.AddRateLimiter(options => options.AddFixedWindowLimiter(NetworkPushController.RateLimitPolicy, o => { o.PermitLimit = 1000; o.Window = TimeSpan.FromMinutes(1); }));
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped<HomeNetworkMonitor.Web.Services.SiteSettings>();
        var app = builder.Build();
        app.UseRouting(); app.UseRateLimiter();
        app.MapControllers();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return (app, address);
    }

    internal static StringContent Envelope(string kind, string payloadJson, string privateKeyPem, DateTimeOffset? timestamp = null, string? nonce = null)
    {
        // A chosen nonce must be SIGNED, not pasted on afterwards: the signature covers the
        // envelope with the nonce in it, so the envelope is built with the nonce fixed from
        // the start. PushEnvelope.Create generates a random one when no nonce is given.
        var envelope = nonce is null
            ? PushEnvelope.Create(kind, payloadJson, privateKeyPem, timestamp)
            : SignedWith(kind, payloadJson, privateKeyPem, timestamp, nonce);
        return new StringContent(JsonSerializer.Serialize(envelope, PushEnvelope.Json), Encoding.UTF8, "application/json");
    }

    /// <summary>The same signing PushEnvelope.Create does, with the nonce fixed instead of
    /// random. The signature covers the bytes with the nonce in place.</summary>
    private static PushEnvelope SignedWith(string kind, string payloadJson, string privateKeyPem, DateTimeOffset? timestamp, string nonce)
    {
        var envelope = new PushEnvelope
        {
            Kind = kind,
            Timestamp = timestamp ?? DateTimeOffset.UtcNow,
            Nonce = nonce,
            Payload = payloadJson,
            Signature = "",
        };
        var unsigned = JsonSerializer.SerializeToUtf8Bytes(envelope with { Signature = "" }, PushEnvelope.Json);
        var signature = PushSigner.Sign(privateKeyPem, unsigned);
        return envelope with { Signature = Convert.ToBase64String(signature) };
    }

    private static StringContent RawEnvelope(string json) =>
        new(json, Encoding.UTF8, "application/json");

    [Fact]
    public async Task AVerifiedSnapshotIsStoredAndReplacesThePreviousOne()
    {
        var (app, address) = await StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var snapshot = new SnapshotPush
            {
                TakenAt = DateTimeOffset.UtcNow,
                WindowSeconds = 30,
                Router = "peplink",
                Totals = new SnapshotTotals { UpBytes = 100, DownBytes = 200, Flows = 5, Devices = 2, Remotes = 3, Blocked = 1 },
                Router_ = new SnapshotRouter
                {
                    Ok = true,
                    Wan = [new SnapshotWan { Id = 1, Name = "WAN 1", Status = "Connected", Led = "green", Ip = "203.0.113.7", DownKbps = 900, UpKbps = 90 }],
                    DownKbps = 12.5,
                    UpKbps = 3.25,
                },
                Devices = [new PushDevice { DeviceKey = "0123456789abcdef", Name = "laptop", UpBytes = 60, DownBytes = 120, Flows = 3, Remotes = 2, Online = true }],
                Orgs = [new SnapshotOrg { Org = "Example Inc", Country = "US", UpBytes = 40, DownBytes = 80, Flows = 2, Remotes = 1 }],
                Points = [new SnapshotPoint { Lat = 28.3, Lon = -81.6, Country = "US", City = "Springfield", Org = "Example Inc", UpBytes = 40, DownBytes = 80, Remotes = 1 }],
                Timeline = [new SnapshotBucket { T = 1734190000, UpBytes = 10, DownBytes = 20 }],
                LiveUpBps = 1000,
                LiveDownBps = 2000,
                RouterOk = true,
            };
            var first = await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Snapshot, PushPayloadJson.Write(snapshot), PrivateKeyPem));
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);

            // A second snapshot replaces the first: the page reads the newest row only.
            var second = await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Snapshot, PushPayloadJson.Write(snapshot), PrivateKeyPem));
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);

            var stored = await db.NetworkSnapshots.OrderByDescending(s => s.SnapshotID_PK).SingleAsync();
            Assert.Single(await db.NetworkSnapshots.ToListAsync());
            Assert.Equal("peplink", stored.Router);
            Assert.Equal(200, stored.DownBytes);
            Assert.Single(stored.Wan);
            Assert.Equal("203.0.113.7", stored.Wan[0].Ip);
            Assert.Equal(900, stored.Wan[0].DownKbps);
            Assert.Equal(90, stored.Wan[0].UpKbps);
            Assert.Single(stored.DeviceRows);
            Assert.Single(stored.Orgs);
            Assert.Single(stored.Points);
            Assert.Single(stored.Timeline);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task The_site_stats_show_the_same_panels_as_home_from_what_was_pushed()
    {
        // Home's dashboard shows services, top remote hosts, map destinations, company ASNs,
        // country names, and each device's vendor, tags and live speed. The site's stats must
        // build the same from the pushes - and still carry no address.
        var (app, address) = await StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var now = DateTimeOffset.UtcNow;
            PushService[] services = [new PushService { Proto = 6, Rport = 443, Service = "HTTPS", ProtoName = "tcp", UpBytes = 10, DownBytes = 90, Flows = 4, Devices = 2 }];
            PushRemote[] remotes = [new PushRemote { RemoteKey = "aaaabbbbccccdddd", Org = "Example Inc", Cc = "US", City = "Springfield", CountryName = "United States", UpBytes = 5, DownBytes = 50, Last = now.ToUnixTimeSeconds(), Ports = [443, 80] }];
            SnapshotPoint[] points = [new SnapshotPoint { Lat = 39.8, Lon = -89.6, Country = "US", City = "Springfield", CountryName = "United States", Org = "Example Inc", UpBytes = 5, DownBytes = 50, Remotes = 1 }];
            SnapshotOrg[] orgs = [new SnapshotOrg { Org = "Example Inc", Asn = 64500, Country = "US", CountryName = "United States", UpBytes = 5, DownBytes = 50, Flows = 4, Remotes = 1 }];
            var snapshot = new SnapshotPush
            {
                TakenAt = now,
                WindowSeconds = 30,
                Router = "peplink",
                Totals = new SnapshotTotals { UpBytes = 5, DownBytes = 50, Flows = 4, Devices = 1, Remotes = 1, Blocked = 0 },
                Router_ = new SnapshotRouter
                {
                    Ok = true,
                    Wan = [new SnapshotWan { Id = 1, Name = "WAN 1", Status = "Connected", Led = "green", Type = "ethernet", Uptime = 7200 }],
                },
                Devices = [new PushDevice { DeviceKey = "0123456789abcdef", Name = "laptop", UpBytes = 5, DownBytes = 50, Flows = 4, Remotes = 1, Online = true, Vendor = "Example Devices", Tags = ["work"], RateBps = 12000, ConnType = "ethernet" }],
                Orgs = orgs, Points = points, Services = services, Remotes = remotes,
                RouterOk = true,
            };
            var rollup = new RollupPush
            {
                WindowStart = now.AddMinutes(-10),
                WindowSeconds = 300,
                Totals = new SnapshotTotals { UpBytes = 5, DownBytes = 50, Flows = 4, Devices = 1, Remotes = 1, Blocked = 0 },
                Devices = [new PushDevice { DeviceKey = "0123456789abcdef", Name = "laptop", UpBytes = 5, DownBytes = 50, Flows = 4, Remotes = 1 }],
                Orgs = orgs, Points = points, Services = services, Remotes = remotes,
            };
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Snapshot, PushPayloadJson.Write(snapshot), PrivateKeyPem))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Rollup, PushPayloadJson.Write(rollup), PrivateKeyPem))).StatusCode);

            var controller = new NetworkLiveController(db, new HomeNetworkMonitor.Web.Services.SiteSettings(db, TimeProvider.System))
            {
                ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() },
            };
            var result = Assert.IsType<Microsoft.AspNetCore.Mvc.JsonResult>(await controller.DashboardStats("1h", CancellationToken.None));
            var json = JsonSerializer.Serialize(result.Value, (JsonSerializerOptions?)result.SerializerSettings);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var service = root.GetProperty("services").EnumerateArray().Single();
            Assert.Equal("tcp", service.GetProperty("proto_name").GetString());
            Assert.Equal(443, service.GetProperty("rport").GetInt32());
            var remote = root.GetProperty("remotes").EnumerateArray().Single();
            Assert.Equal("Example Inc", remote.GetProperty("org").GetString());
            Assert.Equal("Springfield", remote.GetProperty("city").GetString());
            Assert.Equal([443, 80], remote.GetProperty("ports").EnumerateArray().Select(p => p.GetInt32()));
            var point = root.GetProperty("points").EnumerateArray().Single();
            Assert.Equal("United States", point.GetProperty("country").GetString());
            Assert.Equal("Example Inc", point.GetProperty("orgs")[0].GetString());
            Assert.Equal(64500, root.GetProperty("orgs")[0].GetProperty("asn").GetInt64());
            Assert.Equal("United States", root.GetProperty("countries")[0].GetProperty("country").GetString());
            var device = root.GetProperty("inventory").EnumerateArray().Single();
            Assert.Equal("Example Devices", device.GetProperty("vendor").GetString());
            Assert.Equal("work", device.GetProperty("tags")[0].GetString());
            Assert.Equal(12000, device.GetProperty("rate_bps").GetDouble());
            var wan = root.GetProperty("router").GetProperty("wan")[0];
            Assert.Equal("ethernet", wan.GetProperty("type").GetString());
            Assert.Equal(7200, wan.GetProperty("uptime").GetInt64());
            Assert.Equal("ethernet", root.GetProperty("router").GetProperty("clients")[0].GetProperty("type").GetString());

            // Still address-free: no IPv4 address, no MAC, and the remote host's key is not echoed.
            Assert.DoesNotMatch(@"\b\d{1,3}(\.\d{1,3}){3}\b", json);
            Assert.DoesNotMatch(@"\b[0-9A-Fa-f]{2}([:-][0-9A-Fa-f]{2}){5}\b", json);
            Assert.DoesNotContain("aaaabbbbccccdddd", json);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task First_seen_is_homes_value_and_never_the_snapshot_time()
    {
        // The bug: an online device with no traffic rollup in the last 30 days (a printer, an idle
        // phone) got first_seen = the snapshot's time, so the New & returning card called it new,
        // "first seen 13s ago", on every refresh. Home now sends its inventory's first sighting.
        var (app, address) = await StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var now = DateTimeOffset.UtcNow;
            var yesterday = now.AddHours(-29).ToUnixTimeSeconds();
            var lastMonth = now.AddDays(-40).ToUnixTimeSeconds();
            var anHourAgo = now.AddHours(-1).ToUnixTimeSeconds();
            PushDevice Online(string key, string name, long? firstSeen, long up = 0) => new()
            {
                DeviceKey = key, Name = name, UpBytes = up, DownBytes = 0, Flows = 0, Remotes = 0, Online = true, RateBps = 0, FirstSeen = firstSeen,
            };
            var snapshot = new SnapshotPush
            {
                TakenAt = now,
                WindowSeconds = 30,
                Router = "peplink",
                Totals = new SnapshotTotals { UpBytes = 0, DownBytes = 0, Flows = 0, Devices = 4, Remotes = 0, Blocked = 0 },
                Router_ = new SnapshotRouter { Ok = true },
                Devices =
                [
                    Online("1111111111111111", "quiet printer", yesterday),
                    Online("2222222222222222", "older home build", null),
                    Online("3333333333333333", "new phone", anHourAgo),
                    Online("4444444444444444", "busy laptop", lastMonth),
                ],
                RouterOk = true,
            };
            // The laptop moved traffic ten minutes ago; its rollup is not its first sighting.
            var rollup = new RollupPush
            {
                WindowStart = now.AddMinutes(-10),
                WindowSeconds = 300,
                Totals = new SnapshotTotals { UpBytes = 5, DownBytes = 50, Flows = 4, Devices = 1, Remotes = 1, Blocked = 0 },
                Devices = [new PushDevice { DeviceKey = "4444444444444444", Name = "busy laptop", UpBytes = 5, DownBytes = 50, Flows = 4, Remotes = 1 }],
            };
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Snapshot, PushPayloadJson.Write(snapshot), PrivateKeyPem))).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Rollup, PushPayloadJson.Write(rollup), PrivateKeyPem))).StatusCode);

            var controller = new NetworkLiveController(db, new HomeNetworkMonitor.Web.Services.SiteSettings(db, TimeProvider.System))
            {
                ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() },
            };
            var result = Assert.IsType<Microsoft.AspNetCore.Mvc.JsonResult>(await controller.DashboardStats("1h", CancellationToken.None));
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result.Value, (JsonSerializerOptions?)result.SerializerSettings));
            var firstSeen = doc.RootElement.GetProperty("inventory").EnumerateArray().ToDictionary(
                d => d.GetProperty("name").GetString()!,
                d => d.TryGetProperty("first_seen", out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : (long?)null);

            Assert.Equal(yesterday, firstSeen["quiet printer"]);
            Assert.Null(firstSeen["older home build"]); // unknown, not "now"
            Assert.Equal(anHourAgo, firstSeen["new phone"]);
            Assert.Equal(lastMonth, firstSeen["busy laptop"]); // home's value beats the rollup's
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Theory]
    [InlineData(NetworkPushController.PushPath)]
    [InlineData(NetworkPushController.LegacyPushPath)]
    public async Task BothPushPathsAcceptAVerifiedPush(string path)
    {
        // /network/push is the one home uses (the live host swallows /api/*); the old path stays
        // so a local run or an older home build still lands.
        var (app, address) = await StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var snapshot = new SnapshotPush
            {
                TakenAt = DateTimeOffset.UtcNow, WindowSeconds = 30, Router = "none",
                Totals = new SnapshotTotals { UpBytes = 1, DownBytes = 2, Flows = 3, Devices = 4, Remotes = 5, Blocked = 6 },
                Router_ = new SnapshotRouter { Ok = false },
            };
            var response = await client.PostAsync(path, Envelope(PushKinds.Snapshot, PushPayloadJson.Write(snapshot), PrivateKeyPem));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Single(await db.NetworkSnapshots.ToListAsync());
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task AnythingThatFailsVerificationGetsA401AndWritesNothing()
    {
        var (app, address) = await StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var snapshot = new SnapshotPush
            {
                TakenAt = DateTimeOffset.UtcNow,
                WindowSeconds = 30,
                Router = "none",
                Totals = new SnapshotTotals { UpBytes = 1, DownBytes = 2, Flows = 3, Devices = 4, Remotes = 5, Blocked = 6 },
                Router_ = new SnapshotRouter { Ok = false },
            };
            var json = PushPayloadJson.Write(snapshot);

            // Malformed body.
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync(NetworkPushController.PushPath, RawEnvelope("not json"))).StatusCode);
            // Wrong key: signed by another private key, so the signature does not verify.
            var (otherPrivate, _) = PushSigner.GenerateKeyPair();
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Snapshot, json, otherPrivate))).StatusCode);
            // Stale: older than the five-minute window.
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Snapshot, json, PrivateKeyPem, DateTimeOffset.UtcNow.AddMinutes(-10)))).StatusCode);
            // Replay: the same nonce twice.
            var replay = Envelope(PushKinds.Snapshot, json, PrivateKeyPem, nonce: "fixed-nonce-abc");
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(NetworkPushController.PushPath, replay)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync(NetworkPushController.PushPath, replay)).StatusCode);
            // Unknown kind.
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync(NetworkPushController.PushPath, Envelope("nonsense", json, PrivateKeyPem))).StatusCode);

            // Nothing was written by any of the refusals above: only the one accepted push
            // (the replay's first half) landed, and it is the only snapshot in the table.
            Assert.Single(await db.NetworkSnapshots.ToListAsync());
            Assert.Single(await db.NetworkPushNonces.ToListAsync());
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task ARollupAndEventsLandAndTheAnswerCarriesPendingHistoryRequests()
    {
        var (app, address) = await StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };

            db.NetworkHistoryRequests.Add(new NetworkHistoryRequest
            {
                RequestId = Guid.NewGuid().ToString(),
                From_Date = DateTime.UtcNow.AddDays(-40),
                To_Date = DateTime.UtcNow.AddDays(-35),
                Requested_Date = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();

            // A five-minute window that started five minutes ago.
            var windowStart = DateTimeOffset.UtcNow.AddMinutes(-5);
            var rollup = new RollupPush
            {
                WindowStart = windowStart,
                WindowSeconds = 300,
                Totals = new SnapshotTotals { UpBytes = 10, DownBytes = 20, Flows = 2, Devices = 1, Remotes = 1, Blocked = 0 },
                Devices = [new PushDevice { DeviceKey = "fedcba9876543210", Name = "phone", UpBytes = 10, DownBytes = 20, Flows = 2, Remotes = 1 }],
                Orgs = [new SnapshotOrg { Org = "Example Inc", Country = "US", UpBytes = 10, DownBytes = 20, Flows = 2, Remotes = 1 }],
            };
            var rollupAnswer = await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Rollup, PushPayloadJson.Write(rollup), PrivateKeyPem));
            Assert.Equal(HttpStatusCode.OK, rollupAnswer.StatusCode);
            var rollupBody = JsonSerializer.Deserialize<PushResponse>(await rollupAnswer.Content.ReadAsStringAsync());
            Assert.NotNull(rollupBody);
            Assert.Single(rollupBody!.HistoryRequests);
            Assert.Equal(1, await db.NetworkRollups.CountAsync());

            var events = new EventsPush
            {
                Events = [new SnapshotEvent { When = DateTimeOffset.UtcNow, Kind = "firewall", Severity = 5, Action = "Block", Direction = "in", Country = "CN", Org = "Example", Message = "dropped" }],
            };
            var eventsAnswer = await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Events, PushPayloadJson.Write(events), PrivateKeyPem));
            Assert.Equal(HttpStatusCode.OK, eventsAnswer.StatusCode);
            Assert.Single(await db.NetworkEvents.ToListAsync());
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task AHistoryAnswerIsStoredUnderTheHistorySourceAndClosesTheRequest()
    {
        var (app, address) = await StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var from = DateTime.UtcNow.AddDays(-40);
            db.NetworkHistoryRequests.Add(new NetworkHistoryRequest
            {
                RequestId = Guid.NewGuid().ToString(),
                From_Date = from,
                To_Date = from.AddDays(5),
                Requested_Date = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();

            // One five-minute window inside the requested range.
            var window = new DateTimeOffset(from.AddHours(1), TimeSpan.Zero);
            var answer = new RollupPush
            {
                WindowStart = window,
                WindowSeconds = 300,
                Totals = new SnapshotTotals { UpBytes = 5, DownBytes = 6, Flows = 1, Devices = 1, Remotes = 1, Blocked = 0 },
                Source = PushKinds.History,
            };
            var reply = await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.History, PushPayloadJson.Write(answer), PrivateKeyPem));
            Assert.Equal(HttpStatusCode.OK, reply.StatusCode);

            var stored = await db.NetworkRollups.SingleAsync();
            Assert.Equal(PushKinds.History, stored.Source);
            var request = await db.NetworkHistoryRequests.SingleAsync();
            Assert.NotNull(request.Filled_Date);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static RollupPush Window(DateTimeOffset start, int seconds, string source = PushKinds.Rollup, long down = 10) => new()
    {
        WindowStart = start,
        WindowSeconds = seconds,
        Totals = new SnapshotTotals { UpBytes = 1, DownBytes = down, Flows = 1, Devices = 1, Remotes = 1, Blocked = 0 },
        Source = source,
    };

    private static async Task<PushResponse> AnswerOf(HttpResponseMessage reply)
    {
        Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
        return JsonSerializer.Deserialize<PushResponse>(await reply.Content.ReadAsStringAsync(), PushPayloadJson.Options)!;
    }

    [Fact]
    public async Task The_first_rollup_files_a_request_for_the_month_before_it_and_only_one()
    {
        // On first connect the site holds nothing older than the rollup just pushed, so it asks
        // home for the month before it - once. The answer also says the site takes backfill
        // batches and link pushes.
        var (app, address) = await StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var now = DateTimeOffset.UtcNow;
            var start = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute / 5 * 5, 0, TimeSpan.Zero).AddMinutes(-5);

            var answer = await AnswerOf(await client.PostAsync(NetworkPushController.PushPath,
                Envelope(PushKinds.Rollup, PushPayloadJson.Write(Window(start, 300)), PrivateKeyPem)));

            Assert.True(answer.AcceptsBackfill);
            Assert.True(answer.AcceptsLink);
            var request = Assert.Single(answer.HistoryRequests);
            Assert.InRange((now - request.From).TotalDays, 29.5, 30.01);
            Assert.Equal(start.UtcDateTime, request.To.UtcDateTime, TimeSpan.FromSeconds(1));

            // The next rollup asks for nothing new while that one is pending.
            await client.PostAsync(NetworkPushController.PushPath,
                Envelope(PushKinds.Rollup, PushPayloadJson.Write(Window(start.AddMinutes(5), 300)), PrivateKeyPem));
            Assert.Single(await db.NetworkHistoryRequests.ToListAsync());
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task Backfill_batches_store_hourly_history_once_and_the_final_one_fills_the_request()
    {
        var (app, address) = await StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var from = DateTime.UtcNow.Date.AddDays(-10);
            var request = new NetworkHistoryRequest
            {
                RequestId = Guid.NewGuid().ToString(),
                From_Date = from,
                To_Date = from.AddHours(4),
                Requested_Date = DateTime.UtcNow,
            };
            db.NetworkHistoryRequests.Add(request);
            await db.SaveChangesAsync();
            var start = new DateTimeOffset(from, TimeSpan.Zero);

            BackfillPush Batch(int firstHour, bool final) => new()
            {
                RequestId = request.RequestId,
                Rollups = [Window(start.AddHours(firstHour), 3600, PushKinds.History), Window(start.AddHours(firstHour + 1), 3600, PushKinds.History)],
                Final = final,
            };

            await AnswerOf(await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Backfill, PushPayloadJson.Write(Batch(0, false)), PrivateKeyPem)));
            Assert.Null((await db.NetworkHistoryRequests.AsNoTracking().SingleAsync()).Filled_Date);

            // The same chunk again (a retry) changes nothing; the final chunk fills the request.
            await AnswerOf(await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Backfill, PushPayloadJson.Write(Batch(0, false)), PrivateKeyPem)));
            await AnswerOf(await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Backfill, PushPayloadJson.Write(Batch(2, true)), PrivateKeyPem)));

            var stored = await db.NetworkRollups.AsNoTracking().OrderBy(r => r.WindowStart_Date).ToListAsync();
            Assert.Equal(4, stored.Count);
            Assert.All(stored, r => Assert.Equal(PushKinds.History, r.Source));
            Assert.All(stored, r => Assert.Equal(3600, r.WindowSeconds));
            Assert.NotNull((await db.NetworkHistoryRequests.AsNoTracking().SingleAsync()).Filled_Date);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public void The_first_gap_is_the_oldest_uncovered_hour_or_more()
    {
        var from = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = from.AddDays(1);
        (DateTime, DateTime) W(double startHours, double hours) => (from.AddHours(startHours), from.AddHours(startHours + hours));

        // Nothing at all: the whole range.
        Assert.Equal((from, to), NetworkPushController.FirstGap([], from, to));
        // Covered from the start, a two-hour hole in the middle.
        Assert.Equal((from.AddHours(5), from.AddHours(7)), NetworkPushController.FirstGap([W(0, 5), W(7, 17)], from, to));
        // Holes shorter than an hour are not gaps; overlapping windows are one stretch.
        Assert.Null(NetworkPushController.FirstGap([W(0, 5), W(5.5, 10), W(14, 10.2)], from, to));
        // A window that starts before the range still covers it.
        Assert.Equal((from.AddHours(23), to), NetworkPushController.FirstGap([W(-3, 26)], from, to));
    }

    [Fact]
    public async Task Link_readings_are_stored_once_and_the_link_tab_reads_them_with_no_address()
    {
        var (app, address) = await StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60;
            var link = new LinkPush
            {
                Ends =
                [
                    new LinkEnd { Radio = "a", End = "local", T = t, Source = "snmp", SignalDbm = -55, NoiseDbm = -95, CapacityKbps = 400000, RxKbps = 100000, EthMbps = 100 },
                    new LinkEnd { Radio = "a", End = "remote", T = t, Source = "snmp", SignalDbm = -57, NoiseDbm = -94, EthMbps = 1000 },
                    // Not a radio the payload can name: dropped, not stored.
                    new LinkEnd { Radio = "192.0.2.5", End = "local", T = t, SignalDbm = -60 },
                ],
            };
            await AnswerOf(await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Link, PushPayloadJson.Write(link), PrivateKeyPem)));
            await AnswerOf(await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Link, PushPayloadJson.Write(link), PrivateKeyPem)));
            Assert.Equal(2, await db.NetworkLinkSamples.CountAsync());

            var controller = new NetworkLiveController(db, new HomeNetworkMonitor.Web.Services.SiteSettings(db, TimeProvider.System))
            {
                ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() },
            };
            var result = Assert.IsType<Microsoft.AspNetCore.Mvc.JsonResult>(await controller.Link("24h", CancellationToken.None));
            var json = JsonSerializer.Serialize(result.Value);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.True(root.GetProperty("configured").GetBoolean());
            var radio = root.GetProperty("radios").EnumerateArray().Single();
            Assert.Equal("Radio A", radio.GetProperty("label").GetString());
            Assert.True(radio.GetProperty("ok").GetBoolean());
            var local = radio.GetProperty("latest")[0];
            Assert.Equal("local", local.GetProperty("end").GetString());
            Assert.Equal(40, local.GetProperty("margin_db").GetDouble());
            Assert.Equal(25, local.GetProperty("use_percent").GetDouble());
            Assert.True(local.GetProperty("eth_slow").GetBoolean());
            Assert.False(radio.GetProperty("latest")[1].GetProperty("eth_slow").GetBoolean());
            Assert.Single(radio.GetProperty("series").GetProperty("local").EnumerateArray());
            Assert.DoesNotMatch(@"\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}", json);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task A_link_viewer_is_announced_and_near_live_readings_stay_out_of_the_database()
    {
        HomeNetworkMonitor.Web.Services.NetworkLinkLive.Reset();
        var (app, address) = await StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var controller = new NetworkLiveController(db, new HomeNetworkMonitor.Web.Services.SiteSettings(db, TimeProvider.System))
            {
                ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() },
            };
            var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            LinkPush Live(long at) => new()
            {
                Live = true,
                Ends = [new LinkEnd { Radio = "a", End = "local", T = at, Source = "snmp", SignalDbm = -55, NoiseDbm = -95, RxKbps = 1200 }],
            };

            // Nobody watching: the answer says so.
            var quiet = await AnswerOf(await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Link, PushPayloadJson.Write(Live(t - 2)), PrivateKeyPem)));
            Assert.False(quiet.LinkViewerActive);

            // The tab opens (viewing=1): the next answer carries the flag.
            await controller.Link("live", CancellationToken.None, viewing: "1");
            var watched = await AnswerOf(await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Link, PushPayloadJson.Write(Live(t)), PrivateKeyPem)));
            Assert.True(watched.LinkViewerActive);

            // Near-live readings are a view: none in the table, both on the Live chart.
            Assert.Equal(0, await db.NetworkLinkSamples.CountAsync());
            var result = Assert.IsType<Microsoft.AspNetCore.Mvc.JsonResult>(await controller.Link("live", CancellationToken.None));
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
            var radio = doc.RootElement.GetProperty("radios").EnumerateArray().Single();
            Assert.Equal(2, radio.GetProperty("series").GetProperty("local").GetArrayLength());
            Assert.Equal(t, radio.GetProperty("latest")[0].GetProperty("t").GetInt64());
            Assert.Equal("live", doc.RootElement.GetProperty("window").GetString());
        }
        finally
        {
            await app.StopAsync();
            HomeNetworkMonitor.Web.Services.NetworkLinkLive.Reset();
        }
    }

    [Fact]
    public async Task The_radios_details_ride_with_the_link_push_and_reach_the_PTP_Link_tab_without_a_MAC()
    {
        HomeNetworkMonitor.Web.Services.NetworkLinkLive.Reset();
        var (app, address) = await StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            // Home strips MACs before pushing; a MAC sent anyway must still never reach the page.
            var push = new LinkPush
            {
                Ends = [new LinkEnd { Radio = "a", End = "local", T = t, Source = "airos", SignalDbm = -59, NoiseDbm = -89 }],
                Info = [new RadioInfo
                {
                    Radio = "a", T = t, Ssid = "TestLink", AirtimePercent = 12.5,
                    Local = new RadioEndInfo { Model = "Test PTP", Firmware = "v8.7.18", CpuPercent = 10.1, Mac = "02:00:5E:10:00:A2" },
                    Remote = new RadioEndInfo { Model = "Test PTP", WirelessMode = "sta-ptp", Mac = "02:00:5E:10:00:B2" },
                }],
            };
            var response = await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Link, PushPayloadJson.Write(push), PrivateKeyPem));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var controller = new NetworkLiveController(db, new HomeNetworkMonitor.Web.Services.SiteSettings(db, TimeProvider.System))
            {
                ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() },
            };
            var result = Assert.IsType<Microsoft.AspNetCore.Mvc.JsonResult>(await controller.Link("24h", CancellationToken.None));
            var json = JsonSerializer.Serialize(result.Value);
            using var doc = JsonDocument.Parse(json);
            var radio = doc.RootElement.GetProperty("radios").EnumerateArray().Single();
            var info = radio.GetProperty("info");
            Assert.Equal("TestLink", info.GetProperty("ssid").GetString());
            Assert.Equal("Test PTP", info.GetProperty("local").GetProperty("model").GetString());
            Assert.Equal("sta-ptp", info.GetProperty("remote").GetProperty("wireless_mode").GetString());
            Assert.False(radio.GetProperty("mac_reveal").GetBoolean());
            Assert.DoesNotContain("02:00:5E", json, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await app.StopAsync();
            HomeNetworkMonitor.Web.Services.NetworkLinkLive.Reset();
        }
    }

    [Fact]
    public async Task A_push_over_the_size_limit_is_a_413_and_one_home_splits_to_fit_is_taken()
    {
        // What the live site answered home's 48-hour backfill: 2.5 MB on the wire, over the
        // 2,000,000-byte limit, refused as a bare 400. Now a 413; and a backfill split the way
        // home now splits it is taken.
        var (app, address) = await StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var t = DateTimeOffset.UtcNow;
            var payload = PushPayloadJson.Write(new BackfillPush
            {
                RequestId = "big", Final = false,
                Rollups = [.. Enumerable.Range(0, 48).Select(i => new RollupPush
                {
                    WindowStart = t.AddHours(-48 + i), WindowSeconds = PushKinds.BackfillWindowSeconds, Source = PushKinds.History,
                    Totals = new SnapshotTotals { UpBytes = 1, DownBytes = 1, Flows = 1, Devices = 1, Remotes = 400, Blocked = 0 },
                    Remotes = [.. Enumerable.Range(0, 400).Select(r => new PushRemote { RemoteKey = $"{i:x4}{r:x12}", Org = "Example Content Delivery Network, Inc.", Cc = "US", City = "Ashburn", DownBytes = r, UpBytes = r })],
                })],
            });
            var envelope = Envelope(PushKinds.Backfill, payload, PrivateKeyPem);
            var bytes = await envelope.ReadAsByteArrayAsync();
            Assert.True(bytes.Length > PushKinds.MaxPushBytes, $"the test envelope is only {bytes.Length} bytes");
            var refused = await client.PostAsync(NetworkPushController.PushPath, envelope);
            Assert.Equal(System.Net.HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);

            var half = PushPayloadJson.Write(PushPayloadJson.Read<BackfillPush>(payload)! is var all
                ? all with { Rollups = [.. all.Rollups.Take(12)] } : null);
            var taken = await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Backfill, half, PrivateKeyPem));
            Assert.Equal(System.Net.HttpStatusCode.OK, taken.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task An_alerts_push_is_taken_and_its_answer_carries_rule_changes_home_once()
    {
        HomeNetworkMonitor.Web.Services.NetworkAlertRules.Reset();
        var (app, address) = await StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            HomeNetworkMonitor.Web.Services.NetworkAlertRules.Enqueue(new AlertRuleChange { Rule = AlertRules.Upload, SnoozeMinutes = 60 });
            var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var push = new AlertsPush
            {
                Complete = true,
                Alerts = [new AlertItem { Id = "x1", Key = "machine-down:NAS", Rule = AlertRules.Machine, Severity = "critical", Title = "NAS is down", Raised = t }],
                Rules = [new AlertRuleState { Rule = AlertRules.Machine, Label = "Key machine down" }],
            };
            var answer = await AnswerOf(await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Alerts, PushPayloadJson.Write(push), PrivateKeyPem)));
            Assert.True(answer.AcceptsAlerts);
            var change = Assert.Single(answer.AlertRuleChanges);
            Assert.Equal((AlertRules.Upload, (int?)60), (change.Rule, change.SnoozeMinutes));
            Assert.Equal("NAS is down", (await db.NetworkAlerts.SingleAsync()).Title);

            // Delivered once: the next answer carries nothing.
            var again = await AnswerOf(await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Alerts, PushPayloadJson.Write(push), PrivateKeyPem)));
            Assert.Empty(again.AlertRuleChanges);
            Assert.Equal(1, await db.NetworkAlerts.CountAsync());
        }
        finally
        {
            await app.StopAsync();
            HomeNetworkMonitor.Web.Services.NetworkAlertRules.Reset();
        }
    }

    [Fact]
    public async Task The_health_tab_shows_what_home_pushed_capped_and_without_storing_it()
    {
        HomeNetworkMonitor.Web.Services.NetworkHealthLive.Reset();
        var (app, address) = await StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var controller = new NetworkLiveController(db, new HomeNetworkMonitor.Web.Services.SiteSettings(db, TimeProvider.System))
            {
                ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() },
            };
            // Before home has pushed one: pending.
            Assert.Contains("pending", JsonSerializer.Serialize(Assert.IsType<Microsoft.AspNetCore.Mvc.JsonResult>(controller.Checks()).Value));

            var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var view = new HealthView
            {
                T = t, CapWarnPercent = 80, CapResetDay = 1, UsageSource = "snmp",
                Machines = [new MachineHealth { Name = "NAS", Method = "ping", Up = true, RttMs = 1.2, Uptime24h = 99.5, Strip = [.. Enumerable.Repeat((double?)1, 60)] }],
                Tailscale = new TailscaleHealth { Ok = true, Online = 1, Total = 1, Peers = [new TailscalePeerView { Name = new string('x', 300), Online = true }] },
                Wans = [new WanHealthView { Id = 1, Name = "Starlink", State = "up", TodayDownBytes = 5_000_000_000, CapGb = 1000, CapUsedPercent = 12.5 }],
                WanEvents = [.. Enumerable.Range(0, 150).Select(i => new WanEventView { T = t - i, Wan = 1, Name = "Starlink", To = "up" })],
            };
            var answer = await AnswerOf(await client.PostAsync(NetworkPushController.PushPath,
                Envelope(PushKinds.Health, PushPayloadJson.Write(view), PrivateKeyPem)));
            Assert.True(answer.AcceptsHealth);

            var shown = Assert.IsType<Microsoft.AspNetCore.Mvc.ContentResult>(controller.Checks());
            using var doc = JsonDocument.Parse(shown.Content!);
            var root = doc.RootElement;
            Assert.Equal("NAS", root.GetProperty("machines")[0].GetProperty("name").GetString());
            Assert.Equal(48, root.GetProperty("machines")[0].GetProperty("strip").GetArrayLength()); // capped
            Assert.Equal(60, root.GetProperty("tailscale").GetProperty("peers")[0].GetProperty("name").GetString()!.Length);
            Assert.Equal(100, root.GetProperty("wan_events").GetArrayLength());
            Assert.Equal(12.5, root.GetProperty("wans")[0].GetProperty("cap_used_percent").GetDouble());
            Assert.True(root.TryGetProperty("received_at", out _));

            // A view, not history: nothing but the nonce went to the database.
            Assert.Equal(0, await db.NetworkSnapshots.CountAsync());

            // A health payload that does not parse is refused.
            var junk = await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Health, "[1,2", PrivateKeyPem));
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, junk.StatusCode);
        }
        finally
        {
            await app.StopAsync();
            HomeNetworkMonitor.Web.Services.NetworkHealthLive.Reset();
        }
    }

    [Fact]
    public async Task A_device_panel_names_its_key_to_home_and_shows_what_home_sends_without_storing_it()
    {
        HomeNetworkMonitor.Web.Services.NetworkDeviceLive.Reset();
        var (app, address) = await StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var controller = new NetworkLiveController(db, new HomeNetworkMonitor.Web.Services.SiteSettings(db, TimeProvider.System))
            {
                ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext() },
            };
            const string watched = "0123456789abcdef", other = "fedcba9876543210";
            var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            DeviceDetail Detail(string key) => new()
            {
                DeviceKey = key, Name = "Workstation", Online = true, T = t, SpeedT = t, DownKbps = 4400, UpKbps = 1300,
                Live = [new DeviceRatePoint(t - 5, 4000, 1200), new DeviceRatePoint(t, 4400, 1300)],
                Hour = [new DeviceRatePoint(t - 60, 3000, 900), new DeviceRatePoint(t, null, null)],
                Connections = [new DeviceConnection { RemoteKey = "a1b2c3d4e5f60718", Org = "Demo CDN", Cc = "US", Proto = 6, Rport = 443, Service = "HTTPS", UpBytes = 10, DownBytes = 900 }],
            };
            string Push(params string[] keys) => PushPayloadJson.Write(new DevicePush { Devices = [.. keys.Select(Detail)] });

            // Nobody has a panel open: the answer names no device, and a detail is not kept.
            var quiet = await AnswerOf(await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Device, Push(watched), PrivateKeyPem)));
            Assert.True(quiet.AcceptsDevice);
            Assert.Empty(quiet.DeviceViewers);

            // The panel opens: it waits, and the next answer names the device.
            var first = Assert.IsType<Microsoft.AspNetCore.Mvc.JsonResult>(controller.Device(watched));
            Assert.Contains("pending", JsonSerializer.Serialize(first.Value));
            var named = await AnswerOf(await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Device, Push(watched, other), PrivateKeyPem)));
            Assert.Equal([watched], named.DeviceViewers);

            // Home's detail is what the panel shows now; the device nobody asked about is not kept.
            var shown = Assert.IsType<Microsoft.AspNetCore.Mvc.ContentResult>(controller.Device(watched));
            using var doc = JsonDocument.Parse(shown.Content!);
            Assert.Equal(watched, doc.RootElement.GetProperty("device_key").GetString());
            Assert.Equal(4400, doc.RootElement.GetProperty("down_kbps").GetDouble());
            Assert.Equal(2, doc.RootElement.GetProperty("live").GetArrayLength());
            Assert.Equal("Demo CDN", doc.RootElement.GetProperty("connections")[0].GetProperty("org").GetString());
            Assert.True(doc.RootElement.TryGetProperty("received_at", out _));
            Assert.Null(HomeNetworkMonitor.Web.Services.NetworkDeviceLive.Get(other));
            Assert.DoesNotMatch(@"\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}", shown.Content!);

            // A view, not history: nothing but the nonces went to the database.
            Assert.Equal(0, await db.NetworkSnapshots.CountAsync());
            Assert.Equal(0, await db.NetworkDeviceAddresses.CountAsync());

            // A malformed key is refused before it reaches the watch list.
            Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestResult>(controller.Device("../../etc"));
            Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestResult>(controller.Device("0123456789ABCDEF"));
        }
        finally
        {
            await app.StopAsync();
            HomeNetworkMonitor.Web.Services.NetworkDeviceLive.Reset();
        }
    }

    /// <summary>The addresses push upserts NetworkDeviceAddresses: one row per device_key
    /// (the opaque per-install key home derives from the MAC), a second push updates the
    /// same row instead of adding one, and the address table is the one thing the reveal
    /// endpoint reads. The MAC rides along for the reveal to hand out; the key is what
    /// ties the row to the device rows the snapshot and rollup carry.</summary>
    [Fact]
    public async Task An_addresses_push_with_a_repeated_device_key_stores_one_row_and_is_accepted()
    {
        // An older home build sent one row per IP, so a device with two IPs came twice. That
        // must not refuse the push: the last row for the key wins, a malformed row is dropped,
        // and the rest land.
        var (app, address) = await StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var devices = JsonSerializer.Serialize(new AddressesPush
            {
                Devices =
                [
                    new PushAddress { DeviceKey = "0123456789abcdef", Ip = "192.0.2.20", Mac = "02005E005301" },
                    new PushAddress { DeviceKey = "0123456789abcdef", Ip = "192.0.2.21", Mac = "02005E005301" },
                    new PushAddress { DeviceKey = "fedcba9876543210", Ip = "192.0.2.30", Mac = "02005E005302" },
                    new PushAddress { DeviceKey = "short", Ip = "192.0.2.40", Mac = "02005E005303" },
                ],
            });

            var reply = await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Addresses, devices, PrivateKeyPem));

            Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
            var rows = await db.NetworkDeviceAddresses.AsNoTracking().OrderBy(a => a.DeviceKey).ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.Equal("192.0.2.21", rows[0].Ip);
            Assert.Equal("192.0.2.30", rows[1].Ip);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task Push_addresses_upserts_one_row_per_device()
    {
        var (app, address) = await StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var devices = JsonSerializer.Serialize(new AddressesPush
            {
                Devices =
                [
                    new PushAddress { DeviceKey = "0123456789abcdef", Ip = "192.168.50.21", Mac = "AA:BB:CC:00:00:11" },
                    new PushAddress { DeviceKey = "fedcba9876543210", Ip = "192.168.50.22", Mac = "AA:BB:CC:00:00:22" },
                ],
            });

            var first = await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Addresses, devices, PrivateKeyPem));
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);

            var rows = await db.NetworkDeviceAddresses.AsNoTracking().OrderBy(a => a.DeviceKey).ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.Equal("192.168.50.21", rows.Single(r => r.DeviceKey == "0123456789abcdef").Ip);
            Assert.Equal("AA:BB:CC:00:00:11", rows.Single(r => r.DeviceKey == "0123456789abcdef").Mac);

            // The same device again with a new address: the row is updated, not duplicated.
            var moved = JsonSerializer.Serialize(new AddressesPush
            {
                Devices = [new PushAddress { DeviceKey = "0123456789abcdef", Ip = "192.168.50.99", Mac = "AA:BB:CC:00:00:11" }],
            });
            var second = await client.PostAsync(NetworkPushController.PushPath, Envelope(PushKinds.Addresses, moved, PrivateKeyPem));
            Assert.Equal(HttpStatusCode.OK, second.StatusCode);

            Assert.Equal(2, await db.NetworkDeviceAddresses.CountAsync());
            Assert.Equal("192.168.50.99", (await db.NetworkDeviceAddresses.AsNoTracking()
                .SingleAsync(a => a.DeviceKey == "0123456789abcdef")).Ip);
        }
        finally
        {
            await app.StopAsync();
        }
    }
}