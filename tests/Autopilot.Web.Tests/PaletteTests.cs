using System.Globalization;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>The colour tokens of the GoOps look (D-050): GoOps Autopilot's values, light --faint #6f6d6b, AA contrast.</summary>
public sealed class PaletteTests
{
    private static string Css() => File.ReadAllText(FindApp());

    // The three token blocks: light :root, the prefers-color-scheme dark block, and :root[data-theme="dark"].
    private static (string Light, string AutoDark, string ForcedDark) Blocks()
    {
        var css = Css();
        var light = Regex.Match(css, @"^:root\s*\{(.*?)\n\}", RegexOptions.Singleline | RegexOptions.Multiline).Groups[1].Value;
        var auto = Regex.Match(css, @"@media \(prefers-color-scheme: dark\)\s*\{\s*:root:not\(\[data-theme=""light""\]\)\s*\{(.*?)\}", RegexOptions.Singleline).Groups[1].Value;
        var forced = Regex.Match(css, @":root\[data-theme=""dark""\]\s*\{(.*?)\}", RegexOptions.Singleline).Groups[1].Value;
        Assert.NotEmpty(light);
        Assert.NotEmpty(auto);
        Assert.NotEmpty(forced);
        return (light, auto, forced);
    }

    private static string Token(string block, string name)
    {
        var m = Regex.Match(block, @"(?<![\w-])" + Regex.Escape(name) + @":\s*(#[0-9a-fA-F]{6})");
        Assert.True(m.Success, "token " + name + " missing");
        return m.Groups[1].Value.ToLowerInvariant();
    }

    private static string Raw(string block, string name)
    {
        var m = Regex.Match(block, @"(?<![\w-])" + Regex.Escape(name) + @":\s*([^;]+);");
        Assert.True(m.Success, "token " + name + " missing");
        return m.Groups[1].Value.Trim();
    }

    [Fact]
    public void Light_theme_uses_the_GoOps_tokens_with_the_darker_faint()
    {
        var (light, _, _) = Blocks();
        var expected = new Dictionary<string, string>
        {
            ["--page"] = "#faf9f8", ["--surface"] = "#ffffff", ["--raised"] = "#f3f2f1", ["--log"] = "#f3f2f1", ["--line"] = "#e1dfdd",
            ["--line-soft"] = "#edebe9", ["--text"] = "#201f1e", ["--muted"] = "#605e5c", ["--faint"] = "#6f6d6b", ["--blue"] = "#0078d4",
            ["--blue-hover"] = "#106ebe", ["--link"] = "#0062ad", ["--green"] = "#107c10", ["--amber"] = "#c87d0a", ["--amber-text"] = "#8a5300",
            ["--red"] = "#c4314b", ["--violet"] = "#8764b8", ["--unlit"] = "#c8c6c4", ["--track"] = "#c8c6c4", ["--q-bg"] = "#fdf3e1",
        };
        foreach (var (name, value) in expected)
            Assert.Equal(value, Token(light, name));
        Assert.Equal("rgba(0, 120, 212, .08)", Raw(light, "--sel"));
    }

    [Fact]
    public void Dark_theme_uses_the_GoOps_tokens_in_both_dark_blocks()
    {
        var (_, auto, forced) = Blocks();
        var expected = new Dictionary<string, string>
        {
            ["--page"] = "#1e1e1e", ["--surface"] = "#252423", ["--raised"] = "#2d2c2b", ["--log"] = "#1b1a19", ["--line"] = "#3b3a39",
            ["--line-soft"] = "#323130", ["--text"] = "#f3f2f1", ["--muted"] = "#c8c6c4", ["--faint"] = "#a19f9d", ["--blue"] = "#4fa3e3",
            ["--blue-hover"] = "#72b6ea", ["--link"] = "#4fa3e3", ["--green"] = "#54b054", ["--amber"] = "#f1a940", ["--amber-text"] = "#f1a940",
            ["--red"] = "#e05a52", ["--violet"] = "#b4a0e5", ["--unlit"] = "#605e5c", ["--track"] = "#605e5c", ["--q-bg"] = "#3a3226",
        };
        foreach (var block in new[] { auto, forced })
        {
            foreach (var (name, value) in expected)
                Assert.Equal(value, Token(block, name));
            Assert.Equal("rgba(79, 163, 227, .10)", Raw(block, "--sel"));
        }
    }

