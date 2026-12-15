using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomeNetworkMonitor.Web.Data;
using HomeNetworkMonitor.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace HomeNetworkMonitor.Web.Tests;

/// <summary>
/// The public demo at /demo: no sign-in, every tab's data from the invented network, and never the
/// database. A counting interceptor on the site's DbContext proves the last part: demo requests open
/// no connection and run no command, while the health probe - which does use the database - does.
/// </summary>
public sealed partial class DemoTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "hnm-demo-test-" + Guid.NewGuid().ToString("N"));
    private readonly DbUse _db = new();
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (var o in _owned) o.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    /// <summary>Counts every connection opened and command run through the site's DbContext.</summary>
    private sealed class DbUse : DbConnectionInterceptor
    {
        public int Opened;
        public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
        { Interlocked.Increment(ref Opened); return result; }
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Opened); return ValueTask.FromResult(result); }
    }

    private sealed class Commands : DbCommandInterceptor
    {
        public int Run;
        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        { Interlocked.Increment(ref Run); return result; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Run); return ValueTask.FromResult(result); }
        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        { Interlocked.Increment(ref Run); return result; }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Run); return ValueTask.FromResult(result); }
        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        { Interlocked.Increment(ref Run); return result; }
        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        { Interlocked.Increment(ref Run); return ValueTask.FromResult(result); }
    }

    private readonly Commands _commands = new();

    private HttpClient Client()
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("Site:DataDirectory", _dataDir);
            b.UseSetting("Site:RequireHttps", "false");
            b.ConfigureServices(s => s.ConfigureDbContext<HnmDbContext>(o => o.AddInterceptors(_db, _commands)));
        });
        _owned.Add(factory);
        return factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    private static readonly string[] Endpoints =
    [
        "/demo", "/demo/api/stats?window=1h", "/demo/api/stats?window=24h", "/demo/api/stats?window=30d",
        "/demo/api/link?window=live", "/demo/api/link?window=24h", "/demo/api/checks", "/demo/api/alerts", "/demo/api/status",
    ];

    [Fact]
    public async Task The_demo_and_its_data_answer_without_sign_in_and_never_touch_the_database()
    {
        var client = Client();
        // The interceptor works: the health probe reads the database and is counted.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);
        Assert.True(_db.Opened + _commands.Run > 0, "the interceptor did not see the health probe's query");

        var opened = _db.Opened;
        var run = _commands.Run;
        foreach (var path in Endpoints)
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(path)).StatusCode);
        var stats = await client.GetFromJsonAsync<JsonElement>("/demo/api/stats?window=24h");
        foreach (var device in stats.GetProperty("inventory").EnumerateArray())
        {
            var key = device.GetProperty("device_key").GetString();
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/demo/api/device?key={key}")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/demo/reveal?kind=ip&device={key}")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/demo/api/alerts/rules", JsonContent.Create(new { rule = "wan", enabled = false }))).StatusCode);

        Assert.Equal(opened, _db.Opened);
        Assert.Equal(run, _commands.Run);
    }

    [Fact]
    public async Task The_demo_fills_every_tab_and_the_numbers_move()
    {
        var demo = new DemoNetwork();
        var t = new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero);
        static JsonElement J(object o) => JsonSerializer.SerializeToElement(o);

        foreach (var window in new[] { "1h", "6h", "24h", "7d", "30d" })
        {
            var s = J(demo.Stats(window, t));
            Assert.True(s.GetProperty("timeline").GetArrayLength() > 5, window);
            Assert.True(s.GetProperty("totals").GetProperty("down").GetInt64() > 0, window);
            Assert.True(s.GetProperty("points").GetArrayLength() > 5, window);
            Assert.True(s.GetProperty("orgs").GetArrayLength() > 5, window);
            Assert.True(s.GetProperty("services").GetArrayLength() > 3, window);
            Assert.True(s.GetProperty("remotes").GetArrayLength() > 5, window);
        }
        var now = J(demo.Stats("1h", t));
        var later = J(demo.Stats("1h", t.AddMinutes(2)));
        Assert.NotEqual(now.GetProperty("live_bps").GetDouble(), later.GetProperty("live_bps").GetDouble());
        // ...and between two polls of the page, five seconds apart.
        Assert.NotEqual(now.GetProperty("live_bps").GetDouble(), J(demo.Stats("1h", t.AddSeconds(5))).GetProperty("live_bps").GetDouble());
        Assert.Contains(now.GetProperty("inventory").EnumerateArray(), d => !d.GetProperty("online").GetBoolean());

        var link = J(demo.Link("live", t));
        Assert.True(link.GetProperty("configured").GetBoolean());
        Assert.Equal(2, link.GetProperty("radios").GetArrayLength());
        Assert.True(link.GetProperty("radios")[0].GetProperty("series").GetProperty("local").GetArrayLength() > 100);

        var key = now.GetProperty("inventory")[0].GetProperty("device_key").GetString();
        var device = demo.Device(key, t)!;
        Assert.Equal(60, device.Live.Count);
        Assert.Equal(60, device.Hour.Count);
        Assert.Equal(144, device.Day.Count);
        Assert.NotEmpty(device.Connections);
        Assert.Null(demo.Device("0000000000000000", t));

        var health = demo.Checks(t);
        Assert.NotEmpty(health.Machines);
        Assert.NotEmpty(health.Wans);
        Assert.NotEmpty(health.WanEvents);
        Assert.True(health.Tailscale!.Ok);

        Assert.NotEmpty(J(demo.Alerts(t)).GetProperty("alerts").EnumerateArray());
        Assert.False(J(demo.Alerts(t)).GetProperty("rules_editable").GetBoolean());
    }

    [Fact]
    public void The_demo_carries_no_real_address_and_reveals_only_documentation_ones()
    {
        var demo = new DemoNetwork();
        var t = DateTimeOffset.UtcNow;
        var all = JsonSerializer.Serialize(new object[] { demo.Stats("30d", t), demo.Link("24h", t), demo.Checks(t), demo.Alerts(t), demo.Status(t) });
        Assert.DoesNotMatch(Ipv4(), all);
        Assert.DoesNotMatch(Mac(), all);

        var key = JsonSerializer.SerializeToElement(demo.Stats("1h", t)).GetProperty("inventory")[0].GetProperty("device_key").GetString();
        Assert.StartsWith("192.0.2.", demo.Reveal("ip", key));
        Assert.StartsWith("00:00:5E:10:00:", demo.Reveal("mac", key));
        Assert.Null(demo.Reveal("ip", "ffffffffffffffff"));
    }

    [Fact]
    public async Task The_demo_page_says_it_is_demo_data_has_no_settings_tab_and_no_inline_script()
    {
        var response = await Client().GetAsync("/demo");
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Demo data, not a real network", html);
        Assert.DoesNotContain("data-tab=\"settings\"", html);
        Assert.DoesNotContain("/logout", html);
        Assert.Contains("/js/demo-config.js", html);
        Assert.DoesNotContain("/js/site-config.js", html);
        Assert.DoesNotMatch(InlineScript(), html);
        Assert.Contains("script-src 'self'", response.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task The_demo_is_rate_limited_like_the_other_public_endpoints()
    {
        var client = Client();
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 245; i++) codes.Add((await client.GetAsync("/demo/api/status")).StatusCode);
        Assert.Contains(HttpStatusCode.TooManyRequests, codes);
        Assert.Equal(240, codes.Count(c => c == HttpStatusCode.OK));
    }

    [Theory]
    [InlineData("/no-such-page")]
    [InlineData("/apple-touch-icon.png")] // browsers ask for it; the site links its own elsewhere
    [InlineData("/demo/no-such-endpoint")]
    public async Task A_page_that_does_not_exist_is_a_404_not_a_sign_in(string path)
    {
        var response = await Client().GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [GeneratedRegex(@"(?<![\d.])(?:10|127|192\.168|172\.(?:1[6-9]|2\d|3[01]))\.\d{1,3}\.\d{1,3}(?:\.\d{1,3})?(?![\d.])")]
    private static partial Regex Ipv4();

    [GeneratedRegex(@"(?<![0-9A-Fa-f:])[0-9A-Fa-f]{2}(?::[0-9A-Fa-f]{2}){5}(?![0-9A-Fa-f:])")]
    private static partial Regex Mac();

    [GeneratedRegex("<script(?![^>]*\\bsrc=)[^>]*>")]
    private static partial Regex InlineScript();
}
