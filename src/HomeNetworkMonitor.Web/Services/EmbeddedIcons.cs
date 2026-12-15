using System.Collections.Frozen;
using System.Security.Cryptography;
using Microsoft.Net.Http.Headers;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>
/// The site's own icons, served from copies embedded in this assembly at the URLs the pages and
/// the manifest already link: /favicon.ico and /_content/HomeNetworkMonitor.Dashboard/icons/*.
/// On the shared host, files new to a publish could come out unreadable by the site's account,
/// and every new icon answered 404; these never touch the file system, so file permissions
/// cannot take them away. Runs before the static files, for these paths only - every other file
/// is served as before. Long cache with an ETag: a changed icon gets a new ETag.
/// </summary>
public static class EmbeddedIcons
{
    public const string IconPrefix = "/_content/HomeNetworkMonitor.Dashboard/icons/";
    public const string CacheControl = "public, max-age=2592000"; // 30 days

    /// <summary>One embedded icon, ready to send.</summary>
    public sealed record Icon(byte[] Bytes, string ContentType, string ETag);

    private static readonly FrozenDictionary<string, Icon> ByPath = Load();

    /// <summary>Every URL path served from an embedded copy.</summary>
    public static IReadOnlyCollection<string> Paths => ByPath.Keys;

    /// <summary>
    /// Answers the request when it is a GET or HEAD for one of the icons, and says so; otherwise
    /// leaves it alone for the rest of the pipeline.
    /// </summary>
    public static async Task<bool> TryServeAsync(HttpContext context)
    {
        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)) return false;
        if (request.Path.Value is not { } path || !ByPath.TryGetValue(path, out var icon)) return false;

        var response = context.Response;
        response.Headers.CacheControl = CacheControl;
        response.Headers.ETag = icon.ETag;
        if (request.Headers.IfNoneMatch.Any(v => v is not null && (v == "*" || v.Split(',').Any(t => t.Trim() == icon.ETag))))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return true;
        }
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = icon.ContentType;
        response.ContentLength = icon.Bytes.Length;
        if (!HttpMethods.IsHead(request.Method)) await response.Body.WriteAsync(icon.Bytes, context.RequestAborted);
        return true;
    }

    // The resources are named in the csproj: "icons/<file>" for the Dashboard's icons and
    // "favicon.ico" for the site's own.
    private static FrozenDictionary<string, Icon> Load()
    {
        var assembly = typeof(EmbeddedIcons).Assembly;
        var icons = new Dictionary<string, Icon>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in assembly.GetManifestResourceNames())
        {
            string path;
            if (name.StartsWith("icons/", StringComparison.Ordinal)) path = IconPrefix + name["icons/".Length..];
            else if (name == "favicon.ico") path = "/favicon.ico";
            else continue;
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            var bytes = copy.ToArray();
            var etag = "\"" + Convert.ToHexStringLower(SHA256.HashData(bytes))[..20] + "\"";
            icons[path] = new Icon(bytes, ContentTypeOf(name), etag);
        }
        return icons.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static string ContentTypeOf(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".svg" => "image/svg+xml",
        ".ico" => "image/x-icon",
        _ => "application/octet-stream",
    };
}
