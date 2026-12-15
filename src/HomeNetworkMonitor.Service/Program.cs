using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Ingest;
using HomeNetworkMonitor.Service;
using HomeNetworkMonitor.Database;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting.WindowsServices;

// ------------------------------------------------------------------ command line
switch (args.FirstOrDefault())
{
    // The command the installer actually runs: sets the admin password in the database the
    // service uses. Resolved before the web host exists, so it never opens a port.
    // Both commands get the arguments *after* their own name - passing the whole array made the
    // no-argument guard trip on the subcommand itself, so the command could never run.
    case "set-admin":
        return CommandLine.Dispatch("set-admin", args[1..]);
    case "hash-password":
        return CommandLine.Dispatch("hash-password", args[1..]);
}

// The content root is the directory the executable lives in, not the working directory. A Windows
// service is started by the SCM with its working directory set to C:\Windows\System32, so reading
// appsettings.json from the current directory would silently miss it and Kestrel would fall back
// to port 5000. Pin the root to the base directory and it works whether the service starts it,
// `dotnet run` starts it, or someone launches the exe by full path from anywhere.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

// Runs as a Windows service when the SCM starts it, and as an ordinary console app otherwise.
builder.Host.UseWindowsService(options => options.ServiceName = "HomeNetworkMonitor");

// The database follows the same rule: next to the executable by default, so a service and a
// console run share one database. HNM_DATA_DIR or the DataDirectory setting moves it.
var dataDirectory = builder.Configuration["HomeNetworkMonitor:DataDirectory"] is { Length: > 0 } configured
                        ? configured
                        : Environment.GetEnvironmentVariable("HNM_DATA_DIR") is { Length: > 0 } fromEnvironment
                            ? fromEnvironment
                            : Path.Combine(AppContext.BaseDirectory, "data");
Directory.CreateDirectory(dataDirectory);

var store = new Store(Path.Combine(dataDirectory, "homenetworkmonitor.db"));
builder.Services.AddSingleton(store);

// The website push (phase 3). Off until a site URL is configured in Settings; ApplySettings is
// called at start and after every settings save, so turning pushing on needs no restart.
// Demo mode: synthetic data in the throwaway database this run was started with. Same switch the
// Python collector used - the HNM_DEMO environment variable, or --demo on the command line. The
// production service never sets either; the runbook says the console demo run does.
var demoMode = string.Equals(builder.Configuration["HomeNetworkMonitor:Demo"], "1", StringComparison.OrdinalIgnoreCase)
               || string.Equals(Environment.GetEnvironmentVariable("HNM_DEMO"), "1", StringComparison.OrdinalIgnoreCase)
               || string.Equals(Environment.GetEnvironmentVariable("HNM_DEMO"), "true", StringComparison.OrdinalIgnoreCase)
               || args.Contains("--demo", StringComparer.OrdinalIgnoreCase);

// Guard: demo mode seeds a throwaway admin, so it must never run against a real database. The
// production data directory is off limits to a demo run, whatever it was started with: the
// configured one, the one the environment names, or the one next to the executable.
if (demoMode && IsProductionDataDir(dataDirectory))
{
    Console.Error.WriteLine(
        $"Demo mode refused: the data directory is the production one ({dataDirectory}). " +
        "A demo run writes synthetic data and a throwaway admin; point HNM_DATA_DIR at a " +
        "throwaway folder instead.");
    return 1;
}

static bool IsProductionDataDir(string dataDirectory)
{
    var full = Path.GetFullPath(dataDirectory);
    var production = Path.GetFullPath(@"C:\Services\HomeNetworkMonitor\data");
    return full.Equals(production, StringComparison.OrdinalIgnoreCase);
}

// ------------------------------------------------------------------ ingest
// GeoIP databases live next to the database, in a geoip/ folder. Never committed; downloaded
// monthly at runtime (db-ip lite, CC BY 4.0 - attribution stays in the README).
var geo = new GeoIp(Path.Combine(dataDirectory, "geoip"));
var live = new LiveState();
var ingest = new IngestHost(store, geo, live);
var inventory = new DeviceInventory(store);
// Legacy stand-ins (devices the import keyed by IP) whose IP a real device has since held are
// folded into that device once, at start-up; later ones are folded as each poll sees them.
var legacyMerged = store.MergeLegacyDevices();
if (legacyMerged > 0) Console.WriteLine($"Devices: merged {legacyMerged} imported device(s) into their MAC records.");
builder.Services.AddSingleton(geo);
builder.Services.AddSingleton(live);
builder.Services.AddSingleton(ingest);
builder.Services.AddSingleton(inventory);

// The listeners are owned here, not by IngestHost: the settings page can turn them on and off
// at runtime, and a port may be busy at startup (the container owns 5514 until the cutover).
// Both are off by default; the runbook says when to enable them.
var flowSlot = new ListenerSlot();
var syslogSlot = new ListenerSlot();
builder.Services.AddSingleton(flowSlot);
builder.Services.AddSingleton(syslogSlot);

