using System.Diagnostics;
using System.Text.RegularExpressions;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// The dashboard's tabs, shared by home, the website and /demo:
///   - js/tabs.js's rules, run as they are through node (skipped where node is not installed):
///     #link still opens the Link tab, now labelled "PTP Link", as do #ptp and #ptp-link; a sub-tab
///     choice is remembered and falls back when it no longer exists;
///   - every page carries the "PTP Link" label on data-tab="link" and loads tabs.js before the
///     scripts that use it;
///   - Health and Settings use the shared rules for their sub-tabs, Settings has a Security tab.
/// </summary>
public partial class TabRulesTests
{
    private static string Root()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "HomeNetworkMonitor.slnx"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("repo root not found");
    }

    private static string Dashboard(params string[] parts) => Path.Combine([Root(), "src", "HomeNetworkMonitor.Dashboard", "wwwroot", .. parts]);

    [Fact]
    public void Tab_rules_hold_when_run_in_node()
    {
        const string script = """
            const t = require(process.argv[2]);
            const out = {
              link: t.fromHash("#link"), ptp: t.fromHash("#ptp"), ptpLink: t.fromHash("#PTP-Link"),
              health: t.fromHash("#health"), empty: t.fromHash(""), settings: t.fromHash("#settings-health"),
              pickWanted: t.pick("internet", "failover", ["machines", "internet", "failover"]),
              pickRemembered: t.pick(null, "failover", ["machines", "internet", "failover"]),
              pickGone: t.pick(null, "gone", ["machines", "internet"]),
              pickNone: t.pick(null, null, []),
            };
            const mem = new Map(), store = { getItem: k => mem.has(k) ? mem.get(k) : null, setItem: (k, v) => mem.set(k, v) };
            out.stored = t.remember("hnm-health-pane", "tailscale", store) && t.recall("hnm-health-pane", store);
            const broken = { getItem() { throw new Error("blocked"); }, setItem() { throw new Error("blocked"); } };
            out.blockedRemember = t.remember("k", "v", broken); out.blockedRecall = t.recall("k", broken);
            console.log(JSON.stringify(out));
            """;
        var file = Path.Combine(Path.GetTempPath(), $"hnm-tabs-{Guid.NewGuid():N}.js");
        File.WriteAllText(file, script);
        string output;
        try
        {
            var start = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            start.ArgumentList.Add(file);
            start.ArgumentList.Add(Dashboard("js", "tabs.js"));
            using var node = Process.Start(start)!;
            output = node.StandardOutput.ReadToEnd();
            var error = node.StandardError.ReadToEnd();
            node.WaitForExit();
            Assert.True(node.ExitCode == 0, error);
        }
        catch (System.ComponentModel.Win32Exception) { return; } // no node on this machine
        finally { File.Delete(file); }

        using var doc = System.Text.Json.JsonDocument.Parse(output);
        var r = doc.RootElement;
        Assert.Equal("link", r.GetProperty("link").GetString());
        Assert.Equal("link", r.GetProperty("ptp").GetString());
        Assert.Equal("link", r.GetProperty("ptpLink").GetString());
        Assert.Equal("health", r.GetProperty("health").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, r.GetProperty("empty").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, r.GetProperty("settings").ValueKind); // the Settings tab's own
        Assert.Equal("internet", r.GetProperty("pickWanted").GetString());
        Assert.Equal("failover", r.GetProperty("pickRemembered").GetString());
        Assert.Equal("machines", r.GetProperty("pickGone").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, r.GetProperty("pickNone").ValueKind);
        Assert.Equal("tailscale", r.GetProperty("stored").GetString());
        Assert.False(r.GetProperty("blockedRemember").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, r.GetProperty("blockedRecall").ValueKind);
    }

    public static TheoryData<string> Pages =>
    [
        Path.Combine("src", "HomeNetworkMonitor.Dashboard", "wwwroot", "dashboard.html"),
        Path.Combine("src", "HomeNetworkMonitor.Web", "Views", "NetworkLive", "Index.cshtml"),
        Path.Combine("src", "HomeNetworkMonitor.Web", "Views", "Demo", "Index.cshtml"),
    ];

    [Theory]
    [MemberData(nameof(Pages))]
    public void Every_page_labels_the_link_tab_PTP_Link_and_loads_the_tab_rules_first(string page)
    {
        var html = File.ReadAllText(Path.Combine(Root(), page));
        Assert.Matches(LinkTab(), html);
        var tabs = html.IndexOf("js/tabs.js", StringComparison.Ordinal);
        Assert.True(tabs > 0, "tabs.js is not loaded");
        foreach (var user in new[] { "js/dashboard.js", "js/health.js", "js/link.js", "js/alerts.js" })
            Assert.True(html.IndexOf(user, StringComparison.Ordinal) > tabs, $"{user} loads before tabs.js");
        var settings = html.IndexOf("js/settings.js", StringComparison.Ordinal);
        Assert.True(settings < 0 || settings > tabs, "settings.js loads before tabs.js");
    }

    [Fact]
    public void Health_and_Settings_show_one_card_at_a_time_and_Settings_has_a_Security_tab()
    {
        var health = File.ReadAllText(Dashboard("js", "health.js"));
        Assert.Contains("HNMTabs.pick", health);
        Assert.Contains("HNMTabs.remember", health);
        foreach (var card in new[] { "Key machines", "Internet", "Failover timeline", "Tailscale" }) Assert.Contains($"\"{card}\"", health);

        // No pages of stacked cards: PTP Link shows one radio, Alerts one card, each remembered.
        var link = File.ReadAllText(Dashboard("js", "link.js"));
        Assert.Contains("HNMTabs.recall(RADIO_KEY)", link);
        Assert.Contains("d.radios.filter(r => r.id === shown)", link);
        var alerts = File.ReadAllText(Dashboard("js", "alerts.js"));
        Assert.Contains("HNMTabs.pick", alerts);
        foreach (var card in new[] { "\"Open\"", "\"Rules\"", "\"History\"" }) Assert.Contains(card, alerts);

        var settings = File.ReadAllText(Dashboard("js", "settings.js"));
        Assert.Contains("key: \"security\", name: \"Security\"", settings);
        Assert.Contains("showSection", settings);
        Assert.DoesNotContain("href=\"#settings-${slug(g.name)}\"", settings); // the old jump links

        var dashboard = File.ReadAllText(Dashboard("js", "dashboard.js"));
        Assert.Contains("HNMTabs.fromHash(location.hash)", dashboard);
    }

    [Fact]
    public void Home_versions_every_script_stylesheet_and_manifest_url_with_its_build()
    {
        // A cached copy of an older file must never run with a newer page: every local script,
        // stylesheet and manifest URL carries ?v=<build>, so each install changes them all.
        var html = HomeNetworkMonitor.Service.DashboardConfig.PatchShell(File.ReadAllText(Dashboard("dashboard.html")), null, null, null, null);
        var version = HomeNetworkMonitor.Service.DashboardConfig.AssetVersion;
        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.DoesNotContain("{{V}}", html);
        var urls = AssetUrl().Matches(html).Select(m => m.Groups["url"].Value).ToList();
        Assert.True(urls.Count >= 15, $"only {urls.Count} asset links found");
        Assert.All(urls, u => Assert.EndsWith($"?v={version}", u));
    }

    [GeneratedRegex("""<(?:script|link)\b[^>]*?(?:src|href)="(?<url>/[^"]+?\.(?:js|css|webmanifest)(?:\?[^"]*)?)"[^>]*>""")]
    private static partial Regex AssetUrl();

    [GeneratedRegex("""<button class="tab" data-tab="link" id="tab-link" hidden>PTP Link</button>""")]
    private static partial Regex LinkTab();
}
