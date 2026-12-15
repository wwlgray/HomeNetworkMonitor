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
}