// Builds a flow listener from the current settings. The callback feeds the live ticker.
Func<UdpFlowListener> BuildFlowListener = () =>
{
    var port = int.TryParse(store.GetSetting(SettingsStore.FlowPortKey), out var p) ? p : 2055;
    return new UdpFlowListener(ingest.Traffic, port, onFlow: (record, when) =>
    {
        // Observe only: the listener already added this record to the aggregator.
        ingest.Live.NoteFlow(when, record.Src ?? "?");
        var classified = TrafficAggregator.Classify(record);
        if (classified is not null)
        {
            var (lan, remote, rport, up, down, packets) = classified.Value;
            ingest.Live.AddFlow(new FlowClassification(lan, remote, rport, record.Proto, up, down), when);
            ingest.Live.AddRateBoth(when, up, down);
        }
        return Task.CompletedTask;
    });
};

// Same for syslog.
Func<SyslogListener> BuildSyslogListener = () =>
{
    var port = int.TryParse(store.GetSetting(SettingsStore.SyslogPortKey), out var p) ? p : 5514;
    return new SyslogListener(port, onLine: (entry, sender) =>
    {
        ingest.Live.NoteSyslog(DateTimeOffset.UtcNow, sender);
        ingest.Events.Add(entry);
    });
};

// Start (or stop) the listeners from the current settings. A port already in use is reported,
// not fatal: the rest of the service keeps running and the settings page can fix the port.
void ApplyIngestSettings(ListenerSlot slot, bool enabled, Func<IDisposable> build, string what)
{
    try
    {
        if (enabled && !slot.IsRunning) slot.Attach(build());
        else if (!enabled && slot.IsRunning) slot.Detach();
    }
    catch (SocketException ex)
    {
        // The port is taken (usually by the container until the cutover). Say so, keep going.
        Console.Error.WriteLine($"Ingest listener ({what}) could not bind: {ex.SocketErrorCode}");
    }
}

ApplyIngestSettings(flowSlot, store.GetSetting(SettingsStore.FlowListenKey) == "1", BuildFlowListener, "flow");
ApplyIngestSettings(syslogSlot, store.GetSetting(SettingsStore.SyslogListenKey) == "1", BuildSyslogListener, "syslog");

// Demo mode: seed synthetic data and start the fake generator. The seed is idempotent, so
// restarting the console run does not double the history. The fake router poll feeds the same
// RouterState shape a real poll produces, and the inventory applies it like any other poll.
DemoData? demo = null;
// The radio link: polls the two radios when their hosts are set (or the demo generator).
var radioPoller = new RadioPoller(store);
radioPoller.ApplySettings();
var routerPoller = new FakeRouterPoller(store, inventory);

// The real router backend. Built from the settings; a settings change swaps it in. The poller
// holds it from the next tick, so saving the settings page does not restart the service.
IRouterBackendOwner? peplinkBackend = null;
WanRateBackend? wanRates = null; // the per-WAN rate reader, when an SNMP community is set
string peplinkSignature = "";
void ApplyRouterSettings()
{
    var address = store.GetSetting(SettingsStore.RouterAddressKey) ?? "";
    var user = store.GetSetting(SettingsStore.RouterUserKey) ?? "";
    var password = store.GetSetting(SettingsStore.RouterPasswordKey) ?? "";
    var verifyTls = store.GetSetting(SettingsStore.VerifyTlsKey) == "1";
    var snmpCommunity = store.GetSetting(SettingsStore.RouterSnmpCommunityKey) ?? "";

    if (store.GetSetting(SettingsStore.RouterKey) != PeplinkClient.BackendName)
    {
        // Not polling a Peplink: drop any backend already built, and say why the strip is idle.
        if (peplinkBackend is not null) { peplinkBackend.Dispose(); peplinkBackend = null; wanRates = null; }
        if (peplinkSignature.Length > 0)
        {
            peplinkSignature = "";
            routerPoller.UseBackend(null);
            Console.WriteLine("Router backend: none configured; the dashboard shows no router data.");
        }
        return;
    }
    // The signature is what decides "did anything change". The password is part of it but is
    // never logged, compared or stored anywhere else - a changed password just rebuilds.
    var signature = $"{address}|{user}|{password}|{verifyTls}|{snmpCommunity}";
    if (signature == peplinkSignature) return;
    peplinkBackend?.Dispose();
    IRouterBackendOwner backend = new PeplinkClient(address, user, password, verifyTls);
    wanRates = null;
    // Per-WAN rates: the router's API has none, so its interface counters are read over SNMP
    // v2c - only when a community is set (and SNMP is on at the router, read-only).
    if (snmpCommunity.Length > 0 && Uri.TryCreate(address, UriKind.Absolute, out var routerUri))
        backend = wanRates = new WanRateBackend(backend, new SnmpWanCounters(routerUri.Host, snmpCommunity));
    peplinkBackend = backend;
    peplinkSignature = signature;
    routerPoller.UseBackend(peplinkBackend);
    Console.WriteLine($"Router backend: peplink, polling {address}{(wanRates is null ? "" : ", per-WAN rates over SNMP")}.");
}
if (!demoMode) ApplyRouterSettings();

