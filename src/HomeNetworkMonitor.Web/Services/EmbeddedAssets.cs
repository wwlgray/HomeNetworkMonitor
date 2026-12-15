using System.Collections.Frozen;
using System.Security.Cryptography;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>
/// Files the site's pages cannot work without, served from copies embedded in this assembly at
/// the URLs the pages and the manifest already link:
///   - the icons: /favicon.ico and /_content/HomeNetworkMonitor.Dashboard/icons/*;
///   - the site's own scripts and styles: /js/* and /css/*.
/// On the shared host, files new to a publish could come out unreadable by the site's account and
/// answer 404 with an empty body - first every new icon, then the demo's two scripts, which left
/// /demo with an empty map. These never touch the file system, so file permissions cannot take them
/// away. Runs before the static files, for these paths only - every other file is served as before.
/// Icons get a long cache; scripts and styles are revalidated on every load (no-cache), so a new
/// release reaches the browser at once. Both carry an ETag and answer 304 when it matches.
/// </summary>
public static class EmbeddedAssets
{
    public const string IconPrefix = "/_content/HomeNetworkMonitor.Dashboard/icons/";
    public const string IconCacheControl = "public, max-age=2592000"; // 30 days
    public const string CodeCacheControl = "no-cache";

    /// <summary>One embedded file, ready to send.</summary>
    public sealed record Asset(byte[] Bytes, string ContentType, string ETag, string CacheControl);

    private static readonly FrozenDictionary<string, Asset> ByPath = Load();

    /// <summary>Every URL path served from an embedded copy.</summary>
    public static IReadOnlyCollection<string> Paths => ByPath.Keys;

    /// <summary>
    /// Answers the request when it is a GET or HEAD for one of the embedded files, and says so;
    /// otherwise leaves it alone for the rest of the pipeline.
    /// </summary>
    public static async Task<bool> TryServeAsync(HttpContext context)
    {
        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method)) return false;
        if (request.Path.Value is not { } path || !ByPath.TryGetValue(path, out var asset)) return false;

        var response = context.Response;
        response.Headers.CacheControl = asset.CacheControl;
        response.Headers.ETag = asset.ETag;
        if (request.Headers.IfNoneMatch.Any(v => v is not null && (v == "*" || v.Split(',').Any(t => t.Trim() == asset.ETag))))
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return true;
        }
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = asset.ContentType;
        response.ContentLength = asset.Bytes.Length;
        if (!HttpMethods.IsHead(request.Method)) await response.Body.WriteAsync(asset.Bytes, context.RequestAborted);
        return true;
    }

    // The resources are named in the csproj: "icons/<file>" for the Dashboard's icons,
    // "favicon.ico" for the site's own, and "site/<path under wwwroot>" for its scripts and styles.
    private static FrozenDictionary<string, Asset> Load()
    {
        var assembly = typeof(EmbeddedAssets).Assembly;
        var assets = new Dictionary<string, Asset>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in assembly.GetManifestResourceNames())
        {
            string path, cache;
            if (name.StartsWith("icons/", StringComparison.Ordinal)) (path, cache) = (IconPrefix + name["icons/".Length..], IconCacheControl);
            else if (name == "favicon.ico") (path, cache) = ("/favicon.ico", IconCacheControl);
            else if (name.StartsWith("site/", StringComparison.Ordinal)) (path, cache) = ("/" + name["site/".Length..], CodeCacheControl);
            else continue;
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            var bytes = copy.ToArray();
            var etag = "\"" + Convert.ToHexStringLower(SHA256.HashData(bytes))[..20] + "\"";
            assets[path] = new Asset(bytes, ContentTypeOf(name), etag, cache);
        }
        return assets.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static string ContentTypeOf(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".svg" => "image/svg+xml",
        ".ico" => "image/x-icon",
        ".js" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        _ => "application/octet-stream",
    };
}
