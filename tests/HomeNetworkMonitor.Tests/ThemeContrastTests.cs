using System.Globalization;
using System.Text.RegularExpressions;

namespace HomeNetworkMonitor.Tests;

/// <summary>
/// Every theme in the dashboard's themes.css, checked against WCAG 2.x AA: 4.5:1 for body text,
/// 3:1 for large text and chart marks. Also checks that the status colours (and the
/// colour-blind-safe set) stay apart from each other, and that no colour is hard-coded outside
/// themes.css - a colour that is not a variable cannot follow the theme.
/// </summary>
public partial class ThemeContrastTests
{
    public static readonly string[] ThemeIds =
    [
        "default", "kuntry", "midnight", "graphite", "terminal", "amber-crt", "arctic", "nightshade",
        "ocean", "forest", "sunset", "desert", "daylight", "paper", "high-contrast",
    ];

    private static string Wwwroot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "HomeNetworkMonitor.Dashboard", "wwwroot");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("HomeNetworkMonitor.Dashboard/wwwroot not found above the test output.");
    }

    [GeneratedRegex("""\[data-theme="(?<id>[a-z-]+)"\]\s*\{(?<body>[^}]*)\}""")]
    private static partial Regex ThemeBlock();

    [GeneratedRegex("""--(?<name>[a-z0-9-]+)\s*:\s*(?<value>#[0-9a-fA-F]{6})\b""")]
    private static partial Regex Variable();

    public static Dictionary<string, Dictionary<string, string>> Themes()
    {
        var css = File.ReadAllText(Path.Combine(Wwwroot(), "css", "themes.css"));
        var themes = new Dictionary<string, Dictionary<string, string>>();
        foreach (Match block in ThemeBlock().Matches(css))
        {
            themes[block.Groups["id"].Value] = Variable().Matches(block.Groups["body"].Value)
                .ToDictionary(m => m.Groups["name"].Value, m => m.Groups["value"].Value.ToLowerInvariant());
        }
        return themes;
    }

    // ---------------------------------------------------------------- colour maths (WCAG 2.x)

    private static (double R, double G, double B) Rgb(string hex) => (
        int.Parse(hex.AsSpan(1, 2), NumberStyles.HexNumber) / 255.0,
        int.Parse(hex.AsSpan(3, 2), NumberStyles.HexNumber) / 255.0,
        int.Parse(hex.AsSpan(5, 2), NumberStyles.HexNumber) / 255.0);

    private static double Linear(double c) => c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);

    public static double Luminance(string hex)
    {
        var (r, g, b) = Rgb(hex);
        return 0.2126 * Linear(r) + 0.7152 * Linear(g) + 0.0722 * Linear(b);
    }

    public static double Contrast(string a, string b)
    {
        var (la, lb) = (Luminance(a), Luminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    /// <summary>CIE76 colour difference in Lab (D65). Above ~20 two marks read as different colours
    /// at a glance; the status colours must be at least that far apart.</summary>
    public static double DeltaE(string a, string b)
    {
        static (double L, double A, double B) Lab(string hex)
        {
            var (r, g, bl) = Rgb(hex);
            var (lr, lg, lb) = (Linear(r), Linear(g), Linear(bl));
            var x = (0.4124 * lr + 0.3576 * lg + 0.1805 * lb) / 0.95047;
            var y = 0.2126 * lr + 0.7152 * lg + 0.0722 * lb;
            var z = (0.0193 * lr + 0.1192 * lg + 0.9505 * lb) / 1.08883;
            static double F(double t) => t > 216.0 / 24389 ? Math.Cbrt(t) : (24389.0 / 27 * t + 16) / 116;
            return (116 * F(y) - 16, 500 * (F(x) - F(y)), 200 * (F(y) - F(z)));
        }
        var (p, q) = (Lab(a), Lab(b));
        return Math.Sqrt(Math.Pow(p.L - q.L, 2) + Math.Pow(p.A - q.A, 2) + Math.Pow(p.B - q.B, 2));
    }

    [Fact]
    public void The_contrast_maths_matches_the_wcag_reference_values()
    {
        Assert.Equal(21, Contrast("#000000", "#ffffff"), 2);
        Assert.Equal(1, Contrast("#777777", "#777777"), 6);
        Assert.Equal(4.48, Contrast("#777777", "#ffffff"), 2); // the classic "just fails" grey
    }

    // ---------------------------------------------------------------- the themes

    [Fact]
    public void There_are_exactly_the_fifteen_themes_and_each_defines_every_role()
    {
        var themes = Themes();
        Assert.Equal(ThemeIds.Order(), themes.Keys.Order());
        var roles = themes["default"].Keys.ToHashSet();
        foreach (var (id, vars) in themes)
            Assert.True(roles.SetEquals(vars.Keys), $"{id} does not define the same roles as default: " +
                string.Join(", ", roles.Symmetric(vars.Keys)));
    }

    public static IEnumerable<object[]> EveryTheme() => ThemeIds.Select(id => new object[] { id });

    [Theory]
    [MemberData(nameof(EveryTheme))]
    public void Body_text_meets_four_and_a_half_to_one_on_every_surface(string id)
    {
        var t = Themes()[id];
        var failures = new List<string>();
        foreach (var text in new[] { "txt", "muted", "accent" })        // accent is also small text (active controls, links)
            foreach (var surface in new[] { "bg", "panel", "panel2" })
                Check(failures, t, text, surface, 4.5);
        Assert.True(failures.Count == 0, $"{id}: " + string.Join("; ", failures));
    }

    [Theory]
    [MemberData(nameof(EveryTheme))]
    public void Large_text_and_chart_marks_meet_three_to_one(string id)
    {
        var t = Themes()[id];
        var failures = new List<string>();
        foreach (var mark in new[] { "accent2", "good", "warn", "bad", "cb-good", "cb-warn", "cb-bad" })
            foreach (var surface in new[] { "bg", "panel", "panel2" })
                Check(failures, t, mark, surface, 3);
        // The map: the destination dots and arcs on the map background.
        Check(failures, t, "accent", "map-bg", 3);
        Check(failures, t, "accent", "land", 3);
        Assert.True(failures.Count == 0, $"{id}: " + string.Join("; ", failures));
    }

    [Theory]
    [MemberData(nameof(EveryTheme))]
    public void Status_colours_and_the_two_directions_stay_apart(string id)
    {
        var t = Themes()[id];
        var failures = new List<string>();
        foreach (var set in new[] { ("good", "warn", "bad"), ("cb-good", "cb-warn", "cb-bad") })
            foreach (var (a, b) in new[] { (set.Item1, set.Item2), (set.Item1, set.Item3), (set.Item2, set.Item3) })
                if (DeltaE(t[a], t[b]) < 20) failures.Add($"{a} {t[a]} vs {b} {t[b]}: ΔE {DeltaE(t[a], t[b]):0.0}");
        if (DeltaE(t["accent"], t["accent2"]) < 20)
            failures.Add($"accent {t["accent"]} vs accent2 {t["accent2"]}: ΔE {DeltaE(t["accent"], t["accent2"]):0.0}");
        Assert.True(failures.Count == 0, $"{id}: " + string.Join("; ", failures));
    }

    private static void Check(List<string> failures, Dictionary<string, string> t, string fg, string bg, double min)
    {
        var ratio = Contrast(t[fg], t[bg]);
        if (ratio < min) failures.Add($"{fg} {t[fg]} on {bg} {t[bg]} = {ratio:0.00} (needs {min})");
    }

    [Fact]
    public void No_colour_is_hard_coded_outside_the_themes()
    {
        // themes.css is where colours live; everything else names a variable.
        var root = Wwwroot();
        var files = new[] { "css/dashboard.css", "js/dashboard.js", "map.js", "dashboard.html", "js/theme.js", "js/theme-boot.js", "js/link.js", "js/device.js", "js/status.js", "js/health.js", "js/alerts.js" }
            .Select(f => Path.Combine(root, f)).Where(File.Exists).ToList();
        Assert.Contains(files, f => f.EndsWith("dashboard.css"));
        var literal = new Regex(@"#[0-9a-fA-F]{3,8}\b(?![\w-])|rgba?\(|hsla?\(");
        var found = new List<string>();
        foreach (var file in files)
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                // Element ids in selectors (#wan-1, #chart) are not colours: a colour literal is
                // three, four, six or eight hex digits and nothing else.
                foreach (Match m in literal.Matches(lines[i]))
                {
                    var hex = m.Value.TrimStart('#');
                    if (m.Value.StartsWith('#') && hex.Length is not (3 or 4 or 6 or 8)) continue;
                    found.Add($"{Path.GetFileName(file)}:{i + 1}: {m.Value}");
                }
            }
        }
        Assert.True(found.Count == 0, "colour literals outside themes.css:\n" + string.Join("\n", found));
    }
}

internal static class SetExtensions
{
    public static IEnumerable<string> Symmetric(this HashSet<string> a, IEnumerable<string> b)
    {
        var copy = new HashSet<string>(a);
        copy.SymmetricExceptWith(b);
        return copy;
    }
}