// The website push (phase 3). Off until a site URL is configured in Settings; ApplySettings is
// called again after every settings save, so turning pushing on needs no restart.
var publisher = new SitePublisher(store, ingest, inventory, routerPoller);
publisher.ApplySettings(); // reads the stored site URL, if any
publisher.UseRadios(radioPoller);
builder.Services.AddSingleton(publisher);
// The Health tab: key machines checked every 30 s, the tailnet every minute, and the WANs from
// the router poll (routerPoller.Wans).
var machineChecker = new MachineChecker(store);
var tailscale = new TailscaleReader();
var healthReport = new HealthReport(store, routerPoller, tailscale);
builder.Services.AddSingleton(healthReport);
publisher.UseHealth(healthReport);
// What is wrong right now: the status line reads it, and the alert rules raise it.
var homeIssues = new HomeIssues(store, routerPoller, radioPoller, publisher, healthReport);
builder.Services.AddSingleton(homeIssues);
// The alerts: raised and cleared here, pushed to the website, which mails them.
var alertEngine = new AlertEngine(store, homeIssues, routerPoller, tailscale);
builder.Services.AddSingleton(alertEngine);
publisher.UseAlerts(alertEngine);

if (demoMode)
{
    // The Health tab's WAN history first, before the fake router poll is switched on: its first
    // good poll records the WANs' states, and the seed only runs on a timeline with none.
    DemoHealth.SeedWans(store, routerPoller.Wans, DateTimeOffset.UtcNow);
    demo = new DemoData(store, ingest.Traffic, ingest.Live, inventory, ingest.Events);
    demo.Start();
    builder.Services.AddSingleton(demo);
    routerPoller.UseFake(() => demo.Poll());
    radioPoller.UseFake(DemoData.LinkReading);
    if (store.LatestRadioSamples().Count == 0) demo.SeedLink(DateTimeOffset.UtcNow);
    demo.SeedDeviceRates(DateTimeOffset.UtcNow);
    DemoHealth.SeedSettings(store);
    DemoHealth.SeedChecks(store, DateTimeOffset.UtcNow);
    machineChecker.UseFake(DemoHealth.Check);
    tailscale.UseFake(DemoHealth.Tailscale);
    Console.WriteLine("Demo mode: synthetic data. This run writes only to its own data directory.");

    // A demo database has no admin yet, and the login page says so. Seed a throwaway admin so the
    // demo can be signed into. The password is the one the runbook tells you to type; it is a
    // placeholder in a database that lives only in this run's data directory and is never used
    // anywhere else. A database that already has an admin is left alone.
    if (!store.AdminIsSet)
        store.SetAdmin(AdminSetup.AdminUserName, PasswordHash.Hash(DemoData.DemoAdminPassword));
}
builder.Services.AddSingleton(routerPoller);
builder.Services.AddSingleton(radioPoller);
radioPoller.Start();
machineChecker.Start();
tailscale.Start();
alertEngine.Start();

// GeoIP: make sure the files exist before the first flow arrives. A machine with no internet
// still runs; it just has no geolocation until a download succeeds. In demo mode there is
// nothing to look up - the fake geolocation is already in the database - so the download is
// skipped entirely: no internet needed, and no surprise traffic from a demo run.
if (!demoMode)
{
    _ = Task.Run(() =>
    {
        try { ingest.EnsureGeo(); }
        catch (Exception ex) { Console.Error.WriteLine($"GeoIP setup failed: {ex.Message}"); }
    });
}

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "hnm.auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.LoginPath = "/login";
        options.ExpireTimeSpan = TimeSpan.FromDays(7);
        options.SlidingExpiration = true;
        options.Events.OnRedirectToLogin = context =>
        {
            // An API call gets a plain 401; a browser gets the login page.
            if (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/health"))
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            else
                context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddAntiforgery(options => options.HeaderName = "RequestVerificationToken");
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("login", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(5) }));
});

// Static web assets (the Dashboard RCL's css, js, map engine, vendor data, flags and the
// runtime config) are served through the manifest built next to the executable. In Development
// the framework reads the manifest from the content root; the content root is pinned to the
// executable's folder above, so point it at the output folder when running from a published
// layout. The production service runs in Production and never touches this.
if (builder.Environment.IsDevelopment())
    builder.Configuration["ContentRoot"] = AppContext.BaseDirectory;

var app = builder.Build();
// A failed or refused website push reaches the event log, not just the health page.
publisher.OnWarning = message => app.Logger.LogWarning("{Message}", message);
tailscale.OnWarning = message => app.Logger.LogWarning("{Message}", message);

app.Use(async (context, next) =>
{
    var headers = context.Response.Headers;
    headers["X-Content-Type-Options"] = "nosniff";
    headers["Referrer-Policy"] = "no-referrer";
    headers["Content-Security-Policy"] =
        "default-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; script-src 'self'; " +
        "connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    await next();
});

// Static assets for the dashboard: css, js, the map engine and its vendor data, the flags.
// They ship from the HomeNetworkMonitor.Dashboard RCL as static web assets and are served from
// there - at publish time they land under wwwroot/_content/HomeNetworkMonitor.Dashboard, not in
// the app's own wwwroot. They carry no data of any kind: the page itself is served by the "/"
// endpoint below, which reads the shell and patches the title in. Registered before the auth
// middleware so the browser can load them on the login page too; the shell page and every data
// endpoint still sit behind the cookie. The runtime config is served by DashboardConfig.Path.
app.UseStaticFiles();

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseAntiforgery();

