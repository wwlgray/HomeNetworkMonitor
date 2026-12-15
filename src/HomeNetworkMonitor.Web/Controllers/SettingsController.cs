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
public sealed class SettingsController(SiteSettings settings, IAntiforgery antiforgery) : Controller
{
    /// <summary>The antiforgery header name, shared with Program.cs and the page.</summary>
    public const string CsrfHeader = "X-CSRF-TOKEN";

    [HttpGet("network/api/settings"), HttpGet("network/live/api/settings")]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        Response.Headers.CacheControl = "no-store";
        var tokens = antiforgery.GetAndStoreTokens(HttpContext);
        var view = await settings.ViewAsync(ct);
        return Json(new
        {
            csrf = new { header = CsrfHeader, token = tokens.RequestToken },
            account = true,
            items = view.Select(s => new
            {
                key = s.Definition.Key,
                label = s.Definition.Label,
                group = s.Definition.Group,
                kind = s.Definition.Kind.ToString().ToLowerInvariant(),
                help = s.Definition.Help,
                value = s.Value,
                from_default = s.FromDefault,
                min = s.Definition.Kind == SiteSettingKind.Number ? s.Definition.Min : (int?)null,
                max = s.Definition.Kind == SiteSettingKind.Number ? s.Definition.Max : (int?)null,
                choices = s.Definition.Choices,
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
        var problems = await settings.SaveAsync(request.Values, ct);
        return problems.Count == 0 ? Json(new { ok = true }) : BadRequest(new { ok = false, problems });
    }
}
