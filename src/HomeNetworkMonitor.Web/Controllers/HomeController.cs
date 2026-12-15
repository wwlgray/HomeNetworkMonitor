using HomeNetworkMonitor.Web.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace HomeNetworkMonitor.Web.Controllers;

/// <summary>The public side: the project homepage at the root, and a health probe for monitors.</summary>
[AllowAnonymous]
public sealed class HomeController(HnmDbContext db) : Controller
{
    /// <summary>The project homepage: what it is, screenshots, the repo and a short install.
    /// No data from the dashboard - that sits behind the login at /network.</summary>
    [HttpGet("/")]
    public IActionResult Index()
    {
        Response.Headers.CacheControl = "public, max-age=300";
        return View();
    }

    /// <summary>For an uptime monitor: is the site up and can it reach its database. Says nothing
    /// about the network, home, or whether an admin exists.</summary>
    [HttpGet("/healthz")]
    public async Task<IActionResult> Health(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        bool database;
        try { database = await db.Database.CanConnectAsync(ct); }
        catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException) { database = false; }
        return database ? Json(new { ok = true }) : StatusCode(StatusCodes.Status503ServiceUnavailable, new { ok = false });
    }
}