// ------------------------------------------------------------------ health (no login: a probe has no session)
app.MapGet("/health", (Store store) => Results.Json(new
{
    ok = true,
    service = "HomeNetworkMonitor",
    version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
    schema = Store.SchemaVersion,
    admin_set = store.AdminIsSet,
    snapshots = store.SnapshotCount,
    // Whether the Health tab can read Tailscale under the service's account. No device names.
    tailscale = tailscale.Last is { } ts
        ? new { ok = ts.Ok, error = ts.Error, read = ts.Checked is { } c ? DateTimeOffset.FromUnixTimeSeconds(c) : (DateTimeOffset?)null, ts.Online, ts.Total }
        : null,
    utc = DateTimeOffset.UtcNow,
})).AllowAnonymous();

// ------------------------------------------------------------------ login
app.MapGet("/login", (HttpContext context, IAntiforgery antiforgery, Store store, string? returnUrl) =>
    LoginPage(context, antiforgery, store, LocalOnly(returnUrl), error: null)).AllowAnonymous();

app.MapPost("/login", async ([FromForm] string? userName, [FromForm] string? password, [FromForm] string? returnUrl,
    HttpContext context, IAntiforgery antiforgery, Store store) =>
{
    var admin = store.GetAdmin();
    if (admin is null)
        return LoginPage(context, antiforgery, store, LocalOnly(returnUrl), "No admin is set up yet.");

    var (adminUserName, adminPasswordHash) = admin.Value;
    if (!PasswordHash.UserNameMatches(userName, adminUserName) || !PasswordHash.Verify(password, adminPasswordHash))
        return LoginPage(context, antiforgery, store, LocalOnly(returnUrl), "That user name and password don't match.");

    var identity = new ClaimsIdentity(
        [new Claim(ClaimTypes.Name, adminUserName)], CookieAuthenticationDefaults.AuthenticationScheme);
    await context.SignInAsync(new ClaimsPrincipal(identity),
        new AuthenticationProperties { IsPersistent = true });
    return Results.LocalRedirect(LocalOnly(returnUrl));
}).AllowAnonymous().RequireRateLimiting("login");

// Logout is a plain POST form from the dashboard shell, which carries no antiforgery token
// (the shell is a static file). The cookie is SameSite=Lax and the antiforgery cookie is
// SameSite=Strict, so a cross-site POST never carries the auth cookie - the CSRF risk here is
// a nuisance logout, not a data change, and the login form itself keeps its token.
app.MapPost("/logout", async (HttpContext context) =>
{
    await context.SignOutAsync();
    return Results.Redirect("/login");
}).RequireAuthorization();

// ------------------------------------------------------------------ settings (login required)
app.MapGet("/settings", (Store store, HttpContext context, IAntiforgery antiforgery) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var tokens = antiforgery.GetAndStoreTokens(context);
    var title = SettingsStore.View(store).FirstOrDefault(s => s.Key == SettingsStore.TitleKey)?.Value ?? "Home Network Monitor";
    return Results.Content(SettingsPage(store, title, tokens.FormFieldName, tokens.RequestToken ?? ""), "text/html; charset=utf-8");
}).RequireAuthorization();

app.MapPost("/settings", async (HttpContext context, Store store) =>
{
    // Read the form here rather than as [FromForm] parameters: an unchecked checkbox simply does
    // not arrive, and a missing key means "leave it alone", not "clear it".
    var form = await context.Request.ReadFormAsync();
    var problems = new List<string>();
    foreach (var definition in SettingsStore.Definitions)
    {
        if (!form.TryGetValue(definition.Key, out var raw)) continue;
        try
        {
            SettingsStore.Apply(store, definition, raw);
        }
        catch (SettingException ex)
        {
            problems.Add(ex.Message);
        }
    }
    // Router settings can change the backend the poller talks to: rebuild it here so the next
    // poll already uses the new address, credentials or certificate setting. The website push
    // reads its own settings here too, so saving the site URL needs no restart.
    if (problems.Count == 0) { ApplyRouterSettings(); publisher.ApplySettings(); radioPoller.ApplySettings(); }
    return problems.Count == 0
        ? Results.LocalRedirect("/settings?saved=1")
        : Results.LocalRedirect("/settings?error=" + Uri.EscapeDataString(string.Join(" ", problems)));
}).RequireAuthorization();

app.MapGet("/api/settings", (Store store) => Results.Json(new
{
    items = SettingsStore.View(store).Select(s => new
    {
        key = s.Key, label = s.Label, kind = s.Kind.ToString().ToLowerInvariant(),
        group = s.Group, help = s.Help, depends_on = s.DependsOn,
        // A secret carries `set`, never `value`. That is the contract the tests hold.
        value = s.Value, set = s.Set, from_default = s.FromDefault,
    }),
})).RequireAuthorization();

