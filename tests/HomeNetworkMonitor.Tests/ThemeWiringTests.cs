using System.Text.RegularExpressions;
using HomeNetworkMonitor.Service;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// The theme plumbing around the colours: the shell carries the host's default before any
/// stylesheet (no flash), a bad setting cannot reach the page, and the three lists of themes -
/// the settings page's, themes.css's and the boot script's - are the same list.
/// </summary>
public partial class ThemeWiringTests
{
    private static string Wwwroot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "HomeNetworkMonitor.Dashboard", "wwwroot");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("wwwroot not found");
    }

    private static string Shell() => File.ReadAllText(Path.Combine(Wwwroot(), "dashboard.html"));

    [Fact]
    public void The_shell_gets_the_hosts_default_and_every_placeholder_is_filled()
    {
        var html = DashboardConfig.PatchShell(Shell(), "Home & Shop", "auto", "midnight", "paper");

        Assert.Contains("""<meta name="hnm-theme" content="auto" data-auto-dark="midnight" data-auto-light="paper">""", html);
        Assert.Contains("Home &amp; Shop", html);
        Assert.DoesNotContain("{{", html);
        Assert.DoesNotContain("__STATIC__", html);
    }

    [Theory]
    [InlineData("\"><script>alert(1)</script>", "daylight", "default", "default", "daylight")] // junk theme -> safe default
    [InlineData("paper", "paper", "midnight", "paper", "default")]                              // light theme for dark slot -> refused
    public void A_theme_setting_that_is_not_a_known_theme_never_reaches_the_page(
        string theme, string dark, string light, string expectedTheme, string expectedLight)
    {
        var html = DashboardConfig.PatchShell(Shell(), null, theme, dark, light);
        var meta = MetaTag().Match(html);
        Assert.True(meta.Success);
        Assert.Equal(expectedTheme, meta.Groups["theme"].Value);
        Assert.Equal(expectedLight == "default" ? "daylight" : expectedLight, meta.Groups["light"].Value);
        Assert.DoesNotContain("<script>alert", html);
    }

    [GeneratedRegex("""<meta name="hnm-theme" content="(?<theme>[^"]*)" data-auto-dark="(?<dark>[^"]*)" data-auto-light="(?<light>[^"]*)">""")]
    private static partial Regex MetaTag();

    [Fact]
    public void The_boot_script_runs_before_any_stylesheet_so_the_first_paint_is_themed()
    {
        var html = Shell();
        var meta = html.IndexOf("name=\"hnm-theme\"", StringComparison.Ordinal);
        var boot = html.IndexOf("js/theme-boot.js", StringComparison.Ordinal);
        var themes = html.IndexOf("css/themes.css", StringComparison.Ordinal);
        var dashboard = html.IndexOf("css/dashboard.css", StringComparison.Ordinal);
        Assert.True(meta >= 0 && boot > meta && themes > boot && dashboard > themes,
            "expected: the theme meta, then theme-boot.js, then themes.css, then dashboard.css");
        // A plain blocking script: async or defer would let the page paint first.
        var tag = Regex.Match(html, """<script[^>]*theme-boot\.js[^>]*>""").Value;
        Assert.DoesNotContain("async", tag);
        Assert.DoesNotContain("defer", tag);
        Assert.True(boot < html.IndexOf("<body", StringComparison.Ordinal));
    }

    [Fact]
    public void The_settings_the_css_and_the_boot_script_list_the_same_themes()
    {
        var boot = File.ReadAllText(Path.Combine(Wwwroot(), "js", "theme-boot.js"));
        var listed = Regex.Matches(boot, """\["(?<id>[a-z-]+)", "[^"]+", "(?<kind>dark|light)"\]""")
            .ToDictionary(m => m.Groups["id"].Value, m => m.Groups["kind"].Value);

        Assert.Equal(ThemeContrastTests.ThemeIds.Order(), listed.Keys.Order());
        Assert.Equal(SettingsStore.DarkThemes.Order(), listed.Where(t => t.Value == "dark").Select(t => t.Key).Order());
        Assert.Equal(SettingsStore.LightThemes.Order(), listed.Where(t => t.Value == "light").Select(t => t.Key).Order());
        Assert.Equal(ThemeContrastTests.ThemeIds.Order(), ThemeContrastTests.Themes().Keys.Order());

        // Light and dark mean what they say: a light theme's background is lighter than its text.
        foreach (var (id, vars) in ThemeContrastTests.Themes())
        {
            var isLight = ThemeContrastTests.Luminance(vars["bg"]) > ThemeContrastTests.Luminance(vars["txt"]);
            Assert.True(isLight == (listed[id] == "light"), $"{id} is listed as {listed[id]}");
        }
    }

    [Fact]
    public void The_panels_below_the_map_sit_in_three_tabs_and_the_choice_is_remembered()
    {
        // Devices: Top talkers, New & returning. Destinations: Companies, Countries, Top remote
        // hosts. Services: Services. Devices shows first; the others start hidden.
        var html = File.ReadAllText(Path.Combine(Wwwroot(), "dashboard.html"));
        string Pane(string name)
        {
            var m = Regex.Match(html, $"<section class=\"grid\" id=\"pane-{name}\"[^>]*>(.*?)</section>", RegexOptions.Singleline);
            Assert.True(m.Success, $"no pane {name}");
            return m.Value;
        }
        string[] Panels(string pane) => [.. Regex.Matches(pane, "<div class=\"panel\" id=\"(panel-[a-z]+)\"").Select(m => m.Groups[1].Value)];

        Assert.Equal(["panel-devices", "panel-new"], Panels(Pane("devices")));
        Assert.Equal(["panel-orgs", "panel-countries", "panel-remotes"], Panels(Pane("destinations")));
        Assert.Equal(["panel-services"], Panels(Pane("services")));
        Assert.DoesNotContain(" hidden", Pane("devices")[..Pane("devices").IndexOf('>')]);
        Assert.Contains(" hidden", Pane("destinations")[..Pane("destinations").IndexOf('>')]);
        foreach (var name in new[] { "devices", "destinations", "services" })
            Assert.Contains($"id=\"pane-tab-{name}\"", html);

        // A hidden grid must stay hidden: display:grid would override the attribute.
        Assert.Contains(".grid[hidden]{display:none}", File.ReadAllText(Path.Combine(Wwwroot(), "css", "dashboard.css")));
        // Remembered per browser, and storage that throws cannot break the page.
        var js = File.ReadAllText(Path.Combine(Wwwroot(), "js", "dashboard.js"));
        Assert.Matches(@"try \{ localStorage\.setItem\(""hnm-pane""", js);
        Assert.Matches(@"try \{ return localStorage\.getItem\(""hnm-pane""\)", js);
    }

    [Fact]
    public void The_front_end_writes_no_inline_event_handlers()
    {
        // The pages' CSP is script-src 'self': an inline onerror/onclick never runs. A flag with an
        // inline fallback showed a broken image in every Top remote hosts row instead of its code.
        var root = Wwwroot();
        var files = new[] { "dashboard.html", "map.js" }.Select(f => Path.Combine(root, f))
            .Concat(Directory.GetFiles(Path.Combine(root, "js"), "*.js"));
        var inline = new Regex(@"\son(error|load|click|change|input|submit|mouse\w+|key\w+)\s*=", RegexOptions.IgnoreCase);
        foreach (var file in files)
            Assert.False(inline.IsMatch(File.ReadAllText(file)), $"{Path.GetFileName(file)} has an inline event handler");
    }

    [Fact]
    public void The_theme_settings_offer_exactly_the_themes()
    {
        var theme = SettingsStore.Find(SettingsStore.ThemeKey)!;
        Assert.Equal(["auto", .. ThemeContrastTests.ThemeIds.Order()], [theme.Choices![0], .. theme.Choices.Skip(1).Order()]);
        Assert.Equal(SettingsStore.DarkThemes, SettingsStore.Find(SettingsStore.ThemeAutoDarkKey)!.Choices);
        Assert.Equal(SettingsStore.LightThemes, SettingsStore.Find(SettingsStore.ThemeAutoLightKey)!.Choices);
    }
}
