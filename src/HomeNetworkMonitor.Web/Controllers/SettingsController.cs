using HomeNetworkMonitor.Web.Data;
using HomeNetworkMonitor.Web.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace HomeNetworkMonitor.Web.Controllers;

/// <summary>
/// The Settings tab's data on the site, in the same shape as home's /api/settings so the shared
/// js/settings.js draws both: grouped items (key, label, kind, value, help), plus the antiforgery
/// header and token a save sends back, and an "account" section (password and passkeys) the site
/// has and home does not. Saving checks every value first and writes none if any is wrong.
/// </summary>
[Authorize]
[TypeFilter(typeof(NetworkDatabaseFilter))]
public sealed class SettingsController(SiteSettings settings, HomePushKey homeKey, HnmDbContext db, IAntiforgery antiforgery) : Controller
{
    /// <summary>The antiforgery header name, shared with Program.cs and the page.</summary>
    public const string CsrfHeader = "X-CSRF-TOKEN";

    [HttpGet("network/api/settings"), HttpGet("network/live/api/settings")]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-cache, no-store";
        var tokens = antiforgery.GetAndStoreTokens(HttpContext);
        var view = await settings.ViewAsync(ct);
        var key = await homeKey.GetAsync(ct);
        var (location, fromHome) = await SiteHomeLocation.EffectiveAsync(db, ct);
        return Json(new
        {
            csrf = new { header = CsrfHeader, token = tokens.RequestToken },
            account = true,
            items = view.Select(s => new
            {
                key = s.Definition.Key,
                label = s.Definition.Label,
                group = s.Definition.Group,
                // Home's location, once home has sent one, is shown but not editable here.
                kind = s.Definition.Key == SiteSettings.HomeLocationKey && fromHome ? "readonly" : s.Definition.Kind.ToString().ToLowerInvariant(),
                help = s.Definition.Key == SiteSettings.HomeLocationKey && fromHome
                    ? "Sent by home with each push (home's Settings → Display → Home location). Change it there."
                    : s.Definition.Help,
                value = s.Definition.Key == SiteSettings.HomeLocationKey && fromHome ? location!.ToString() : s.Value,
                from_default = s.FromDefault,
                min = s.Definition.Kind == SiteSettingKind.Number ? s.Definition.Min : (int?)null,
                max = s.Definition.Kind == SiteSettingKind.Number ? s.Definition.Max : (int?)null,
                choices = s.Definition.Choices,
            }).Append(new
            {
                // Pairs a home with this site; kept in NetworkPushKey, where the push endpoint reads it.
                key = HomePushKey.SettingKey,
                label = "Home's public key",
                group = "Home",
                kind = "lines",
                help = "Pairs your home service with this site. Copy it from home's Settings → Website → Public key. "
                       + "Until one is saved, every push is refused. Replacing it pairs a different home.",
                value = key ?? "",
                from_default = key is null,
                min = (int?)null,
                max = (int?)null,
                choices = (IReadOnlyList<string>?)null,
            }),
        });
    }

    public sealed class SaveRequest
    {
        public Dictionary<string, string?> Values { get; set; } = [];
    }

    [HttpPost("network/api/settings"), HttpPost("network/live/api/settings"), ValidateAntiForgeryToken, RequestSizeLimit(16384)]
    public async Task<IActionResult> Save([FromBody] SaveRequest? request, CancellationToken ct)
    {
        if (request is null || request.Values.Count == 0) return BadRequest(new { ok = false, problems = new[] { "Nothing to save." } });
        // Home's key first: checked before anything is written, so a bad key saves nothing.
        string? pem = null;
        if (request.Values.Remove(HomePushKey.SettingKey, out var rawKey))
        {
            try { pem = HomePushKey.Validate(rawKey); }
            catch (SiteSettingException ex) { return BadRequest(new { ok = false, problems = new[] { ex.Message } }); }
        }
        if (request.Values.ContainsKey(SiteSettings.HomeLocationKey) && (await SiteHomeLocation.EffectiveAsync(db, ct)).FromHome)
            return BadRequest(new { ok = false, problems = new[] { "Home location: home sends its own; change it in home's Settings." } });
        if (request.Values.Count > 0)
        {
            var problems = await settings.SaveAsync(request.Values, ct);
            if (problems.Count > 0) return BadRequest(new { ok = false, problems });
        }
        if (pem is not null) await homeKey.SaveAsync(pem, User.Identity?.Name ?? "admin", ct);
        return Json(new { ok = true });
    }
}