app.MapGet("/api/health", (Store store, SitePublisher publisher, FakeRouterPoller poller, RadioPoller radios) =>
{
    var (pushed, failed, lastError, lastSnapshot, lastRollup) = publisher.Status;
    var polls = poller.Health;
    return Results.Json(new
    {
        ok = true,
        snapshots = store.SnapshotCount,
        // The radio link: each configured radio's last poll - source (airos or snmp), error,
        // and whether its certificate changed. No host, no address.
        radio_link = RadioPoller.Radios.Select(r => (Id: r, Status: radios.StatusOf(r)))
            .Where(x => x.Status.Configured)
            .Select(x => new { radio = x.Id, ok = x.Status.Ok, source = x.Status.Source, error = x.Status.Error,
                               certificate_changed = x.Status.CertificateChanged, last_ok = x.Status.LastOk }),
        // The router poll: how many, how many failed, the current run of failures and the last
        // error the router gave (its own words; no address, no credential).
        router_poll = new
        {
            polls = polls.Polls,
            failures = polls.Failures,
            failing_now = polls.ConsecutiveFailures,
            last_error = polls.LastError,
            last_error_at = polls.LastErrorAt,
            last_ok_at = polls.LastOkAt,
            // The per-WAN rates (SNMP): off until a community is set; WANs it could not match to
            // an interface, and the last error, so a setup problem shows here.
            wan_rates = wanRates is null ? null : new
            {
                unmatched = wanRates.Status.Unmatched,
                last_error = wanRates.Status.LastError,
            },
        },
        // The website push (phase 3): whether it is on, and what it has and has not managed.
        // The error text never carries the URL's credentials or the key.
        site_push = new
        {
            enabled = publisher.IsEnabled,
            pushed, failed,
            last_error = lastError,
            last_snapshot = lastSnapshot == DateTimeOffset.MinValue ? (DateTimeOffset?)null : lastSnapshot,
            last_rollup = lastRollup == DateTimeOffset.MinValue ? (DateTimeOffset?)null : lastRollup,
        },
    });
}).RequireAuthorization();

// ------------------------------------------------------------------ dashboard
// The home screen behind the login. The page is a shell: every panel is filled by the JSON
// endpoints below, so the HTML carries no data - and in particular no IPs or MACs. The page
// itself is wwwroot/dashboard.html, served as a static file; the title setting is patched in
// here so the shell never has to know about settings.
app.MapGet("/", (Store store, HttpContext context) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var view = SettingsStore.View(store);
    string? Value(string key) => view.FirstOrDefault(s => s.Key == key)?.Value;
    var html = DashboardShell(Value(SettingsStore.TitleKey), Value(SettingsStore.ThemeKey),
        Value(SettingsStore.ThemeAutoDarkKey), Value(SettingsStore.ThemeAutoLightKey));
    return Results.Content(html, "text/html; charset=utf-8");
}).RequireAuthorization();

// The traffic breakdowns for one window and (optionally) one device. Same shape as the Python
// collector's traffic_stats; see DashboardApi for the query shapes. The payload carries no IPs
// or MACs - the eye button's endpoint is the only place they leave.
app.MapGet("/api/stats", (Store store, DeviceInventory inventory, LiveState live, FakeRouterPoller poller,
    string? window, string? lan) =>
{
    var payload = DashboardApi.Stats(store, inventory, live, poller,
        string.IsNullOrWhiteSpace(window) ? "24h" : window,
        string.IsNullOrWhiteSpace(lan) ? null : lan);
    // The front end reads snake_case (live_down_bps, proto_name, first_seen), so the payload is
    // serialised with an explicit snake_case policy - not the Web default's camelCase.
    return Results.Json(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    });
}).RequireAuthorization();

// The eye-button endpoint: admin-only, and the only place IPs and MACs leave the service. The
// cookie is the gate; the answer is HMAC-signed with a per-run key so it cannot be replayed.
// The front end's runtime config for this service (static prefix, eye button, editing). Public
// content - no addresses, no credentials - but only the signed-in page loads it.
app.MapGet(DashboardConfig.Path, () => Results.Text(DashboardConfig.ForLocalService(), "text/javascript; charset=utf-8"))
    .RequireAuthorization();

// A device edit from the devices tab: name and tags, the device named by its opaque key. JSON
// with a custom header the page sets - a cross-site form cannot send either, and a cross-site
// script cannot set the header without a CORS preflight this service never answers.
app.MapPost("/api/devices/edit", async (HttpContext context, Store store) =>
{
    if (context.Request.Headers["X-HNM"] != "1") return Results.StatusCode(StatusCodes.Status403Forbidden);
    if (context.Request.ContentLength is > 4096) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    DashboardApi.DeviceEdit? edit;
    try
    {
        edit = await context.Request.ReadFromJsonAsync<DashboardApi.DeviceEdit>(
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
            { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower });
    }
    catch (System.Text.Json.JsonException) { return Results.BadRequest(); }
    if (edit is null) return Results.BadRequest();
    return DashboardApi.EditDevice(store, edit) ? Results.Ok(new { ok = true }) : Results.NotFound();
}).RequireAuthorization().DisableAntiforgery();

