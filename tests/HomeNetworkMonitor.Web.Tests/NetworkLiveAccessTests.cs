using System.Net;
using System.Security.Claims;
using HomeNetworkMonitor.Web.Services;
using HomeNetworkMonitor.Web.Controllers;
using HomeNetworkMonitor.Web.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomeNetworkMonitor.Web.Tests;

/// <summary>
/// Who may see the live page's data. The page itself is a top-level navigation: an anonymous
/// visitor gets the normal redirect to the sign-in page. The page's endpoints are called from
/// its inline script: an anonymous visitor gets a 401, never HTML, and the reveal endpoint -
/// the only way an IP or MAC leaves the site - is 401 for anonymous and non-admin alike.
/// The site's own cookie wiring decides this (Program.cs: any /network/ or /network/live/ path
/// except the page itself answers 401 instead of redirecting); the harness below mirrors it.
/// </summary>
public class NetworkLiveAccessTests : IDisposable
{
    private readonly HnmDbContext db;

    public NetworkLiveAccessTests()
    {
        db = TestDb.Create(nameof(NetworkLiveAccessTests));
        db.NetworkSnapshots.Add(new NetworkSnapshot
        {
            Taken_Date = DateTime.UtcNow,
            WindowSeconds = 30,
            Router = "peplink",
            RouterOk = true,
            UpBytes = 100,
            DownBytes = 200,
            DeviceRows =
            [
                new NetworkSnapshotDevice { DeviceKey = "0123456789abcdef", Name = "laptop", UpBytes = 60, DownBytes = 120, Flows = 3, Remotes = 2, Online = true },
            ],
        });
        db.NetworkDeviceAddresses.Add(new NetworkDeviceAddresses
        {
            DeviceKey = "0123456789abcdef",
            Ip = "192.168.50.21",
            Mac = "AA:BB:CC:00:00:11",
            Updated_Date = DateTime.UtcNow,
        });
        db.SaveChanges();
    }

    public void Dispose() => db.Dispose();

