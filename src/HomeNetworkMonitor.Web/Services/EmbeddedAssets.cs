using System.Collections.Frozen;
using System.Security.Cryptography;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>
/// Files the site's pages cannot work without, served from copies embedded in this assembly at
/// the URLs the pages and the manifest already link:
///   - every file of the Dashboard library: /_content/HomeNetworkMonitor.Dashboard/* (its
///     scripts, styles, map.js, vendor, flags and icons), and /favicon.ico;
///   - the site's own scripts and styles: /js/* and /css/*.
/// On the shared host, files new to a publish could come out unreadable by the site's account and
/// answer 404 with an empty body - first every new icon, then the demo's two scripts, which left
/// /demo with an empty map, then the library's new js/tabs.js. These never touch the file system,
/// so file permissions cannot take them away. Runs before the static files, for these paths only -
/// every other file is served as before. Icons get a long cache; everything else is revalidated on
/// every load (no-cache), so a new release reaches the browser at once. All carry an ETag and
/// answer 304 when it matches.
/// </summary>
public static class EmbeddedAssets
{
    public const string LibraryPrefix = "/_content/HomeNetworkMonitor.Dashboard/";
    public const string IconPrefix = LibraryPrefix + "icons/";
    public const string IconCacheControl = "public, max-age=2592000"; // 30 days
    public const string CodeCacheControl = "no-cache";

    /// <summary>One embedded file, ready to send.</summary>
    public sealed record Asset(byte[] Bytes, string ContentType, string ETag, string CacheControl);

    // Before ByPath: static fields start in the order they are written, and Load needs it.
    private static readonly Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider Types = new();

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

    // The resources are named in the csproj: "dash/<path>" for the Dashboard library's files,
    // "favicon.ico" for the site's own, and "site/<path under wwwroot>" for its scripts and styles.
    // A file of a type the static files would not serve either (no known extension) is left out.
    private static FrozenDictionary<string, Asset> Load()
    {
        var assembly = typeof(EmbeddedAssets).Assembly;
        var assets = new Dictionary<string, Asset>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in assembly.GetManifestResourceNames())
        {
            string path, cache;
            if (name.StartsWith("dash/", StringComparison.Ordinal))
            {
                path = LibraryPrefix + name["dash/".Length..];
                cache = path.StartsWith(IconPrefix, StringComparison.OrdinalIgnoreCase) ? IconCacheControl : CodeCacheControl;
            }
            else if (name == "favicon.ico") (path, cache) = ("/favicon.ico", IconCacheControl);
            else if (name.StartsWith("site/", StringComparison.Ordinal)) (path, cache) = ("/" + name["site/".Length..], CodeCacheControl);
            else continue;
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            var bytes = copy.ToArray();
            var etag = "\"" + Convert.ToHexStringLower(SHA256.HashData(bytes))[..20] + "\"";
            if (ContentTypeOf(name) is not { } type) continue;
            assets[path] = new Asset(bytes, type, etag, cache);
        }
        return assets.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The type the static files would send (text types with charset=utf-8), the web app
    /// manifest's own type, or null for a file they would not serve.</summary>
    private static string? ContentTypeOf(string name)
    {
        var extension = Path.GetExtension(name).ToLowerInvariant();
        if (extension == ".webmanifest") return "application/manifest+json";
        if (!Types.TryGetContentType(name, out var type)) return null;
        return type.StartsWith("text/", StringComparison.Ordinal) || type == "application/json" ? type + "; charset=utf-8" : type;
    }}