// The link tab: both radios' latest readings and the chosen window's series. No addresses.
app.MapGet("/api/link", (Store store, RadioPoller radios, string? window, string? viewing) =>
{
    // The Link tab says it is open: poll every second while it stays open.
    if (viewing == "1") radios.MarkViewed();
    return Results.Json(LinkApi.Build(store, radios, window ?? "24h", DateTimeOffset.UtcNow),
        new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower,
        });
}).RequireAuthorization();

app.MapGet("/api/devices/ips", (Store store, HttpContext context) =>
    DashboardApi.MapIpEndpoint(store, context)).RequireAuthorization();

// The status line at the top of every page: the open issues, the worst first, and when the
// router last answered. Names only.
app.MapGet("/api/status", (HttpContext context, HomeIssues issues, FakeRouterPoller poller) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var now = DateTimeOffset.UtcNow;
    return Results.Json(new HomeNetworkMonitor.Core.StatusLine
    {
        Issues = [.. issues.Current(now).Select(i => new HomeNetworkMonitor.Core.StatusIssue
        {
            Key = i.Key, Rule = i.Rule, Severity = i.Severity, Title = i.Title, Detail = i.Detail,
            Since = i.Since.ToUnixTimeSeconds(),
        })],
        LastReport = poller.Health.LastOkAt?.ToUnixTimeSeconds(),
        LastReportLabel = "router poll",
        Now = now.ToUnixTimeSeconds(),
    }, HomeNetworkMonitor.Core.PushPayloadJson.Options);
}).RequireAuthorization();

// The Health tab: key machines, the tailnet, and each WAN's state, data use and failover
// timeline. Names only.
app.MapGet("/api/checks", (HttpContext context, HealthReport health) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return Results.Json(health.Build(DateTimeOffset.UtcNow), HomeNetworkMonitor.Core.PushPayloadJson.Options);
}).RequireAuthorization();

// The Alerts tab: open alerts, the history and the rules. The same shape the website serves
// from /network/api/alerts, so the shared front end reads both.
app.MapGet("/api/alerts", (HttpContext context, Store store, AlertEngine alerts, int? take) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var now = DateTimeOffset.UtcNow;
    var rows = store.RecentAlerts(Math.Clamp(take ?? 100, 1, 500));
    static string? Iso(long? t) => t is { } v ? DateTimeOffset.FromUnixTimeSeconds(v).UtcDateTime.ToString("O") : null;
    return Results.Json(new
    {
        open = store.OpenAlerts().Count,
        editable = true,
        rules = alerts.Rules(now),
        alerts = rows.Select(a => new
        {
            id = a.Id, key = a.Key, source = "home", rule = a.Rule, severity = a.Severity, title = a.Title,
            detail = a.Detail, raised = Iso(a.Raised), cleared = Iso(a.Cleared), clear_detail = a.ClearDetail,
        }),
    }, HomeNetworkMonitor.Core.PushPayloadJson.Options);
}).RequireAuthorization();

// A rule turned on or off, or snoozed, from the Alerts tab.
app.MapPost("/api/alerts/rules", async (HttpContext context, AlertEngine alerts) =>
{
    if (context.Request.Headers["X-HNM"] != "1") return Results.StatusCode(StatusCodes.Status403Forbidden);
    if (context.Request.ContentLength is > 1024) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    HomeNetworkMonitor.Core.AlertRuleChange? change;
    try { change = await context.Request.ReadFromJsonAsync<HomeNetworkMonitor.Core.AlertRuleChange>(HomeNetworkMonitor.Core.PushPayloadJson.Options); }
    catch (System.Text.Json.JsonException) { return Results.BadRequest(); }
    if (change is null || !alerts.Apply(change, DateTimeOffset.UtcNow)) return Results.BadRequest();
    return Results.Json(new { ok = true, rules = alerts.Rules(DateTimeOffset.UtcNow) }, HomeNetworkMonitor.Core.PushPayloadJson.Options);
}).RequireAuthorization();

// The device panel: one device by its opaque key - its speed now and its charts (the router's
// per-client speeds) and its current connections (NetFlow). No IP and no MAC in the answer; the
// remote hosts go by their opaque keys.
app.MapGet("/api/device", (HttpContext context, Store store, DeviceInventory inventory, FakeRouterPoller poller, string? key) =>
{
    context.Response.Headers.CacheControl = "no-store";
    return DashboardApi.DeviceDetailJson(DeviceDetailApi.Build(store, inventory, poller, key, DateTimeOffset.UtcNow));
}).RequireAuthorization();

// The device panel's eye button: one IP or one MAC of one device, per click - the same contract
// as the website's reveal endpoint, so the shared front end calls either the same way.
app.MapGet("/api/devices/reveal", (HttpContext context, Store store, string? kind, string? device) =>
{
    context.Response.Headers.CacheControl = "no-store";
    if (kind is not ("ip" or "mac") || !HomeNetworkMonitor.Core.DeviceDetailLimits.IsDeviceKey(device)) return Results.BadRequest();
    return DeviceDetailApi.Reveal(store, kind, device) is { } value
        ? Results.Json(new { kind, device, value })
        : Results.NotFound();
}).RequireAuthorization();

app.Run();
return 0;

// ------------------------------------------------------------------ helpers

