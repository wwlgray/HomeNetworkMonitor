using System.Text.Json;
using HomeNetworkMonitor.Core;
using HomeNetworkMonitor.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace HomeNetworkMonitor.Web.Controllers;

/// <summary>
/// The public live demo at /demo: the real dashboard page and scripts, pointed at these endpoints
/// instead of /network's, which answer the same shapes from <see cref="DemoNetwork"/> - an invented
/// network made up from the clock. No sign-in, and no database: this controller does not take the
/// DbContext, so it cannot read or write one, and it can never show real data. Rate-limited like the
/// other public endpoints. Read-only: the alert rules cannot be changed and there is no Settings tab.
/// </summary>
[AllowAnonymous]
[Route("demo")]
[EnableRateLimiting(RateLimitPolicy)]
public sealed class DemoController(DemoNetwork demo, TimeProvider clock) : Controller
{
    public const string RateLimitPolicy = "demo";

    private DateTimeOffset Now => clock.GetUtcNow();

    [HttpGet("")]
    public IActionResult Index()
    {
        Response.Headers.CacheControl = "no-cache";
        return View();
    }

    [HttpGet("api/stats")]
    public IActionResult Stats(string? window) => Fresh(new JsonResult(demo.Stats(window, Now),
        new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));

    [HttpGet("api/link")]
    public IActionResult Link(string? window) => Fresh(Json(demo.Link(window, Now)));

    [HttpGet("api/device")]
    public IActionResult Device(string? key)
    {
        if (!DeviceDetailLimits.IsDeviceKey(key)) return BadRequest();
        if (demo.Device(key, Now) is not { } detail) return Fresh(Json(new { pending = true, device_key = key }));
        var node = System.Text.Json.Nodes.JsonNode.Parse(PushPayloadJson.Write(detail))!.AsObject();
        node["received_at"] = Now.UtcDateTime.ToString("O");
        return Fresh(Content(node.ToJsonString(), "application/json"));
    }

    [HttpGet("api/checks")]
    public IActionResult Checks()
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(PushPayloadJson.Write(demo.Checks(Now)))!.AsObject();
        node["received_at"] = Now.UtcDateTime.ToString("O");
        return Fresh(Content(node.ToJsonString(), "application/json"));
    }

    [HttpGet("api/alerts")]
    public IActionResult Alerts() => Fresh(Json(demo.Alerts(Now)));

    /// <summary>The demo's rules are read-only.</summary>
    [HttpPost("api/alerts/rules")]
    public IActionResult AlertRule() => StatusCode(StatusCodes.Status403Forbidden, new { error = "The demo's alert rules are read-only." });

    [HttpGet("api/status")]
    public IActionResult Status() => Fresh(Content(JsonSerializer.Serialize(demo.Status(Now), PushPayloadJson.Options), "application/json"));

    /// <summary>The eye button: one invented address per click, from the documentation ranges.</summary>
    [HttpGet("reveal")]
    public IActionResult Reveal(string? kind, string? device)
    {
        if (kind is not ("ip" or "mac") || string.IsNullOrWhiteSpace(device)) return BadRequest();
        return demo.Reveal(kind, device.Trim().ToLowerInvariant()) is { } value
            ? Fresh(Json(new { kind, device, value }))
            : NotFound();
    }

    private T Fresh<T>(T result)
    {
        Response.Headers.CacheControl = "no-store";
        return result;
    }
}
