using System.Text.RegularExpressions;

namespace HomeNetworkMonitor.Web.Tests;

/// <summary>
/// The live page is the home dashboard's own markup (dashboard.html in the Dashboard RCL) hosted
/// by the site. When the RCL grew the palette picker, the devices tab's controls and the link tab,
/// the site's copy did not, and the shared script stopped on the first element it could not find -
/// the page drew nothing. These tests hold the copy to the original: every element the script
/// looks up, and every script and stylesheet the page loads.
/// </summary>
public class NetworkLiveViewTests
{
    private static readonly string Root = FindRoot();

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "HomeNetworkMonitor.Dashboard", "wwwroot", "dashboard.html")))
                return dir.FullName;
        }
        throw new InvalidOperationException("src/HomeNetworkMonitor.Dashboard/wwwroot/dashboard.html was not found above the test folder.");
    }

    private static string Rcl() => File.ReadAllText(Path.Combine(Root, "src", "HomeNetworkMonitor.Dashboard", "wwwroot", "dashboard.html"));
    private static string Site(params string[] parts) => File.ReadAllText(Path.Combine([Root, "src", "HomeNetworkMonitor.Web", .. parts]));

    private static string View() => Site("Views", "NetworkLive", "Index.cshtml");

    private static HashSet<string> Ids(string html) =>
        [.. Regex.Matches(html, "id=\"([^\"]+)\"").Select(m => m.Groups[1].Value)];

    [Fact]
    public void The_view_has_every_element_the_dashboard_page_has()
    {
        var missing = Ids(Rcl()).Except(Ids(View())).Order().ToList();
        Assert.True(missing.Count == 0, "The site's live view is missing: " + string.Join(", ", missing));
    }

    [Fact]
    public void The_page_and_the_shared_scripts_send_the_antiforgery_header_the_site_reads()
    {
        // Program.cs names the header; a POST that sends another name is refused with a 400. The
        // history button once sent "RequestVerificationToken" and was refused that way.
        Assert.Contains("AddAntiforgery(options => options.HeaderName = SettingsController.CsrfHeader)", Site("Program.cs"));
        var header = HomeNetworkMonitor.Web.Controllers.SettingsController.CsrfHeader;
        Assert.Equal("X-CSRF-TOKEN", header);
        Assert.Contains("<meta name=\"csrf\"", View());
        var page = Site("wwwroot", "js", "network-page.js");
        Assert.Contains($"\"{header}\": document.querySelector('meta[name=\"csrf\"]')", page);
        Assert.DoesNotContain("\"RequestVerificationToken\"", page);
        var alerts = File.ReadAllText(Path.Combine(Root, "src", "HomeNetworkMonitor.Dashboard", "wwwroot", "js", "alerts.js"));
        Assert.Contains($"headers[\"{header}\"] = token", alerts);
    }

    [Fact]
    public void The_view_loads_every_script_and_stylesheet_the_dashboard_page_loads()
    {
        var view = View();
        var assets = Regex.Matches(Rcl(), "(?:src|href)=\"__STATIC__/([^\"?]+)(?:\\?[^\"]*)?\"")
            .Select(m => m.Groups[1].Value)
            // The home service writes _dashboard.js at runtime; the site has its own /js/site-config.js.
            .Where(a => a != "_dashboard.js")
            // The site installs as its own app, scoped to /network: it links /network.webmanifest.
            .Where(a => a != "app.webmanifest")
            .ToList();
        Assert.NotEmpty(assets);
        foreach (var asset in assets)
            Assert.Contains($"/_content/HomeNetworkMonitor.Dashboard/{asset}", view);
        Assert.Contains("rel=\"manifest\" href=\"/network.webmanifest\"", view);
        Assert.DoesNotContain("__STATIC__", view);
        Assert.DoesNotContain("{{", view);
    }

    [Fact]
    public void The_view_offers_every_window_button_the_dashboard_page_offers()
    {
        // The window buttons carry no ids, so the element check above cannot see a missing one.
        static HashSet<string> Buttons(string html) =>
            [.. Regex.Matches(html, "<button data-w=\"([^\"]+)\"").Select(m => m.Groups[1].Value)];
        var missing = Buttons(Rcl()).Except(Buttons(View())).ToList();
        Assert.True(missing.Count == 0, "The site's live view is missing window buttons: " + string.Join(", ", missing));
        Assert.Contains("live", Buttons(View()));
    }

    [Fact]
    public void The_view_carries_no_address()
    {
        var view = View();
        Assert.DoesNotMatch(@"(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?![\d.])", view);
        Assert.DoesNotMatch(@"(?<![0-9A-Fa-f:])[0-9A-Fa-f]{2}(?::[0-9A-Fa-f]{2}){5}(?![0-9A-Fa-f:])", view);
    }

    [Fact]
    public void The_view_has_no_inline_script_the_csp_would_block()
    {
        // The site's CSP is script-src 'self': an inline script would simply not run, and the page
        // would draw nothing. Every script tag loads a file.
        var view = View();
        var tags = Regex.Matches(view, "<script(?<attrs>[^>]*)>(?<body>.*?)</script>", RegexOptions.Singleline);
        Assert.NotEmpty(tags);
        foreach (Match tag in tags)
        {
            Assert.Contains("src=", tag.Groups["attrs"].Value);
            Assert.True(tag.Groups["body"].Value.Trim().Length == 0, "inline script: " + tag.Value[..Math.Min(80, tag.Value.Length)]);
        }
        Assert.DoesNotContain(" onclick=", view);
        Assert.Contains("script-src 'self'", HomeNetworkMonitor.Web.SecurityHeaders.ContentSecurityPolicy);
        Assert.DoesNotContain("unsafe-inline' https", HomeNetworkMonitor.Web.SecurityHeaders.ContentSecurityPolicy);
    }

    [Fact]
    public void The_demo_view_has_every_element_the_dashboard_page_has_and_no_settings_tab()
    {
        var demo = Site("Views", "Demo", "Index.cshtml");
        var missing = Ids(Rcl()).Except(Ids(demo)).Order().ToList();
        Assert.True(missing.Count == 0, "The demo view is missing: " + string.Join(", ", missing));
        Assert.DoesNotContain("data-tab=\"settings\"", demo);
        Assert.Contains("Demo data, not a real network", demo);
        var scripts = Regex.Matches(Rcl(), @"src=""__STATIC__/([^""?]+\.js)(?:\?[^""]*)?""").Select(m => m.Groups[1].Value)
            .Where(a => a is not "_dashboard.js" and not "js/settings.js").ToList();
        foreach (var script in scripts) Assert.Contains($"/_content/HomeNetworkMonitor.Dashboard/{script}", demo);
        Assert.DoesNotMatch(@"(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?![\d.])", demo);
    }
}
