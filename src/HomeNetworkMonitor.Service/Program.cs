using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using HomeNetworkMonitor.Core;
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
    case "hash-password":
        return HashPassword(args[1..]);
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

var app = builder.Build();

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

app.MapGet("/api/health", (Store store) => Results.Json(new { ok = true, snapshots = store.SnapshotCount }))
    .RequireAuthorization();

app.Run();
return 0;

// ------------------------------------------------------------------ helpers

/// <summary>`hash-password`: reads a password and prints the stored form. Never prints the password.</summary>
static int HashPassword(string[] args)
{
    string password;
    if (args.Length > 0)
    {
        // Reading from an argument puts the password in the shell history and the process list.
        Console.Error.WriteLine("Pass the password on stdin, not as an argument: " +
                                "it would be visible in the shell history and to other processes.");
        return 2;
    }
    Console.Error.Write("Admin password: ");
    password = Console.IsInputRedirected ? Console.ReadLine() ?? "" : ReadHidden();
    if (password.Length < PasswordHash.MinimumLength)
    {
        Console.Error.WriteLine($"Use at least {PasswordHash.MinimumLength} characters.");
        return 1;
    }
    Console.Error.WriteLine($"Store this in the admin table (minimum {PasswordHash.MinimumIterations} PBKDF2 iterations):");
    Console.WriteLine(PasswordHash.Hash(password));
    return 0;
}

static string LocalOnly(string? url) =>
    url is { Length: > 0 } && url[0] == '/' && !url.StartsWith("//") && !url.StartsWith("/\\") ? url : "/";

static string ReadHidden()
{
    var text = new System.Text.StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) break;
        if (key.Key == ConsoleKey.Backspace) { if (text.Length > 0) text.Length--; }
        else if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
    }
    Console.Error.WriteLine();
    return text.ToString();
}

static IResult LoginPage(HttpContext context, IAntiforgery antiforgery, Store store, string returnUrl, string? error)
{
    context.Response.Headers.CacheControl = "no-store";
    var tokens = antiforgery.GetAndStoreTokens(context);
    var title = WebUtility.HtmlEncode(SettingsStore.View(store).FirstOrDefault(s => s.Key == SettingsStore.TitleKey)?.Value
                                      is { Length: > 0 } t ? t : "Home Network Monitor");
    var notice = store.AdminIsSet ? "" :
        "<p class=\"note\">No admin is set up yet. Run <code>HomeNetworkMonitor.Service hash-password</code> " +
        "and put the result in the admin table (see the README).</p>";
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
    var rows = string.Concat(SettingsStore.View(store).Select(Row));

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
        <style>
          body{margin:0;background:#060a1a;color:#dfe8ff;font:15px/1.5 system-ui,Segoe UI,Roboto,sans-serif}
          main{max-width:760px;margin:0 auto;padding:28px 20px 60px}
          h1{font-size:20px;letter-spacing:.08em;color:#22e3ff;margin:0 0 4px}
          .sub{color:#8ea0cc;font-size:13px;margin-bottom:24px}
          form{border:1px solid #1d2a55;border-radius:14px;background:#0b1230;padding:20px}
          .row{margin:0 0 18px}
          label{display:block;color:#8ea0cc;font-size:13px;margin-bottom:4px}
          input[type=text],input[type=password],select{box-sizing:border-box;width:100%;padding:9px 11px;border-radius:8px;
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

/// <summary>For the test host.</summary>
public partial class Program;