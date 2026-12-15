using System.Threading.RateLimiting;
using HomeNetworkMonitor.Web;
using HomeNetworkMonitor.Web.Controllers;
using HomeNetworkMonitor.Web.Data;
using HomeNetworkMonitor.Web.Services;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

// The hosted Home Network Monitor site. Home pushes signed snapshots to /network/push; the admin
// signs in and sees the dashboard at /network from anywhere. The root (/) is the public project
// homepage. SQLite by default, SQL Server by configuration.

// The content root (and with it wwwroot, the scripts and the default data folder) is the folder the
// executable lives in, not the working directory: started from anywhere else, the site would
// otherwise look for its files there and serve none of them.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });

var site = builder.Configuration.GetSection(SiteOptions.SectionName).Get<SiteOptions>() ?? new SiteOptions();
var contentRoot = AppContext.BaseDirectory;
var connectionString = SiteDatabase.ConnectionString(builder.Configuration, site, contentRoot);

// ------------------------------------------------------------------ command line
// Answered before the web host starts, so they never open a port.
switch (args.FirstOrDefault())
{
    case "set-admin":
        return await SiteCommands.SetAdminAsync(site.Provider, connectionString, contentRoot, args[1..]);
    case "db-init":
        return await SiteCommands.DbInitAsync(site.Provider, connectionString, contentRoot, args[1..]);
}

builder.Services.Configure<SiteOptions>(builder.Configuration.GetSection(SiteOptions.SectionName));
builder.Services.Configure<EmailOptions>(builder.Configuration.GetSection(EmailOptions.SectionName));
builder.Services.AddDbContext<HnmDbContext>(options => SiteDatabase.Configure(options, site.Provider, connectionString));
builder.Services.AddControllersWithViews();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<SiteSettings>();
builder.Services.AddScoped<AdminAccounts>();
builder.Services.AddScoped<HomePushKey>();
// The public demo's invented network: made up from the clock, never the database.
builder.Services.AddSingleton<DemoNetwork>();
builder.Services.AddSingleton<PasskeyChallenges>();
builder.Services.AddScoped<IEmailSender, SmtpEmailSender>();
// The prune, after the retention in Settings; and the alerts: "home has gone quiet" and the
// alerts home pushes, mailed to the address in Settings.
builder.Services.AddScoped<NetworkRetention>();
builder.Services.AddHostedService<NetworkRetentionService>();
builder.Services.AddScoped<NetworkAlerts>();
builder.Services.AddHostedService<NetworkAlertService>();

// Sign-in keys on disk next to the data, so a restart or an app-pool recycle does not sign the
// admin out. The folder survives deploys (publishing does not delete files it did not send).
var dataDirectory = site.DataDirectoryOrDefault(contentRoot);
// Warnings and errors also go to a file a day in the data folder: on a shared host that is often
// the only log within reach.
builder.Logging.AddProvider(new FileLogProvider(Path.Combine(dataDirectory, "logs")));
builder.Services.AddSingleton(new DataFolderPath(dataDirectory));
// Once a minute, the site's own memory and start time to logs/process-yyyyMMdd.csv: on a shared host
// the only way to see a memory limit biting or the pool recycling it.
builder.Services.AddHostedService<ProcessStatsLog>();
builder.Services.AddDataProtection()
    .SetApplicationName("HomeNetworkMonitor.Web")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDirectory, "keys")));

var requireHttps = site.RequireHttps && !builder.Environment.IsDevelopment();
// The port http is redirected to. Behind IIS (or any proxy that ends TLS) the app cannot discover
// it, and without one the redirect silently does nothing - http would stay http.
builder.Services.AddHttpsRedirection(options => options.HttpsPort = site.HttpsPort);
builder.Services.AddHsts(options => { options.MaxAge = TimeSpan.FromDays(365); options.IncludeSubDomains = true; });

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "hnm.site";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = requireHttps ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        options.LoginPath = "/login";
        options.LogoutPath = "/logout";
        options.ExpireTimeSpan = TimeSpan.FromDays(14);
        options.SlidingExpiration = true;
        // A password change, a passkey change or set-admin signs out every other session.
        options.Events.OnValidatePrincipal = AccountController.ValidatePrincipalAsync;
        options.Events.OnRedirectToLogin = context =>
        {
            // The dashboard's own endpoints are called from its scripts: they need a 401 to know
            // the session ended, not an HTML sign-in page. The page itself (/network, /network/live)
            // is a top-level navigation and keeps the redirect.
            if (NetworkLiveController.IsLiveApiPath(context.Request.Path) || NetworkPushController.IsPushPath(context.Request.Path))
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            else
                context.Response.Redirect(context.RedirectUri);
            return Task.CompletedTask;
        };
    });