    /// <summary>A minimal host for the data endpoints: cookie authentication whose
    /// OnRedirectToLogin answers 401 for the dashboard's endpoints (the site's rule) and
    /// redirects everywhere else. The real Program's wiring - sign-in, setup, the stamp check -
    /// is tested end to end in SiteTests.</summary>
    private static async Task<(WebApplication App, string Address)> StartAsync(HnmDbContext db)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddControllersWithViews()
            .AddApplicationPart(typeof(NetworkLiveController).Assembly);
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
        {
            o.LoginPath = "/Account/Login";
            o.Events.OnRedirectToLogin = context =>
            {
                // The site's rule (Program.cs): the live page's endpoints answer 401, the page
                // itself keeps the redirect - it is a top-level navigation.
                if (NetworkLiveController.IsLiveApiPath(context.Request.Path)
                    || NetworkPushController.IsPushPath(context.Request.Path))
                { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; }
                context.Response.Redirect(context.RedirectUri);
                return Task.CompletedTask;
            };
        });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(db);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped<HomeNetworkMonitor.Web.Services.SiteSettings>();
        var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        // Attribute routing only: the Network controllers carry [Route] attributes, and a
        // conventional area route would shadow them with 404s.
        app.MapControllers();
        // A sign-in hook for the positive path: /signin/admin sets a cookie for the site's one
        // account, the way the login does.
        app.MapGet("/signin/{role}", async (string role, HttpContext c) =>
        {
            var claims = new List<Claim> { new(ClaimTypes.Name, "tester") };
            await c.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
                new ClaimsPrincipal(new ClaimsIdentity(claims, "test")));
            return "ok";
        });
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return (app, address);
    }

    [Theory]
    [InlineData("/network/live/state", true)]
    [InlineData("/network/live/stats", true)]
    [InlineData("/network/live/reveal", true)]
    [InlineData("/network/live/history", true)]
    [InlineData("/Network/Live/State", true)]
    [InlineData("/network/state", true)]
    [InlineData("/network/api/stats", true)]
    [InlineData("/network/api/device", true)]
    [InlineData("/network/api/status", true)]
    [InlineData("/network/reveal", true)]
    [InlineData("/Network/History", true)]
    [InlineData("/network/livex", true)] // not the page: an endpoint path (404 once signed in)
    [InlineData("/network/live", false)]
    [InlineData("/network/live/", false)]
    [InlineData("/Network/Live", false)]
    [InlineData("/network", false)]
    [InlineData("/network/", false)]
    [InlineData("/networks", false)]
    [InlineData("/", false)]
    public void TheLiveApiPathRuleMatchesTheEndpointsNotThePage(string path, bool expected) =>
        Assert.Equal(expected, NetworkLiveController.IsLiveApiPath(new PathString(path)));

    [Theory]
    [InlineData("/network/live/state")]
    [InlineData("/network/live/stats")]
    [InlineData("/network/live/api/stats?window=24h")]
    [InlineData("/network/live/reveal?kind=ip&device=0123456789abcdef")]
    [InlineData("/network/state")]
    [InlineData("/network/api/stats?window=24h")]
    [InlineData("/network/api/device?key=0123456789abcdef")]
    [InlineData("/network/api/status")]
    [InlineData("/network/api/checks")]
    [InlineData("/network/live/api/status")]
    [InlineData("/network/reveal?kind=ip&device=0123456789abcdef")]
    public async Task AnonymousGetsA401FromTheLiveEndpoints(string url)
    {
        var (app, address) = await StartAsync(db);
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(address) };
            var response = await client.GetAsync(url);
            // 401 is the answer; a 404 or 302 means the harness lost the route or the
            // 401 rule, which is what this test exists to catch.
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized,
                $"{url} returned {response.StatusCode}, expected 401");
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Theory]
    [InlineData("/network/push")]
    [InlineData("/api/network/push")]
    [InlineData("/Network/Push")]
    public async Task AnAnonymousJunkPushGetsA401NeverARedirectOrA500(string url)
    {
        // The push endpoint, under the same cookie auth and 401 rule the site runs: an unsigned
        // or junk POST is a 401 - not the sign-in page, and not an error.
        var (app, address) = await StartAsync(db);
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { BaseAddress = new Uri(address) };
            foreach (var body in new[] { "", "not json", "{\"x\":1}" })
            {
                using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
                var response = await client.PostAsync(url, content);
                Assert.True(response.StatusCode == HttpStatusCode.Unauthorized,
                    $"POST {url} with '{body}' returned {(int)response.StatusCode}, expected 401");
            }
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Theory]
    [InlineData("/network/push", true)]
    [InlineData("/api/network/push", true)]
    [InlineData("/NETWORK/PUSH", true)]
    [InlineData("/network/push/x", false)]
    [InlineData("/network/pushes", false)]
    [InlineData("/network", false)]
    public void ThePushPathRuleMatchesOnlyThePushPaths(string path, bool expected) =>
        Assert.Equal(expected, NetworkPushController.IsPushPath(new PathString(path)));

    [Theory]
    [InlineData("/network")]
    [InlineData("/network/")]
    [InlineData("/network/live")]
    public async Task AnonymousGetsTheRedirectOnThePageItself(string url)
    {
        var (app, address) = await StartAsync(db);
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { BaseAddress = new Uri(address) };
            var response = await client.GetAsync(url);
            // The page is a navigation, so it keeps the normal redirect to the sign-in page -
            // and the sign-in page is told to come back to it.
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            var location = response.Headers.Location!.ToString();
            Assert.Contains("/Account/Login", location);
            Assert.Contains("ReturnUrl=" + Uri.EscapeDataString(url), location, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task TimesReadBackFromSqlAreTreatedAsUtc()
    {
        // SQL Server hands datetimes back with Kind Unspecified. They are stored UTC, so the
        // state's as_of must go out with a Z and read as fresh, and a rollup's t must be its
        // UTC start - not shifted by the server's local offset.
        var taken = DateTime.SpecifyKind(DateTime.UtcNow.AddSeconds(-5), DateTimeKind.Unspecified);
        db.NetworkSnapshots.Add(new NetworkSnapshot { Taken_Date = taken, WindowSeconds = 30, Router = "peplink", RouterOk = true });
        var start = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, DateTime.UtcNow.Day, DateTime.UtcNow.Hour, 0, 0, DateTimeKind.Unspecified).AddHours(-2);
        db.NetworkRollups.Add(new NetworkRollup { WindowStart_Date = start, WindowSeconds = 3600, Source = "live", UpBytes = 1, DownBytes = 2, Cre_Date = DateTime.UtcNow });
        db.SaveChanges();

        var (app, address) = await StartAsync(db);
        try
        {
            using var handler = new HttpClientHandler { UseCookies = true };
            using var client = new HttpClient(handler) { BaseAddress = new Uri(address) };
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/signin/admin")).StatusCode);

            using var state = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/network/live/state"));
            Assert.EndsWith("Z", state.RootElement.GetProperty("as_of").GetString());
            Assert.False(state.RootElement.GetProperty("offline").GetBoolean());

            var expectedT = new DateTimeOffset(DateTime.SpecifyKind(start, DateTimeKind.Utc)).ToUnixTimeSeconds();
            // "3600" is not a window key: it gets the default day, which holds the rollup.
            using var stats = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/network/live/stats?window=3600"));
            Assert.Equal("24h", stats.RootElement.GetProperty("window").GetString());
            var ts = stats.RootElement.GetProperty("timeline").EnumerateArray().Select(b => b.GetProperty("t").GetInt64()).ToList();
            Assert.Contains(expectedT, ts);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task TheDashboardPayloadHasTheFrontEndsShapeAndNoAddresses()
    {
        db.NetworkRollups.Add(new NetworkRollup
        {
            WindowStart_Date = DateTime.UtcNow.AddHours(-2), WindowSeconds = 3600, Source = "live",
            UpBytes = 10, DownBytes = 20, Flows = 3, Cre_Date = DateTime.UtcNow,
            DeviceRows = [new NetworkRollupDevice { DeviceKey = "0123456789abcdef", Name = "laptop", UpBytes = 10, DownBytes = 20, Flows = 3, Remotes = 1 }],
            Orgs = [new NetworkRollupOrg { Org = "Example Inc", Country = "US", UpBytes = 10, DownBytes = 20, Flows = 3, Remotes = 1 }],
        });
        db.SaveChanges();

        var (app, address) = await StartAsync(db);
        try
        {
            using var handler = new HttpClientHandler { UseCookies = true };
            using var client = new HttpClient(handler) { BaseAddress = new Uri(address) };
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/signin/admin")).StatusCode);

            var json = await client.GetStringAsync("/network/live/api/stats?window=24h");
            // No LAN address and no MAC, in any form, anywhere in the payload.
            Assert.DoesNotMatch(@"(?:\d{1,3}\.){3}\d{1,3}", json);
            Assert.DoesNotMatch(@"(?i)(?:[0-9a-f]{2}[:-]){5}[0-9a-f]{2}", json);

            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var root = doc.RootElement;
            Assert.Equal("24h", root.GetProperty("window").GetString());
            Assert.Equal(86400, root.GetProperty("window_s").GetInt32());
            Assert.True(root.GetProperty("timeline").GetArrayLength() >= 1);
            var dev = root.GetProperty("devices")[0];
            Assert.Equal("laptop", dev.GetProperty("name").GetString());
            Assert.Equal("0123456789abcdef", dev.GetProperty("device_key").GetString());
            Assert.Equal("US", root.GetProperty("countries")[0].GetProperty("cc").GetString());
            var inv = root.GetProperty("inventory")[0];
            Assert.True(inv.GetProperty("online").GetBoolean());
            Assert.True(inv.GetProperty("first_seen").GetInt64() > 0);
            // The fresh snapshot's online device is the "Devices online" count.
            Assert.Equal(1, root.GetProperty("router").GetProperty("clients").GetArrayLength());
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task AStaleSnapshotShowsNoLiveRatesAndNoOnlineDevices()
    {
        // Home went quiet ten minutes ago: the dashboard must not present that picture as now.
        db.NetworkSnapshots.RemoveRange(db.NetworkSnapshots);
        db.NetworkSnapshots.Add(new NetworkSnapshot
        {
            Taken_Date = DateTime.UtcNow.AddMinutes(-10), WindowSeconds = 30, Router = "peplink", RouterOk = true,
            LiveDownBps = 5000, LiveUpBps = 1000, WanDownKbps = 40,
            Wan = [new NetworkSnapshotWan { WanId = 1, Name = "WAN 1", Status = "Connected", Led = "green", DownKbps = 40 }],
            DeviceRows = [new NetworkSnapshotDevice { DeviceKey = "0123456789abcdef", Name = "laptop", Online = true }],
        });
        db.SaveChanges();

        var (app, address) = await StartAsync(db);
        try
        {
            using var handler = new HttpClientHandler { UseCookies = true };
            using var client = new HttpClient(handler) { BaseAddress = new Uri(address) };
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/signin/admin")).StatusCode);

            using var doc = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/network/live/api/stats"));
            var root = doc.RootElement;
            Assert.Equal(0, root.GetProperty("live_down_bps").GetDouble());
            var router = root.GetProperty("router");
            Assert.Equal(0, router.GetProperty("clients").GetArrayLength());
            Assert.Equal(0, router.GetProperty("wan_down_kbps").GetDouble());
            var wan = router.GetProperty("wan")[0];
            Assert.Equal("gray", wan.GetProperty("led").GetString());
            Assert.StartsWith("last known", wan.GetProperty("status").GetString());
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task TheStatusLineListsOpenAlertsWorstFirstAndTheLastPush()
    {
        var t = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
        db.NetworkAlerts.AddRange(
            new NetworkAlert { AlertKey = "radio-weak", Source = "home", RuleName = "radio", Severity = "warning", Title = "Radio link weak", Raised_Date = t.AddMinutes(-1) },
            new NetworkAlert { AlertKey = "wan-1-down", Source = "home", RuleName = "wan", Severity = "critical", Title = "Starlink is down", Raised_Date = t.AddMinutes(-10) },
            new NetworkAlert { AlertKey = "old", Source = "home", RuleName = "wan", Severity = "critical", Title = "Cleared one", Raised_Date = t.AddHours(-2), Cleared_Date = t.AddHours(-1) });
        db.NetworkPushNonces.Add(new NetworkPushNonce { Nonce = Guid.NewGuid().ToString("N"), Seen_Date = t });
        await db.SaveChangesAsync();

        var (app, address) = await StartAsync(db);
        try
        {
            using var handler = new HttpClientHandler { UseCookies = true, AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { BaseAddress = new Uri(address) };
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/signin/admin")).StatusCode);

            using var doc = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/network/api/status"));
            var issues = doc.RootElement.GetProperty("issues").EnumerateArray().ToList();
            Assert.Equal(["Starlink is down", "Radio link weak"], issues.Select(i => i.GetProperty("title").GetString()));
            Assert.Equal(new DateTimeOffset(t.AddMinutes(-10)).ToUnixTimeSeconds(), issues[0].GetProperty("since").GetInt64());
            Assert.Equal(new DateTimeOffset(t).ToUnixTimeSeconds(), doc.RootElement.GetProperty("last_report").GetInt64());
            Assert.Equal("last push", doc.RootElement.GetProperty("last_report_label").GetString());
            // The alias answers too.
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/network/live/api/status")).StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task NetworkAndItsLiveAliasServeTheSameDataAndTheRelayIsGone()
    {
        var (app, address) = await StartAsync(db);
        try
        {
            using var handler = new HttpClientHandler { UseCookies = true, AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { BaseAddress = new Uri(address) };
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/signin/admin")).StatusCode);

            // /network is the page's home now; /network/live answers the same endpoints.
            var state = await client.GetStringAsync("/network/state");
            Assert.Contains("laptop", state);
            Assert.Contains("laptop", await client.GetStringAsync("/network/live/state"));
            var reveal = await client.GetStringAsync("/network/reveal?kind=ip&device=0123456789abcdef");
            Assert.Contains("192.168.50.21", reveal);

            // The old relay's paths are gone: its agent long-poll and its API proxy.
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/network/agent/next")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/network/api/traffic?window=1h")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/network/events")).StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task AnAdminGetsTheStateAndOneAddressPerReveal()
    {
        var (app, address) = await StartAsync(db);
        try
        {
            using var handler = new HttpClientHandler { UseCookies = true };
            using var client = new HttpClient(handler) { BaseAddress = new Uri(address) };
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/signin/admin")).StatusCode);

            var state = await client.GetStringAsync("/network/live/state");
            Assert.Contains("laptop", state);
            // The state never carries an address, admin or not: only the reveal does.
            Assert.DoesNotContain("192.168.50.21", state);
            Assert.DoesNotContain("AA:BB:CC:00:00:11", state);

            var reveal = await client.GetStringAsync("/network/live/reveal?kind=ip&device=0123456789abcdef");
            Assert.Contains("192.168.50.21", reveal);
            Assert.DoesNotContain("AA:BB:CC:00:00:11", reveal);

            var mac = await client.GetStringAsync("/network/live/reveal?kind=mac&device=0123456789abcdef");
            Assert.Contains("AA:BB:CC:00:00:11", mac);
            Assert.DoesNotContain("192.168.50.21", mac);

            // An unknown key is a 404, not an error page or an empty value.
            var unknown = await client.GetAsync("/network/live/reveal?kind=ip&device=ffffffffffffffff");
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }
}