/// <summary>Reads the dashboard shell and patches in the title setting. The file itself is
/// static; this is the only dynamic part of the page. The shell's __STATIC__ marker is the
/// static-asset prefix: the Dashboard RCL's assets are served under
/// /_content/HomeNetworkMonitor.Dashboard, which is where the browser fetches css, js, vendor
/// data and flags from.</summary>
static string DashboardShell(string? title, string? theme, string? autoDark, string? autoLight)
{
    var path = DashboardShellPath();
    var html = File.Exists(path)
        ? File.ReadAllText(path)
        : "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>Home Network Monitor</title></head><body>" +
          "<p>Dashboard page not found. Rebuild the service.</p></body></html>";
    // The title and the default theme are the only settings the shell carries.
    return DashboardConfig.PatchShell(html, title, theme, autoDark, autoLight);
}

static string LocalOnly(string? url) =>
    url is { Length: > 0 } && url[0] == '/' && !url.StartsWith("//") && !url.StartsWith("/\\") ? url : "/";

/// <summary>Finds the dashboard shell. The RCL's assets are served through the static web
/// assets manifest, but the shell is read from disk here so the title can be patched in - so
/// the published layout (wwwroot/_content) and the development layout (the RCL's own folder)
/// are both tried. The first file that exists wins.</summary>
static string DashboardShellPath()
{
    // Published: the RCL's assets are copied under wwwroot/_content.
    var published = Path.Combine(AppContext.BaseDirectory, "wwwroot", "_content", "HomeNetworkMonitor.Dashboard", "dashboard.html");
    if (File.Exists(published)) return published;

    // Development (dotnet run / tests): walk up from the output folder until the RCL's own
    // wwwroot is found. The repo layout is src/<project>/bin/<config>/<tfm>, so the RCL sits
    // three levels up from the output folder.
    return FindByWalkingUp("..", "..", "..", "HomeNetworkMonitor.Dashboard", "wwwroot", "dashboard.html")
           ?? published;
}

/// <summary>Walks up from the base directory looking for a path made of the parts given
/// (each may be ".."). Null when nothing matches before the drive root.</summary>
static string? FindByWalkingUp(params string[] parts)
{
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null)
    {
        var candidate = Path.GetFullPath(Path.Combine(directory.FullName, Path.Combine(parts)));
        if (File.Exists(candidate)) return candidate;
        directory = directory.Parent;
    }
    return null;
}

static IResult LoginPage(HttpContext context, IAntiforgery antiforgery, Store store, string returnUrl, string? error)
{
    context.Response.Headers.CacheControl = "no-store";
    var tokens = antiforgery.GetAndStoreTokens(context);
    var title = WebUtility.HtmlEncode(SettingsStore.View(store).FirstOrDefault(s => s.Key == SettingsStore.TitleKey)?.Value
                                      is { Length: > 0 } t ? t : "Home Network Monitor");
    var notice = store.AdminIsSet ? "" :
        "<p class=\"note\">No admin is set up yet. Run <code>HomeNetworkMonitor.Service.exe set-admin</code> " +
        "from an elevated prompt (see the README).</p>";
    var problem = error is null ? "" : $"<p class=\"err\" role=\"alert\">{WebUtility.HtmlEncode(error)}</p>";
    var html = $$"""
        <!DOCTYPE html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <title>Sign in · {{title}}</title>
        <style>
          body{margin:0;min-height:100vh;display:grid;place-items:center;background:#060a1a;color:#dfe8ff;font:15px/1.5 system-ui,Segoe UI,Roboto,sans-serif}
          form{width:min(360px,90vw);padding:28px;border:1px solid #1d2a55;border-radius:14px;background:#0b1230}
          h1{margin:0 0 18px;font-size:20px;letter-spacing:.08em;color:#22e3ff}
          label{display:block;margin:12px 0 4px;color:#8ea0cc;font-size:13px}
          input{box-sizing:border-box;width:100%;padding:10px 12px;border-radius:8px;border:1px solid #24336a;background:#060a1a;color:#dfe8ff;font:inherit}
          button{margin-top:18px;width:100%;padding:10px;border:0;border-radius:8px;background:#22e3ff;color:#04101c;font-weight:600;font:inherit;cursor:pointer}
          .err{color:#ff6b81}.note{color:#ffcf6b;font-size:13px}code{font-size:12px}
        </style></head><body>
        <form method="post" action="/login">
          <h1>{{title.ToUpperInvariant()}}</h1>
          {{notice}}{{problem}}
          <input type="hidden" name="{{tokens.FormFieldName}}" value="{{tokens.RequestToken}}">
          <input type="hidden" name="returnUrl" value="{{WebUtility.HtmlEncode(returnUrl)}}">
          <label for="u">User name</label><input id="u" name="userName" autocomplete="username" required autofocus>
          <label for="p">Password</label><input id="p" name="password" type="password" autocomplete="current-password" required>
          <button type="submit">Sign in</button>
        </form></body></html>
        """;
    return Results.Content(html, "text/html; charset=utf-8");
}

