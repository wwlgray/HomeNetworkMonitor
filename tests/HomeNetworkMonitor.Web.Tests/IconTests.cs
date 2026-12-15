using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using HomeNetworkMonitor.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace HomeNetworkMonitor.Web.Tests;

/// <summary>
/// The icons. The live site once served 404s for every PNG icon: the repo ignored *.png, so the
/// icons never reached a clean checkout, and the site is published from one. One test fetches every
/// icon the pages and the manifest link (and /favicon.ico) from the app; the other fails when any file
/// in a wwwroot folder is ignored by git, which is the cause, whatever the file.
/// </summary>
public sealed partial class IconTests : IDisposable
{
    private const string Password = "correct horse battery";
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "hnm-icon-test-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (var o in _owned) o.Dispose();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task Every_icon_the_pages_and_the_manifest_link_is_served_and_so_is_favicon_ico()
    {
        var site = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("Site:DataDirectory", _dataDir);
            b.UseSetting("Site:RequireHttps", "false");
            b.UseSetting("Site:SetupToken", "tok-123456789");
            b.UseStaticWebAssets();
        });
        _owned.Add(site);
        var client = site.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

        var pages = new Dictionary<string, string>
        {
            ["/"] = await client.GetStringAsync("/"),
            ["/login"] = await client.GetStringAsync("/login"),
            ["/setup"] = await client.GetStringAsync("/setup"),
            ["/demo"] = await client.GetStringAsync("/demo"),
        };
        using (var scope = site.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AdminAccounts>().SetAsync("owner", Password);
        var login = await client.GetStringAsync("/login");
        var token = Regex.Match(login, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
        await client.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["__RequestVerificationToken"] = token, ["userName"] = "owner", ["password"] = Password }));
        pages["/network"] = await client.GetStringAsync("/network");

        var links = new HashSet<string> { "/favicon.ico" };
        foreach (var (page, html) in pages)
        {
            var icons = IconLink().Matches(html).Select(m => m.Groups["href"].Value).ToList();
            Assert.True(icons.Count >= 2, $"{page} links {icons.Count} icon(s)");
            Assert.Contains(icons, h => h.EndsWith(".svg", StringComparison.Ordinal));
            links.UnionWith(icons);
            foreach (Match manifest in ManifestLink().Matches(html))
            {
                var json = await client.GetStringAsync(manifest.Groups["href"].Value);
                using var doc = JsonDocument.Parse(json);
                foreach (var icon in doc.RootElement.GetProperty("icons").EnumerateArray())
                    links.Add(icon.GetProperty("src").GetString()!);
            }
        }

        foreach (var href in links)
        {
            var response = await client.GetAsync(href);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{href} answered {(int)response.StatusCode}");
            Assert.True((await response.Content.ReadAsByteArrayAsync()).Length > 100, $"{href} is empty");
        }
        Assert.Contains("/_content/HomeNetworkMonitor.Dashboard/icons/hnm-512.png", links); // from the manifest
        var ico = await client.GetAsync("/favicon.ico");
        Assert.Equal("image/x-icon", ico.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Every_linked_icon_is_served_from_the_embedded_copy_when_the_wwwroot_files_are_missing()
    {
        // An empty web root and no static web assets: no icon file exists to serve, as when the
        // host's account cannot read them. Every icon a page or the manifest links must still come back.
        var emptyRoot = Path.Combine(_dataDir, "empty-wwwroot");
        Directory.CreateDirectory(emptyRoot);
        var site = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("Site:DataDirectory", _dataDir);
            b.UseSetting("Site:RequireHttps", "false");
            b.UseSetting("Site:SetupToken", "tok-123456789");
            b.UseWebRoot(emptyRoot);
        });
        _owned.Add(site);
        var env = site.Services.GetRequiredService<IWebHostEnvironment>();
        Assert.Equal(Path.GetFullPath(emptyRoot), Path.GetFullPath(env.WebRootPath));
        Assert.False(env.WebRootFileProvider.GetFileInfo("favicon.ico").Exists);
        var client = site.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

        var links = new HashSet<string> { "/favicon.ico" };
        foreach (var page in new[] { "/", "/login", "/setup", "/demo" })
            links.UnionWith(IconLink().Matches(await client.GetStringAsync(page)).Select(m => m.Groups["href"].Value));
        // The manifest is a plain static file, missing here too: its icon list is read from the source.
        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "HomeNetworkMonitor.slnx"))) root = Path.GetDirectoryName(root);
        using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(root!, "src", "HomeNetworkMonitor.Web", "wwwroot", "network.webmanifest"))))
            foreach (var icon in doc.RootElement.GetProperty("icons").EnumerateArray())
                links.Add(icon.GetProperty("src").GetString()!);
        Assert.Contains("/_content/HomeNetworkMonitor.Dashboard/icons/hnm-apple-180.png", links);
        Assert.Contains("/_content/HomeNetworkMonitor.Dashboard/icons/hnm-maskable-512.png", links);

        foreach (var href in links)
        {
            Assert.Contains(href, EmbeddedAssets.Paths);
            var response = await client.GetAsync(href);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{href} answered {(int)response.StatusCode}");
            var body = await response.Content.ReadAsByteArrayAsync();
            Assert.True(body.Length > 100, $"{href} is empty");
            var expected = href.EndsWith(".png", StringComparison.Ordinal) ? "image/png"
                : href.EndsWith(".svg", StringComparison.Ordinal) ? "image/svg+xml" : "image/x-icon";
            Assert.Equal(expected, response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(TimeSpan.FromDays(30), response.Headers.CacheControl?.MaxAge);
            Assert.True(response.Headers.CacheControl?.Public);
            var etag = response.Headers.ETag;
            Assert.NotNull(etag);

            // The ETag: the same request with it answers 304 and no body.
            using var again = new HttpRequestMessage(HttpMethod.Get, href);
            again.Headers.IfNoneMatch.Add(etag);
            var cached = await client.SendAsync(again);
            Assert.Equal(HttpStatusCode.NotModified, cached.StatusCode);
            Assert.Empty(await cached.Content.ReadAsByteArrayAsync());
        }

        // The embedded copies are the files in the repo, byte for byte.
        var png = await client.GetByteArrayAsync("/_content/HomeNetworkMonitor.Dashboard/icons/hnm-32.png");
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(root!, "src", "HomeNetworkMonitor.Dashboard", "wwwroot", "icons", "hnm-32.png")), png);
        // Only the icons: any other path still goes to the static files (missing here, so 404).
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/network.webmanifest")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/_content/HomeNetworkMonitor.Dashboard/icons/nope.png")).StatusCode);
    }

    [Fact]
    public async Task Every_site_script_and_style_the_pages_link_is_served_from_the_embedded_copy_when_the_wwwroot_files_are_missing()
    {
        // The live /demo once lost its two scripts this way: new to that publish, unreadable on the
        // host, so /js/demo-config.js and /js/demo-page.js answered an empty 404 and the map never started.
        var emptyRoot = Path.Combine(_dataDir, "empty-wwwroot");
        Directory.CreateDirectory(emptyRoot);
        var site = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Testing");
            b.UseSetting("Site:DataDirectory", _dataDir);
            b.UseSetting("Site:RequireHttps", "false");
            b.UseSetting("Site:SetupToken", "tok-123456789");
            b.UseWebRoot(emptyRoot);
        });
        _owned.Add(site);
        var client = site.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });

        var pages = new List<string>();
        foreach (var page in new[] { "/", "/login", "/setup", "/demo" }) pages.Add(await client.GetStringAsync(page));
        using (var scope = site.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AdminAccounts>().SetAsync("owner", Password);
        var login = await client.GetStringAsync("/login");
        var token = Regex.Match(login, "name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"").Groups[1].Value;
        await client.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["__RequestVerificationToken"] = token, ["userName"] = "owner", ["password"] = Password }));
        pages.Add(await client.GetStringAsync("/network"));

        // Every script and stylesheet the pages link: the site's own (/js/, /css/) and the Dashboard
        // library's (/_content/HomeNetworkMonitor.Dashboard/...), all from embedded copies. The live
        // site lost js/tabs.js this way: new to the library, unreadable on the host.
        var links = pages.SelectMany(html => SiteAssetLink().Matches(html).Select(m => m.Groups["href"].Value.Split('?')[0]))
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("/js/demo-config.js", links);
        Assert.Contains("/js/demo-page.js", links);
        Assert.Contains("/css/site.css", links);
        Assert.Contains("/_content/HomeNetworkMonitor.Dashboard/js/tabs.js", links);
        Assert.Contains("/_content/HomeNetworkMonitor.Dashboard/map.js", links);
        Assert.Contains("/_content/HomeNetworkMonitor.Dashboard/vendor/d3.min.js", links);
        Assert.Contains("/_content/HomeNetworkMonitor.Dashboard/css/dashboard.css", links);

        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "HomeNetworkMonitor.slnx"))) root = Path.GetDirectoryName(root);
        foreach (var href in links)
        {
            Assert.Contains(href, EmbeddedAssets.Paths);
            var response = await client.GetAsync(href);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{href} answered {(int)response.StatusCode}");
            Assert.Equal(href.EndsWith(".js", StringComparison.Ordinal) ? "text/javascript" : "text/css", response.Content.Headers.ContentType?.MediaType);
            Assert.True(response.Headers.CacheControl?.NoCache, $"{href} should be revalidated on every load");
            var file = href.StartsWith(EmbeddedAssets.LibraryPrefix, StringComparison.Ordinal)
                ? Path.Combine(root!, "src", "HomeNetworkMonitor.Dashboard", "wwwroot", href[EmbeddedAssets.LibraryPrefix.Length..].Replace('/', Path.DirectorySeparatorChar))
                : Path.Combine(root!, "src", "HomeNetworkMonitor.Web", "wwwroot", href.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
            Assert.Equal(await File.ReadAllBytesAsync(file), await response.Content.ReadAsByteArrayAsync());

            using var again = new HttpRequestMessage(HttpMethod.Get, href);
            again.Headers.IfNoneMatch.Add(response.Headers.ETag!);
            Assert.Equal(HttpStatusCode.NotModified, (await client.SendAsync(again)).StatusCode);
        }

        // Every file in the site's js and css folders is embedded, so a new one is covered too.
        foreach (var folder in new[] { "js", "css" })
            foreach (var file in Directory.EnumerateFiles(Path.Combine(root!, "src", "HomeNetworkMonitor.Web", "wwwroot", folder), "*", SearchOption.AllDirectories))
                Assert.Contains("/" + Path.GetRelativePath(Path.Combine(root!, "src", "HomeNetworkMonitor.Web", "wwwroot"), file).Replace('\\', '/'), EmbeddedAssets.Paths);
        // And every file of the Dashboard library the static files would serve (map.js fetches the
        // vendor map data; the flags are image URLs), so a new one is covered without a new line here.
        var library = Path.Combine(root!, "src", "HomeNetworkMonitor.Dashboard", "wwwroot");
        foreach (var file in Directory.EnumerateFiles(library, "*.*", SearchOption.AllDirectories).Where(f => Path.GetExtension(f).Length > 0))
            Assert.Contains(EmbeddedAssets.LibraryPrefix + Path.GetRelativePath(library, file).Replace('\\', '/'), EmbeddedAssets.Paths);
        // Every local script, stylesheet and manifest URL on every page carries the build, so a CDN
        // or browser cache never serves an older file with a newer page.
        var versioned = pages.SelectMany(html => VersionableLink().Matches(html).Select(m => m.Groups["url"].Value)).ToList();
        Assert.True(versioned.Count >= 20, $"only {versioned.Count} asset links found");
        Assert.All(versioned, u => Assert.Contains($"v={AssetVersion.Value}", u));
        // A missing asset is never cacheable (a CDN once kept a 404 for a script).
        var missing = await client.GetAsync("/_content/HomeNetworkMonitor.Dashboard/js/nope.js?v=x");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.True(missing.Headers.CacheControl?.NoStore, "a 404 for an asset must be no-store");

        var map = await client.GetAsync("/_content/HomeNetworkMonitor.Dashboard/vendor/countries-110m.json");
        Assert.Equal(HttpStatusCode.OK, map.StatusCode);
        Assert.Equal("application/json", map.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/_content/HomeNetworkMonitor.Dashboard/js/nope.js")).StatusCode);
    }

    [Fact]
    public void No_file_the_sites_serve_is_ignored_by_git()
    {
        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "HomeNetworkMonitor.slnx"))) root = Path.GetDirectoryName(root);
        Assert.NotNull(root);
        string ignored;
        try
        {
            var git = Process.Start(new ProcessStartInfo("git", "ls-files --others --ignored --exclude-standard -- src/HomeNetworkMonitor.Dashboard/wwwroot src/HomeNetworkMonitor.Web/wwwroot")
            {
                WorkingDirectory = root, RedirectStandardOutput = true, UseShellExecute = false,
            })!;
            ignored = git.StandardOutput.ReadToEnd();
            git.WaitForExit();
            if (git.ExitCode != 0) return; // not a git checkout (a source archive): nothing to compare
        }
        catch (System.ComponentModel.Win32Exception) { return; } // no git on this machine
        Assert.True(ignored.Trim().Length == 0, "Ignored by git, so a clean checkout (and the published site) lacks them:\n" + ignored);
    }

    [GeneratedRegex("<link rel=\"(?:icon|apple-touch-icon)\"[^>]*href=\"(?<href>[^\"]+)\"")]
    private static partial Regex IconLink();

    [GeneratedRegex("<link rel=\"manifest\" href=\"(?<href>[^\"]+)\"")]
    private static partial Regex ManifestLink();

    [GeneratedRegex("(?:src|href)=\"(?<href>/(?:js/|css/|_content/HomeNetworkMonitor\\.Dashboard/)[^\"]+\\.(?:js|css)(?:\\?[^\"]*)?)\"")]
    private static partial Regex SiteAssetLink();

    [GeneratedRegex("""<(?:script|link)\b[^>]*?(?:src|href)="(?<url>/[^"/][^"]*?\.(?:js|css|webmanifest)(?:\?[^"]*)?)"[^>]*>""")]
    private static partial Regex VersionableLink();
}
