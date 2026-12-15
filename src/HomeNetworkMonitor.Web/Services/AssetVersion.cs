using System.Reflection;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace HomeNetworkMonitor.Web.Services;

/// <summary>
/// The build's version for asset URLs: the commit the site was built from (the "+sha" in its
/// informational version), or the assembly's build id when there is none. Every publish changes it,
/// so a CDN or browser that cached /js/x.js?v=old never serves an old file for a new page.
/// </summary>
public static class AssetVersion
{
    public static string Value { get; } = Compute();

    private static string Compute()
    {
        var info = typeof(AssetVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var plus = info?.IndexOf('+') ?? -1;
        if (plus >= 0 && info!.Length > plus + 1)
        {
            var sha = info[(plus + 1)..];
            return sha.Length > 12 ? sha[..12] : sha;
        }
        return typeof(AssetVersion).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..12];
    }

    /// <summary>The URL with ?v= (or &amp;v=) added when it is one of this site's own scripts,
    /// stylesheets or web app manifests; anything else, unchanged.</summary>
    public static string Append(string url)
    {
        if (string.IsNullOrEmpty(url) || !url.StartsWith('/') || url.StartsWith("//", StringComparison.Ordinal)) return url;
        var path = url.Split('?', '#')[0];
        if (!(path.EndsWith(".js", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".css", StringComparison.OrdinalIgnoreCase)
              || path.EndsWith(".webmanifest", StringComparison.OrdinalIgnoreCase))) return url;
        if (url.Contains("v=", StringComparison.Ordinal)) return url;
        var hash = url.IndexOf('#');
        var (head, tail) = hash >= 0 ? (url[..hash], url[hash..]) : (url, "");
        return $"{head}{(head.Contains('?') ? '&' : '?')}v={Value}{tail}";
    }
}

/// <summary>Adds the build's version to every local &lt;script src&gt; and &lt;link href&gt;
/// (scripts, stylesheets, the manifest) in every view, so no page can be missed.</summary>
[HtmlTargetElement("script", Attributes = "src")]
[HtmlTargetElement("link", Attributes = "href", TagStructure = TagStructure.WithoutEndTag)]
public sealed class AssetVersionTagHelper : TagHelper
{
    public override int Order => int.MaxValue; // after any other tag helper has set the URL

    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        var name = output.TagName == "script" ? "src" : "href";
        if (!output.Attributes.TryGetAttribute(name, out var attribute) || attribute.Value is null) return;
        var url = attribute.Value switch
        {
            string s => s,
            Microsoft.AspNetCore.Html.IHtmlContent html => Render(html),
            var other => other.ToString() ?? "",
        };
        var versioned = AssetVersion.Append(System.Net.WebUtility.HtmlDecode(url));
        if (versioned != System.Net.WebUtility.HtmlDecode(url)) output.Attributes.SetAttribute(name, versioned);
    }

    private static string Render(Microsoft.AspNetCore.Html.IHtmlContent html)
    {
        using var writer = new StringWriter();
        html.WriteTo(writer, System.Text.Encodings.Web.HtmlEncoder.Default);
        return writer.ToString();
    }
}