    [Fact]
    public void Spacing_sizes_radius_and_type_tokens_are_defined()
    {
        var (light, _, _) = Blocks();
        var expected = new Dictionary<string, string>
        {
            ["--sp-2"] = "2px", ["--sp-4"] = "4px", ["--sp-6"] = "6px", ["--sp-8"] = "8px", ["--sp-10"] = "10px",
            ["--sp-12"] = "12px", ["--sp-16"] = "16px", ["--sp-20"] = "20px",
            ["--gutter"] = "10px", ["--left-col"] = "340px", ["--radius-panel"] = "8px", ["--radius-control"] = "6px",
            ["--fs-body"] = "13px", ["--fs-label"] = "10.5px", ["--page-max"] = "1440px", ["--page-pad"] = "24px",
            ["--h-control"] = "32px", ["--h-row-control"] = "24px", ["--h-hit"] = "32px", ["--h-chip"] = "28px",
            ["--h-topbar"] = "40px", ["--h-tab"] = "34px",
        };
        foreach (var (name, value) in expected)
            Assert.Equal(value, Raw(light, name));
        var css = Css();
        Assert.Matches(@"\.topbar\s*\{[^}]*min-height: var\(--h-topbar\)", css);
        Assert.Matches(@"\.tabs a\s*\{[^}]*min-height: var\(--h-tab\)", css);
        Assert.Matches(@"button, \.btn\s*\{[^}]*min-height: var\(--h-control\)", css);
        Assert.Matches(@"input, select, textarea\s*\{[^}]*min-height: var\(--h-control\)", css);
        Assert.Matches(@"button\.sm, \.btn\.sm\s*\{[^}]*min-height: var\(--h-row-control\)", css);
        Assert.Matches(@"button\.sm::after, \.btn\.sm::after\s*\{[^}]*height: var\(--h-hit\)", css);
    }

    [Fact]
    public void Touch_and_phone_keep_44px_controls_and_a_14px_body()
    {
        var css = Css();
        var m = Regex.Match(css, @"@media \(pointer: coarse\), \(max-width: 640px\)\s*\{\s*:root\s*\{([^}]*)\}");
        Assert.True(m.Success, "touch token block missing");
        var block = m.Groups[1].Value;
        Assert.Equal("14px", Raw(block, "--fs-body"));
        Assert.Equal("44px", Raw(block, "--h-control"));
        Assert.Equal("44px", Raw(block, "--h-row-control"));
        Assert.Equal("44px", Raw(block, "--h-hit"));
    }

    [Fact]
    public void Gutter_token_is_used_for_panel_and_column_gaps()
    {
        var css = Css();
        Assert.Matches(@"\.app-layout\s*\{[^}]*gap: var\(--gutter\)", css);
        Assert.Matches(@"\.split\s*\{[^}]*gap: var\(--gutter\)", css);
        Assert.Matches(@"\.pool-main\s*\{[^}]*gap: var\(--gutter\)", css);
        Assert.Matches(@"\.pool-right\s*\{[^}]*gap: var\(--gutter\)", css);
        Assert.Matches(@"\.pool-live\s*\{[^}]*gap: var\(--gutter\)", css);
    }

    [Fact]
    public void Check_rows_and_icon_buttons_use_the_height_tokens_not_fixed_pixels()
    {
        var css = Css();
        Assert.Matches(@"\.check-row\s*\{[^}]*min-height: var\(--h-control\)", css);
        Assert.Matches(@"\.icon-btn\s*\{[^}]*min-height: var\(--h-control\)[^}]*width: var\(--h-control\)", css);
    }

