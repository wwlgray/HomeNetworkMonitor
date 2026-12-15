using HomeNetworkMonitor.Web.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HomeNetworkMonitor.Web.Controllers;

/// <summary>The public side: the project homepage at the root, and a health probe for monitors.</summary>
[AllowAnonymous]
public sealed class HomeController(HnmDbContext db, DataFolderPath dataFolder) : Controller
{
    /// <summary>The project homepage: what it is, screenshots, the repo and a short install.
    /// No data from the dashboard - that sits behind the login at /network.</summary>
    [HttpGet("/")]
    public IActionResult Index()
    {
        // The header differs for a signed-in visitor (Dashboard, Sign out with its antiforgery token),
        // so the page is never stored and served to someone else.
        Response.Headers.CacheControl = "no-cache, no-store";
        return View();
    }

    /// <summary>For an uptime monitor: is the site up, which database it uses, can it reach it, and
    /// can it write its data folder (sign-in keys, the log). Says nothing about the network, home, or whether an
    /// admin exists.</summary>
    [HttpGet("/healthz")]
    public async Task<IActionResult> Health(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        bool database;
        try { database = await db.Database.CanConnectAsync(ct); }
        catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException) { database = false; }
        var storage = Services.DataFolder.IsWritable(dataFolder.Path);
        // Which database is in use: a host that lost its settings falls back to SQLite quietly,
        // and this is where that shows at a glance.
        var provider = db.Database.IsSqlServer() ? "SqlServer" : "Sqlite";
        return database
            ? Json(new { ok = true, provider, database, storage })
            : StatusCode(StatusCodes.Status503ServiceUnavailable, new { ok = false, provider, database, storage });
    }
}
