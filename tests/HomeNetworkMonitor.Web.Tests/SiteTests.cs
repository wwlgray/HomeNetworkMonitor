using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomeNetworkMonitor.Web.Data;
using HomeNetworkMonitor.Web.Database;
using HomeNetworkMonitor.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace HomeNetworkMonitor.Web.Tests;

/// <summary>
/// The whole site, as Program.cs wires it, on a throwaway SQLite file: the public homepage, the
/// sign-in redirect for pages and 401 for the dashboard's endpoints, first-run setup with its token
/// and its lock, the lockout, the Settings tab's save, a password change signing out the other
/// sessions, and the set-admin command.
/// </summary>
public sealed partial class SiteTests : IDisposable
{
    private const string Password = "correct horse battery";
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "hnm-site-test-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (var o in _owned) o.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    private WebApplicationFactory<Program> Site(string? setupToken = null)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("Site:DataDirectory", _dataDir);
            b.UseSetting("Site:RequireHttps", "false");
            b.UseSetting("Site:SetupToken", setupToken ?? "");
        });
        _owned.Add(factory);
        return factory;
    }

    private static HttpClient Client(WebApplicationFactory<Program> site) =>
        site.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

    private static async Task<string> TokenFrom(HttpClient client, string path)
    {
        var html = await client.GetStringAsync(path);
        return FormToken().Match(html).Groups[1].Value;
    }

    private static async Task CreateAdminAsync(WebApplicationFactory<Program> site, string userName = "owner")
    {
        using var scope = site.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AdminAccounts>().SetAsync(userName, Password);
    }

    private static async Task<HttpResponseMessage> SignInAsync(HttpClient client, string userName = "owner", string password = Password)
    {
        var token = await TokenFrom(client, "/login");
        return await client.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = token, ["userName"] = userName, ["password"] = password, ["returnUrl"] = "/network",
        }));
    }

    // ---------------------------------------------------------------- public side

    [Fact]
    public async Task The_homepage_is_public_and_links_the_repo_and_the_sign_in()
    {
        var client = Client(Site());
        var response = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("https://github.com/wwlgray/HomeNetworkMonitor", html);
        Assert.Contains("href=\"/network\"", html);
        Assert.Contains("id=\"install\"", html);
        Assert.Contains("script-src 'self'", response.Headers.GetValues("Content-Security-Policy").Single());
        Assert.DoesNotMatch(InlineScript(), html);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz")).StatusCode);
    }

    [Fact]
    public async Task The_homepage_header_offers_the_demo_signed_out_and_the_dashboard_signed_in()
    {
        var site = Site();
        await CreateAdminAsync(site);
        var client = Client(site);
        static string Nav(string html) => Regex.Match(html, "<nav>(.*?)</nav>", RegexOptions.Singleline).Groups[1].Value;

        var anonymous = Nav(await client.GetStringAsync("/"));
        Assert.Contains("href=\"/demo\">Demo</a>", anonymous);
        Assert.Contains(">GitHub</a>", anonymous);
        Assert.Contains("href=\"/network\">Sign in</a>", anonymous);
        Assert.DoesNotContain("Sign out", anonymous);

        await SignInAsync(client);
        var home = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, home.StatusCode); // the homepage stays the landing page
        Assert.True(home.Headers.CacheControl!.NoStore);
        var signedIn = Nav(await home.Content.ReadAsStringAsync());
        Assert.Contains("href=\"/network\">Dashboard</a>", signedIn);
        Assert.Contains(">GitHub</a>", signedIn);
        Assert.Contains("Sign out", signedIn);
        Assert.DoesNotContain(">Sign in<", signedIn);

        var dashboard = await client.GetStringAsync("/network");
        Assert.Contains("class=\"ghost top-link\" href=\"https://github.com/wwlgray/HomeNetworkMonitor\"", dashboard);
    }

    [Fact]
    public async Task The_homepage_offers_the_live_demo_and_each_card_opens_its_tab()
    {
        var html = await Client(Site()).GetStringAsync("/");
        Assert.Contains("href=\"/demo\">Try the live demo</a>", html);
        foreach (var tab in new[] { "activity", "devices", "health", "link", "alerts" })
            Assert.Contains($"href=\"/demo#{tab}\"", html);
    }

    [Fact]
    public async Task The_health_probe_says_the_database_and_the_data_folder_are_usable()
    {
        var json = await Client(Site()).GetFromJsonAsync<JsonElement>("/healthz");
        Assert.True(json.GetProperty("ok").GetBoolean());
        Assert.True(json.GetProperty("database").GetBoolean());
        Assert.True(json.GetProperty("storage").GetBoolean());
        Assert.Equal("Sqlite", json.GetProperty("provider").GetString());
    }

    [Theory]
    [InlineData(DatabaseProvider.Sqlite, "https://example.com", true, true)]
    [InlineData(DatabaseProvider.Sqlite, "https://example.com", false, false)] // a local run: SQLite is the default
    [InlineData(DatabaseProvider.Sqlite, null, true, false)]                    // an intranet IIS install with no public address
    [InlineData(DatabaseProvider.SqlServer, "https://example.com", true, false)]
    public void A_hosted_site_on_sqlite_warns_at_start_up(DatabaseProvider provider, string? publicUrl, bool underIis, bool warns)
    {
        var warning = SiteDatabase.FallbackWarning(provider, publicUrl, underIis);
        Assert.Equal(warns, warning is not null);
        if (warns) Assert.Contains("application pool", warning);
    }

    [Fact]
    public void The_file_log_keeps_warnings_and_errors_and_skips_the_rest()
    {
        var folder = Path.Combine(_dataDir, "logs-test");
        using var provider = new FileLogProvider(folder);
        var log = provider.CreateLogger("Test");
        log.LogInformation("routine");
        log.LogWarning("something to look at");
        log.LogError(new InvalidOperationException("boom"), "it broke");
        var text = File.ReadAllText(Assert.Single(Directory.GetFiles(folder, "site-*.log")));
        Assert.DoesNotContain("routine", text);
        Assert.Contains("WARNING Test: something to look at", text);
        Assert.Contains("ERROR Test: it broke", text);
        Assert.Contains("InvalidOperationException: boom", text);
    }

    [Fact]
    public void The_process_log_writes_a_header_then_one_line_a_minute()
    {
        var folder = Path.Combine(_dataDir, "process-test");
        var t = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
        ProcessStatsLog.Write(folder, t);
        ProcessStatsLog.Write(folder, t.AddMinutes(1));
        var lines = File.ReadAllLines(Path.Combine(folder, "process-20261215.csv"));
        Assert.Equal(ProcessStatsLog.Header, lines[0]);
        Assert.Equal(3, lines.Length);
        Assert.Equal(ProcessStatsLog.Header.Split(',').Length, lines[1].Split(',').Length);
        Assert.StartsWith("2026-12-15 12:01:00,", lines[2]);
    }

    [Fact]
    public async Task Pages_with_antiforgery_send_its_cache_header_so_it_does_not_warn()
    {
        var response = await Client(Site()).GetAsync("/login");
        Assert.True(response.Headers.CacheControl!.NoCache);
        Assert.True(response.Headers.CacheControl.NoStore);
    }

    [Theory]
    [InlineData("/network")]
    [InlineData("/network/")]
    [InlineData("/network/live")]
    public async Task A_page_sends_an_anonymous_visitor_to_the_sign_in(string path)
    {
        var response = await Client(Site()).GetAsync(path);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.StartsWith("/login", response.Headers.Location!.PathAndQuery);
    }

    [Theory]
    [InlineData("/network/state")]
    [InlineData("/network/api/stats")]
    [InlineData("/network/api/settings")]
    [InlineData("/network/api/account")]
    [InlineData("/network/live/api/settings")]
    [InlineData("/network/reveal?kind=ip&device=0123456789abcdef")]
    public async Task The_dashboards_endpoints_answer_401_never_a_page(string path)
    {
        var response = await Client(Site()).GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task The_sign_in_page_says_when_there_is_no_admin_yet()
    {
        var html = await Client(Site(setupToken: "tok-123456789")).GetStringAsync("/login");
        Assert.Contains("No admin is set up yet", html);
        Assert.Contains("href=\"/setup\"", html);
        Assert.DoesNotMatch(InlineScript(), html);
    }

    // ---------------------------------------------------------------- first-run setup

    [Fact]
    public async Task Setup_is_closed_without_a_token_and_writes_nothing()
    {
        var site = Site();
        var client = Client(site);
        var page = await client.GetStringAsync("/setup");
        Assert.Contains("Setup is closed", page);
        var response = await client.PostAsync("/setup", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = await TokenFrom(client, "/login"),
            ["token"] = "", ["userName"] = "owner", ["password"] = Password, ["confirmation"] = Password,
        }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var scope = site.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<AdminAccounts>().ExistsAsync());
    }

    [Fact]
    public async Task Setup_takes_the_right_token_once_and_then_locks_itself()
    {
        var site = Site(setupToken: "tok-123456789");
        var client = Client(site);
        async Task<HttpResponseMessage> Post(string token) => await client.PostAsync("/setup", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = await TokenFrom(client, "/setup"),
            ["token"] = token, ["userName"] = "owner", ["password"] = Password, ["confirmation"] = Password,
        }));

        var wrong = await Post("not-it");
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Contains("setup token is not right", await wrong.Content.ReadAsStringAsync());

        var right = await Post("tok-123456789");
        Assert.Equal(HttpStatusCode.Redirect, right.StatusCode);
        Assert.Equal("/network#settings", right.Headers.Location!.OriginalString);
        // Signed in by the setup itself.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/network")).StatusCode);
        // And closed for good, token or not.
        Assert.Equal(HttpStatusCode.NotFound, (await Client(site).GetAsync("/setup")).StatusCode);
    }

    [Fact]
    public void The_setup_token_compare_refuses_an_empty_or_unset_token()
    {
        Assert.False(Controllers.AccountController.TokenMatches(null, "x"));
        Assert.False(Controllers.AccountController.TokenMatches("", ""));
        Assert.False(Controllers.AccountController.TokenMatches("abc", ""));
        Assert.False(Controllers.AccountController.TokenMatches("abc", "abd"));
        Assert.True(Controllers.AccountController.TokenMatches("abc", " abc "));
    }

    // ---------------------------------------------------------------- sign-in

    [Fact]
    public async Task Five_wrong_passwords_lock_the_account_even_against_the_right_one()
    {
        var site = Site();
        await CreateAdminAsync(site);
        var client = Client(site);
        for (var i = 0; i < AdminAccounts.MaxFailedLogins; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await SignInAsync(client, password: "wrong password " + i)).StatusCode);

        var locked = await SignInAsync(client);
        Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
        Assert.Contains("Too many wrong passwords", await locked.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/network")).StatusCode);
    }

    [Fact]
    public async Task The_admin_signs_in_and_sees_the_dashboard_with_the_site_name()
    {
        var site = Site();
        await CreateAdminAsync(site);
        var client = Client(site);
        var signIn = await SignInAsync(client);
        Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);
        Assert.Equal("/network", signIn.Headers.Location!.OriginalString);

        foreach (var path in new[] { "/network", "/network/live" })
        {
            var html = await client.GetStringAsync(path);
            Assert.Contains("Home Network Monitor", html);
            Assert.Contains("data-tab=\"settings\"", html);
            Assert.Contains("<meta name=\"csrf\"", html);
            Assert.DoesNotMatch(InlineScript(), html);
        }
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/network/state")).StatusCode);
    }

    // ---------------------------------------------------------------- settings tab

    [Fact]
    public async Task Settings_save_checks_every_value_and_writes_none_if_one_is_wrong()
    {
        var site = Site();
        await CreateAdminAsync(site);
        var client = Client(site);
        await SignInAsync(client);

        var settings = await client.GetFromJsonAsync<JsonElement>("/network/api/settings");
        Assert.True(settings.GetProperty("account").GetBoolean());
        var csrf = settings.GetProperty("csrf");
        Assert.Equal("X-CSRF-TOKEN", csrf.GetProperty("header").GetString());
        var keys = settings.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("key").GetString()).ToList();
        Assert.Contains(SiteSettings.RetentionDaysKey, keys);
        Assert.Contains(SiteSettings.AlertEmailKey, keys);

        HttpRequestMessage Save(object values) => new(HttpMethod.Post, "/network/api/settings")
        {
            Content = JsonContent.Create(new { values }),
            Headers = { { "X-CSRF-TOKEN", csrf.GetProperty("token").GetString() } },
        };

        // One bad value: refused with its message, and the good one beside it is not written.
        var bad = await client.SendAsync(Save(new Dictionary<string, string> { [SiteSettings.RetentionDaysKey] = "3", [SiteSettings.TitleKey] = "Cabin" }));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("from 7 to 365", await bad.Content.ReadAsStringAsync());

        var good = await client.SendAsync(Save(new Dictionary<string, string> { [SiteSettings.RetentionDaysKey] = "45", [SiteSettings.TitleKey] = "Cabin" }));
        Assert.Equal(HttpStatusCode.OK, good.StatusCode);
        using (var scope = site.Services.CreateScope())
        {
            var s = scope.ServiceProvider.GetRequiredService<SiteSettings>();
            Assert.Equal(45, await s.GetIntAsync(SiteSettings.RetentionDaysKey));
            Assert.Equal("Cabin", await s.GetAsync(SiteSettings.TitleKey));
        }
        Assert.Contains("Cabin", await client.GetStringAsync("/network"));

        // No antiforgery header: refused.
        var forged = await client.PostAsync("/network/api/settings", JsonContent.Create(new { values = new Dictionary<string, string> { [SiteSettings.TitleKey] = "x" } }));
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
    }

    [Fact]
    public async Task Home_is_paired_from_the_settings_tab_and_a_private_key_or_junk_is_refused()
    {
        var site = Site();
        await CreateAdminAsync(site);
        var client = Client(site);
        await SignInAsync(client);
        var settings = await client.GetFromJsonAsync<JsonElement>("/network/api/settings");
        var item = settings.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("key").GetString() == HomePushKey.SettingKey);
        Assert.Equal("", item.GetProperty("value").GetString());
        var token = settings.GetProperty("csrf").GetProperty("token").GetString();
        HttpRequestMessage Save(Dictionary<string, string> values) => new(HttpMethod.Post, "/network/api/settings")
        {
            Content = JsonContent.Create(new { values }),
            Headers = { { "X-CSRF-TOKEN", token } },
        };
        var (privatePem, publicPem) = HomeNetworkMonitor.Core.PushSigner.GenerateKeyPair();

        // A private key pasted by mistake, and junk: refused, and the title beside them not written.
        var wrong = await client.SendAsync(Save(new() { [HomePushKey.SettingKey] = privatePem, [SiteSettings.TitleKey] = "Cabin" }));
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        Assert.Contains("private key", await wrong.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(Save(new() { [HomePushKey.SettingKey] = "-----BEGIN PUBLIC KEY-----\nnope\n-----END PUBLIC KEY-----" }))).StatusCode);
        using (var scope = site.Services.CreateScope())
        {
            Assert.Equal("Home Network Monitor", await scope.ServiceProvider.GetRequiredService<SiteSettings>().GetAsync(SiteSettings.TitleKey));
            Assert.Null(await scope.ServiceProvider.GetRequiredService<HomePushKey>().GetAsync());
        }

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Save(new() { [HomePushKey.SettingKey] = publicPem }))).StatusCode);
        var stored = (await client.GetFromJsonAsync<JsonElement>("/network/api/settings")).GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("key").GetString() == HomePushKey.SettingKey).GetProperty("value").GetString();
        Assert.Equal(publicPem.Trim().Replace("\r\n", "\n"), stored!.Trim());

        // And a push signed by that home is now taken.
        var push = await Client(site).PostAsync("/network/push", NetworkPushTests.Envelope(
            HomeNetworkMonitor.Core.PushKinds.Events, "{\"events\":[]}", privatePem));
        Assert.Equal(HttpStatusCode.OK, push.StatusCode);
    }

    [Fact]
    public async Task Home_location_round_trips_from_a_push_to_the_map_and_never_reaches_a_public_page()
    {
        var site = Site();
        await CreateAdminAsync(site);
        var (privatePem, publicPem) = HomeNetworkMonitor.Core.PushSigner.GenerateKeyPair();
        using (var scope = site.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<HomePushKey>().SaveAsync(HomePushKey.Validate(publicPem), "test");
        var client = Client(site);
        await SignInAsync(client);
        async Task Push(HomeNetworkMonitor.Core.HomeLocation? home)
        {
            var snapshot = new HomeNetworkMonitor.Core.SnapshotPush
            {
                TakenAt = DateTimeOffset.UtcNow, WindowSeconds = 30, Router = "peplink", RouterOk = true,
                Totals = new HomeNetworkMonitor.Core.SnapshotTotals { UpBytes = 1, DownBytes = 2, Flows = 1, Devices = 0, Remotes = 0, Blocked = 0 },
                Router_ = new HomeNetworkMonitor.Core.SnapshotRouter { Ok = true },
                Home = home,
            };
            var response = await Client(site).PostAsync("/network/push",
                NetworkPushTests.Envelope(HomeNetworkMonitor.Core.PushKinds.Snapshot, HomeNetworkMonitor.Core.PushPayloadJson.Write(snapshot), privatePem));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        async Task<JsonElement> Item()
        {
            var settings = await client.GetFromJsonAsync<JsonElement>("/network/api/settings");
            return settings.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("key").GetString() == SiteSettings.HomeLocationKey);
        }
        async Task<HttpResponseMessage> Save(string value)
        {
            var token = (await client.GetFromJsonAsync<JsonElement>("/network/api/settings")).GetProperty("csrf").GetProperty("token").GetString();
            return await client.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/network/api/settings")
            {
                Content = JsonContent.Create(new { values = new Dictionary<string, string> { [SiteSettings.HomeLocationKey] = value } }),
                Headers = { { "X-CSRF-TOKEN", token } },
            });
        }

        // Nothing yet: editable here, the map keeps its default spot, and a bad pair is refused.
        Assert.Equal("text", (await Item()).GetProperty("kind").GetString());
        Assert.DoesNotContain("name=\"hnm-home\"", await client.GetStringAsync("/network"));
        Assert.Equal(HttpStatusCode.BadRequest, (await Save("95, 10")).StatusCode);

        // Home sends one: it wins, shows read-only, cannot be overwritten here, and reaches the map.
        await Push(new HomeNetworkMonitor.Core.HomeLocation(44.9712, -93.2633));
        var item = await Item();
        Assert.Equal("readonly", item.GetProperty("kind").GetString());
        Assert.Equal("44.9712, -93.2633", item.GetProperty("value").GetString());
        var refused = await Save("10, 10");
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("home sends its own", await refused.Content.ReadAsStringAsync());
        Assert.Contains("<meta name=\"hnm-home\" content=\"44.9712,-93.2633\">", await client.GetStringAsync("/network"));

        // Never on a public page, and never in the demo.
        foreach (var page in new[] { "/", "/demo", "/login" })
        {
            var html = await Client(site).GetStringAsync(page);
            Assert.DoesNotContain("44.9712", html);
            Assert.DoesNotContain("-93.2633", html);
        }
        Assert.DoesNotContain("-93.2633", await Client(site).GetStringAsync("/demo/api/stats?window=1h"));

        // Unset at home: the pushed one goes, and the site's own setting is editable and used again.
        await Push(null);
        Assert.Equal("text", (await Item()).GetProperty("kind").GetString());
        Assert.Equal(HttpStatusCode.OK, (await Save("51.5, -0.12")).StatusCode);
        Assert.Contains("<meta name=\"hnm-home\" content=\"51.5,-0.12\">", await client.GetStringAsync("/network"));
    }

    [Theory]
    [InlineData(SiteSettings.AlertEmailKey, "not an address", "not an email address")]
    [InlineData(SiteSettings.TimeZoneKey, "Mars/Olympus", "not a time zone")]
    [InlineData(SiteSettings.SilentMinutesKey, "1", "from 2 to 120")]
    public void A_setting_that_cannot_be_used_says_why(string key, string value, string message)
    {
        var ex = Assert.Throws<SiteSettingException>(() => SiteSettings.Validate(SiteSettings.Find(key)!, value));
        Assert.Contains(message, ex.Message);
    }

    // ---------------------------------------------------------------- account

    [Fact]
    public async Task A_password_change_signs_out_every_other_session_and_the_new_password_works()
    {
        var site = Site();
        await CreateAdminAsync(site);
        var phone = Client(site);
        var laptop = Client(site);
        await SignInAsync(phone);
        await SignInAsync(laptop);
        Assert.Equal(HttpStatusCode.OK, (await phone.GetAsync("/network/state")).StatusCode);

        var settings = await laptop.GetFromJsonAsync<JsonElement>("/network/api/settings");
        var change = new HttpRequestMessage(HttpMethod.Post, "/network/api/account/password")
        {
            Content = JsonContent.Create(new { current = Password, password = "a brand new passphrase", confirmation = "a brand new passphrase" }),
            Headers = { { "X-CSRF-TOKEN", settings.GetProperty("csrf").GetProperty("token").GetString() } },
        };
        Assert.Equal(HttpStatusCode.OK, (await laptop.SendAsync(change)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await laptop.GetAsync("/network/state")).StatusCode); // this session stays
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.GetAsync("/network/state")).StatusCode); // the other is out
        Assert.Equal(HttpStatusCode.BadRequest, (await SignInAsync(Client(site))).StatusCode); // old password
        Assert.Equal(HttpStatusCode.Redirect, (await SignInAsync(Client(site), password: "a brand new passphrase")).StatusCode);
    }

    [Fact]
    public async Task Sign_out_needs_the_antiforgery_token()
    {
        var site = Site();
        await CreateAdminAsync(site);
        var client = Client(site);
        await SignInAsync(client);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/logout", new FormUrlEncodedContent([]))).StatusCode);
        var html = await client.GetStringAsync("/network");
        var token = FormToken().Match(html).Groups[1].Value;
        var response = await client.PostAsync("/logout", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/", response.Headers.Location!.OriginalString); // back to the homepage, not the sign-in form
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/network/state")).StatusCode);
    }

    // ---------------------------------------------------------------- set-admin

    [Fact]
    public async Task Set_admin_creates_the_admin_then_resets_it_and_refuses_arguments_and_mismatches()
    {
        Directory.CreateDirectory(_dataDir);
        var connection = $"Data Source={Path.Combine(_dataDir, "cli.db")};Foreign Keys=True";
        var root = AppContext.BaseDirectory;
        var output = new StringWriter();
        var error = new StringWriter();

        Assert.Equal(SiteCommands.UnexpectedArgument,
            await SiteCommands.SetAdminAsync(DatabaseProvider.Sqlite, connection, root, ["hunter2"], new StringReader(""), output, error));

        Assert.Equal(SiteCommands.Refused, await SiteCommands.SetAdminAsync(DatabaseProvider.Sqlite, connection, root, [],
            new StringReader($"owner\n{Password}\nsomething else\n"), output, error));

        Assert.Equal(0, await SiteCommands.SetAdminAsync(DatabaseProvider.Sqlite, connection, root, [],
            new StringReader($"owner\n{Password}\n{Password}\n"), output, error));
        Assert.DoesNotContain(Password, output.ToString() + error.ToString());

        var options = new DbContextOptionsBuilder<HnmDbContext>().UseSqlite(connection).Options;
        await using (var db = new HnmDbContext(options))
        {
            var admin = Assert.Single(db.SiteAdmins);
            Assert.Equal("owner", admin.UserName);
            admin.Lockout_Date = DateTime.UtcNow.AddHours(1);
            await db.SaveChangesAsync();
        }

        // Again: one admin still, a new name, the lockout cleared.
        Assert.Equal(0, await SiteCommands.SetAdminAsync(DatabaseProvider.Sqlite, connection, root, [],
            new StringReader($"owner2\n{Password}\n{Password}\n"), output, error));
        await using (var db = new HnmDbContext(options))
        {
            var admin = Assert.Single(db.SiteAdmins);
            Assert.Equal("owner2", admin.UserName);
            Assert.Null(admin.Lockout_Date);
        }
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex FormToken();

    /// <summary>A script tag with a body: the CSP would block it.</summary>
    [GeneratedRegex("<script(?![^>]*\\bsrc=)[^>]*>")]
    private static partial Regex InlineScript();
}