    [Fact]
    public void Touch_query_is_exactly_coarse_pointer_or_phone_width()
    {
        // Intended OR: a coarse pointer on a wide tablet and a narrow desktop window both need 44px targets.
        var css = Css();
        Assert.Single(Regex.Matches(css, @"@media \(pointer: coarse\)[^{]*\{"));
        Assert.Contains("@media (pointer: coarse), (max-width: 640px) {", css);
    }

    [Fact]
    public void Docs_record_the_computed_faint_contrast_for_both_themes()
    {
        var (light, auto, _) = Blocks();
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "docs", "ui-tokens.md"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var doc = File.ReadAllText(Path.Combine(dir!.FullName, "docs", "ui-tokens.md"));
        var row = doc.Split('\n').Single(l => l.StartsWith("| `--faint` |", StringComparison.Ordinal) && l.Contains(" / ", StringComparison.Ordinal));
        foreach (var block in new[] { auto, light })
            foreach (var bg in new[] { "--page", "--surface", "--raised" })
                Assert.Contains(Contrast(Token(block, "--faint"), Token(block, bg)).ToString("F2", CultureInfo.InvariantCulture), row);
    }

    [Fact]
    public void Every_var_reference_resolves_to_a_defined_token()
    {
        var wwwroot = Path.GetDirectoryName(FindApp())!;
        var files = Directory.EnumerateFiles(wwwroot, "*.*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".css") || f.EndsWith(".html") || f.EndsWith(".js")).ToArray();
        var text = string.Concat(files.Select(File.ReadAllText));
        var defined = Regex.Matches(Css(), @"(?<![\w-])(--[\w-]+)\s*:").Select(m => m.Groups[1].Value).ToHashSet();
        var used = Regex.Matches(text, @"var\((--[\w-]+)").Select(m => m.Groups[1].Value).ToHashSet();
        var missing = used.Where(u => !defined.Contains(u)).ToArray();
        Assert.True(missing.Length == 0, "undefined tokens: " + string.Join(", ", missing));
        foreach (var name in new[] { "--s1", "--s2", "--s3", "--s4", "--s5", "--s6", "--radius", "--radius-sm", "--fs-xs", "--fs-sm", "--fs-md", "--fs-lg", "--fs-xl", "--fs-stat",
                     "--blue-soft", "--green-soft", "--amber-soft", "--red-soft", "--sel", "--shadow", "--pop", "--sans", "--mono" })
            Assert.Contains(name, defined);
    }

    private static string FindApp()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot", "app.css");
            if (File.Exists(path)) return path;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("wwwroot/app.css not found");
    }

    [Theory]
    [InlineData("light")]
    [InlineData("auto-dark")]
    [InlineData("forced-dark")]
    public void Text_colours_meet_AA_on_page_surface_and_raised(string theme)
    {
        var (light, auto, forced) = Blocks();
        var block = theme switch { "light" => light, "auto-dark" => auto, _ => forced };
        foreach (var bgName in new[] { "--page", "--surface", "--raised" })
            foreach (var fg in new[] { "--text", "--muted", "--faint", "--link", "--green", "--amber-text" })
            {
                var ratio = Contrast(Token(block, fg), Token(block, bgName));
                Assert.True(ratio >= 4.5, $"{theme}: {fg} on {bgName} is {ratio:F2}:1");
            }
        // Text on a filled button (--surface on --blue) and on the Autopilot badge (--surface on --violet).
        Assert.True(Contrast(Token(block, "--surface"), Token(block, "--blue")) >= 4.5, $"{theme}: text on --blue");
        Assert.True(Contrast(Token(block, "--surface"), Token(block, "--violet")) >= 4.5, $"{theme}: text on --violet");
    }

    private static (int R, int G, int B) Rgb(string hex) =>
        (int.Parse(hex[1..3], NumberStyles.HexNumber), int.Parse(hex[3..5], NumberStyles.HexNumber), int.Parse(hex[5..7], NumberStyles.HexNumber));

    private static double Luminance(string hex)
    {
        var (r, g, b) = Rgb(hex);
        static double C(int v) { var s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        return 0.2126 * C(r) + 0.7152 * C(g) + 0.0722 * C(b);
    }

    private static double Contrast(string a, string b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }
}