static string SettingsPage(Store store, string title, string fieldName, string requestToken)
{
    var safeTitle = WebUtility.HtmlEncode(title);
    // Grouped, in the order the groups first appear, each with an anchor the dashboard links to
    // (/settings#group-health from the Health tab).
    var rows = string.Concat(SettingsStore.View(store).GroupBy(s => s.Group).Select(g =>
        $"<h2 class=\"group\" id=\"group-{WebUtility.HtmlEncode(g.Key.ToLowerInvariant().Replace(' ', '-'))}\">{WebUtility.HtmlEncode(g.Key)}</h2>" +
        string.Concat(g.Select(Row))));

    static string Row(SettingView s)
    {
        var key = WebUtility.HtmlEncode(s.Key);
        var label = WebUtility.HtmlEncode(s.Label);
        var help = WebUtility.HtmlEncode(s.Help);
        var depends = WebUtility.HtmlEncode(s.DependsOn ?? "");
        var field = s.Kind switch
        {
            SettingKind.Secret =>
                $"<input type=\"password\" name=\"{key}\" autocomplete=\"new-password\" " +
                $"placeholder=\"{(s.Set ? "already set - leave blank to keep it" : "not set")}\">",
            SettingKind.Bool =>
                $"<input type=\"checkbox\" name=\"{key}\" value=\"1\" " +
                $"{(s.Value == "1" ? "checked" : "")}>",
            SettingKind.Choice =>
                "<select name=\"" + key + "\">" +
                string.Concat((SettingsStore.Find(s.Key)?.Choices ?? []).Select(c =>
                    $"<option value=\"{WebUtility.HtmlEncode(c)}\"{(c == s.Value ? " selected" : "")}>{WebUtility.HtmlEncode(c)}</option>")) +
                "</select>",
            SettingKind.Lines =>
                $"<textarea name=\"{key}\" rows=\"5\" spellcheck=\"false\">{WebUtility.HtmlEncode(s.Value ?? "")}</textarea>",
            _ => $"<input type=\"text\" name=\"{key}\" value=\"{WebUtility.HtmlEncode(s.Value ?? "")}\">",
        };
        return $"<div class=\"row\" data-depends=\"{depends}\">" +
               $"<label for=\"f-{key}\">{label}</label>{field}" +
               $"<div class=\"help\">{help}</div></div>";
    }

    var html = $$"""
        <!DOCTYPE html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <title>Settings · {{safeTitle}}</title>
        <link rel="stylesheet" href="{{DashboardConfig.StaticPrefix}}/css/status.css">
        <script src="{{DashboardConfig.StaticPrefix}}/js/status.js" defer></script>
        <style>
          body{margin:0;background:#060a1a;color:#dfe8ff;font:15px/1.5 system-ui,Segoe UI,Roboto,sans-serif}
          main{max-width:760px;margin:0 auto;padding:28px 20px 60px}
          h1{font-size:20px;letter-spacing:.08em;color:#22e3ff;margin:0 0 4px}
          .sub{color:#8ea0cc;font-size:13px;margin-bottom:24px}
          form{border:1px solid #1d2a55;border-radius:14px;background:#0b1230;padding:20px}
          .row{margin:0 0 18px}
          h2.group{font-size:12px;letter-spacing:.14em;text-transform:uppercase;color:#22e3ff;margin:26px 0 12px;
            padding-top:14px;border-top:1px solid #1d2a55;scroll-margin-top:60px}
          h2.group:first-of-type{margin-top:0;padding-top:0;border-top:0}
          textarea{min-height:110px;font-family:ui-monospace,Consolas,monospace;resize:vertical}
          label{display:block;color:#8ea0cc;font-size:13px;margin-bottom:4px}
          input[type=text],input[type=password],select,textarea{box-sizing:border-box;width:100%;padding:9px 11px;border-radius:8px;
            border:1px solid #24336a;background:#060a1a;color:#dfe8ff;font:inherit}
          input[type=checkbox]{width:18px;height:18px}
          .help{color:#6f7fa8;font-size:12px;margin-top:3px}
          button{margin-top:8px;padding:10px 18px;border:0;border-radius:8px;background:#22e3ff;color:#04101c;
            font-weight:600;font:inherit;cursor:pointer}
          a{color:#22e3ff}
        </style></head><body><main>
          <h1>{{safeTitle.ToUpperInvariant()}}</h1>
          <div class="sub">Settings · phase 1</div>
          <form method="post" action="/settings">
            <input type="hidden" name="{{fieldName}}" value="{{requestToken}}">
            {{rows}}
            <button type="submit">Save</button>
          </form>
          <p class="sub"><a href="/health">Health</a></p>
        </main></body></html>
        """;
    return html;
}

/// <summary>
/// Holds one UDP listener so it can be swapped at runtime when the settings change. A port
/// already in use (the container owns 5514 until the cutover) is reported by the caller, not
/// fatal here: the service keeps running and the settings page can fix the port.
/// </summary>
public sealed class ListenerSlot
{
    private IDisposable? _listener;

    public bool IsRunning => _listener is not null;

    public void Attach(IDisposable listener)
    {
        Detach();
        _listener = listener;
    }

    public void Detach()
    {
        _listener?.Dispose();
        _listener = null;
    }
}

/// <summary>For the test host.</summary>
public partial class Program;