// No fallback policy: the dashboard's controllers say [Authorize] themselves, so a plain visitor is
// only ever sent to sign in when they asked for the dashboard. A path that does not exist is a 404,
// not a sign-in page. (SiteTests holds every real data endpoint to 401 when signed out.)
builder.Services.AddAuthorization();
// The dashboard sends its token in a header on JSON and fetch requests; forms keep the field.
builder.Services.AddAntiforgery(options => options.HeaderName = SettingsController.CsrfHeader);

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    static RateLimitPartition<string> PerAddress(HttpContext context, int permits, TimeSpan window) =>
        RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = window, QueueLimit = 0 });
    // Password sign-ins and setup: more typos than anyone makes, far fewer than a guess needs.
    // The account also locks after five wrong passwords in a row (AdminAccounts).
    options.AddPolicy(AccountController.LoginRateLimitPolicy, c => PerAddress(c, 20, TimeSpan.FromMinutes(5)));
    options.AddPolicy(AccountController.PasskeyRateLimitPolicy, c => PerAddress(c, 20, TimeSpan.FromMinutes(1)));
    // Home's push: a snapshot every 30 seconds plus rollups, addresses, events and history
    // answers, the link every two seconds while the Link tab is open and a device's detail every
    // five while its panel is. 90 a minute covers all of that with a backfill running.
    options.AddPolicy(NetworkPushController.RateLimitPolicy, c => PerAddress(c, 90, TimeSpan.FromMinutes(1)));
    // The eye button: one IP or MAC per click. A handful a minute is the admin; more is a scraper.
    options.AddPolicy(NetworkLiveController.RevealRateLimitPolicy, c => PerAddress(c, 10, TimeSpan.FromMinutes(1)));
    // The public demo: its page polls stats every 5 s, the link every 2 s while that tab is open
    // and a device every 5 s while its panel is - about 60 a minute. Four times that, per address.
    options.AddPolicy(DemoController.RateLimitPolicy, c => PerAddress(c, 240, TimeSpan.FromMinutes(1)));
});

var app = builder.Build();

await SiteDatabase.PrepareAsync(app.Services, site.Provider, contentRoot, app.Logger);
if (SiteDatabase.FallbackWarning(site.Provider, site.PublicUrl, SiteDatabase.UnderIis()) is { } fallback)
    app.Logger.LogWarning("{Warning}", fallback);
// When the host asks the site to stop (an idle timeout, a recycle, a publish), say so with the
// uptime: on a shared host that is how an idle pool shows, and the "home has gone quiet" alert only
// runs while the site does. A process that is killed outright logs nothing - that is the difference.
var startedAt = DateTime.UtcNow;
app.Lifetime.ApplicationStopping.Register(() =>
    app.Logger.LogWarning("Site stopping after {Minutes:0.0} minutes (asked by the host).", (DateTime.UtcNow - startedAt).TotalMinutes));
if (!DataFolder.IsWritable(dataDirectory))
    app.Logger.LogError("The data folder is not writable: sign-ins will not survive a restart and there is no log file. Give the site's account write access to {Folder}.", dataDirectory);

if (!app.Environment.IsDevelopment()) app.UseExceptionHandler("/error");
if (requireHttps)
{
    app.UseHsts();
    app.UseHttpsRedirection();
}
app.Use(async (context, next) =>
{
    SecurityHeaders.Apply(context.Response.Headers);
    await next();
});
// A missing file (a path with an extension that ends up 404) is never cacheable: a CDN in front
// once kept a 404 for a script that had only been unreadable for a moment.
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        if (context.Response.StatusCode == StatusCodes.Status404NotFound && Path.HasExtension(context.Request.Path.Value))
            context.Response.Headers.CacheControl = "no-store";
        return Task.CompletedTask;
    });
    await next();
});
// The Dashboard library, the icons and the site's own scripts and styles come from copies
// embedded in the assembly, ahead of the static files, so the host's file permissions cannot turn
// them into 404s (EmbeddedAssets). Those paths only.
app.Use(async (context, next) =>
{
    if (!await EmbeddedAssets.TryServeAsync(context)) await next();
});
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapGet("/error", () => Results.Problem("Something went wrong.")).AllowAnonymous();
// Old links and bookmarks: the settings page is a tab now.
app.MapGet("/settings", () => Results.Redirect("/network#settings"));
app.MapControllers();
app.Run();
return 0;

/// <summary>The data folder, for the health probe.</summary>
public sealed record DataFolderPath(string Path);

/// <summary>For the test host.</summary>
public partial class Program;
