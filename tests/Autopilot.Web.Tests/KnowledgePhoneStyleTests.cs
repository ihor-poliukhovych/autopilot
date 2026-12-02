using System.Globalization;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>
/// Checks the effective phone (max-width 640px) rules of the Knowledge page and its colour contrast.
/// The cascade below is a small model, not a browser: it matches class, tag and data-screen selectors with
/// descendant or ">" combinators and ranks matches by class count, then order. It does not run a layout engine,
/// so the real 375px look still needs the screenshots a person takes.
/// </summary>
public sealed class KnowledgePhoneStyleTests
{
    private const string PhoneStart = "@media (max-width: 640px) {\n  .kb-layout[data-screen=\"list\"]";

    /// <summary>An element: tag, classes, and the classes of each ancestor, nearest first.</summary>
    private sealed record El(string Tag, string[] Classes, string[][] Ancestors, string Screen = "");

    private static string PhoneBlock(string css)
    {
        css = css.Replace("\r\n", "\n");
        var start = css.IndexOf(PhoneStart, StringComparison.Ordinal);
        Assert.True(start >= 0, "the Knowledge phone block is missing");
        var end = css.IndexOf("\n}", start, StringComparison.Ordinal);
        return Regex.Replace(css[start..end], @"/\*.*?\*/", "", RegexOptions.Singleline);
    }

    private static bool Matches(string compound, string tag, string[] classes, string screen)
    {
        var tagPart = Regex.Match(compound, @"^[a-z][a-z0-9]*").Value;
        if (tagPart != "" && tagPart != tag) return false;
        foreach (Match c in Regex.Matches(compound, @"\.([\w-]+)"))
            if (!classes.Contains(c.Groups[1].Value)) return false;
        var s = Regex.Match(compound, @"\[data-screen=""(\w+)""\]");
        return !s.Success || s.Groups[1].Value == screen;
    }

    /// <summary>The value the phone block gives the property for the element; null when no rule sets it.</summary>
    private static string? Effective(string phone, El el, string prop)
    {
        string? value = null;
        (int, int) best = (-1, -1);
        var order = 0;
        foreach (Match rule in Regex.Matches(phone, @"(?m)^\s*([^{}/@\n][^{}]*?)\s*\{([^}]*)\}"))
        {
            order++;
            var decl = Regex.Match(rule.Groups[2].Value, @"(?<![\w-])" + prop + @":\s*([^;]+?)\s*(;|$)");
            if (!decl.Success) continue;
            foreach (var sel in rule.Groups[1].Value.Split(','))
            {
                var parts = sel.Trim().Replace(">", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (!Matches(parts[^1], el.Tag, el.Classes, el.Screen)) continue;
                var ancestors = el.Ancestors.ToList();
                var ok = true;
                foreach (var part in parts[..^1].Reverse())
                {
                    var i = ancestors.FindIndex(a => Matches(part, "div", a, el.Screen));
                    if (i < 0) { ok = false; break; }
                    ancestors = ancestors[(i + 1)..];
                }
                var rank = (sel.Count(ch => ch == '.' || ch == '['), order);
                if (ok && rank.CompareTo(best) > 0) { best = rank; value = decl.Groups[1].Value; }
            }
        }
        return value;
    }

    private static readonly string[] Layout = ["kb-layout"];

    [Fact]
    public void The_phone_rules_show_one_screen_at_a_time_and_Back_only_there()
    {
        var css = WwwrootFiles.Read("app.css").Replace("\r\n", "\n");
        var phone = PhoneBlock(css);
        Assert.Equal("none", Effective(phone, new El("div", ["app-right"], [Layout], "list"), "display"));
        Assert.Null(Effective(phone, new El("div", ["app-left"], [Layout], "list"), "display"));
        Assert.Equal("none", Effective(phone, new El("div", ["app-left"], [Layout], "entry"), "display"));
        Assert.Null(Effective(phone, new El("div", ["app-right"], [Layout], "entry"), "display"));
        Assert.Equal("inline-flex", Effective(phone, new El("button", ["kb-back"], [Layout]), "display"));
        // Outside the phone block Back stays hidden.
        Assert.Contains("\n.kb-back { display: none; }", css);
        Assert.True(css.IndexOf("\n.kb-back { display: none; }", StringComparison.Ordinal) < css.IndexOf(PhoneStart, StringComparison.Ordinal));
    }

    [Fact]
    public void Every_Knowledge_target_has_a_44px_minimum_height_on_a_phone_and_the_token_is_44px()
    {
        var css = WwwrootFiles.Read("app.css");
        var phone = PhoneBlock(css);
        Assert.Matches(@"--h-touch: 44px", css);
        var targets = new Dictionary<string, El>
        {
            ["tree row"] = new("div", ["tree-row"], [Layout]),
            ["header button"] = new("button", ["sm"], [["kb-head-actions"], Layout]),
            ["entry action button"] = new("button", ["sm", "danger"], [["kb-entry-actions"], Layout]),
            ["editor save button"] = new("button", ["primary"], [Layout]),
            ["Back"] = new("button", ["kb-back"], [Layout]),
            ["search box"] = new("input", ["kb-search-input"], [Layout]),
            ["search hit"] = new("button", ["kb-hit"], [Layout]),
            ["link list link"] = new("a", [], [["kb-links"], Layout]),
            ["source task link"] = new("a", [], [["small"], Layout]),
            ["tag chip"] = new("span", ["kb-tag"], [Layout]),
            ["Add skill button"] = new("button", ["sm"], [["kb-head-actions"], Layout]),
            ["Open source link"] = new("a", ["kb-source"], [["kb-entry-meta"], Layout]),
            ["generated chip"] = new("span", ["kb-generated"], [["kb-entry-meta"], Layout]),
        };
        foreach (var (name, el) in targets)
        {
            var got = Effective(phone, el, "min-height");
            Assert.True(got == "var(--h-touch)", $"{name} has no 44px min-height on a phone (got {got ?? "none"})");
        }
    }

    [Fact]
    public void The_generated_chip_uses_project_tokens_only()
    {
        var rule = Regex.Match(WwwrootFiles.Read("app.css"), @"^\.kb-generated \{(.*?)\}", RegexOptions.Multiline).Groups[1].Value;
        Assert.NotEqual("", rule);
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}|rgb\(", rule);
    }

    [Fact]
    public void Links_inside_the_rendered_markdown_keep_the_text_flow_and_get_their_hit_area_from_padding()
    {
        var phone = PhoneBlock(WwwrootFiles.Read("app.css"));
        var inBody = new El("a", [], [["kb-body", "md"], ["kb-entry"], Layout]);
        Assert.Equal("inline", Effective(phone, inBody, "display"));
        Assert.Equal("0", Effective(phone, inBody, "min-height"));
        Assert.Equal("var(--sp-12) 0", Effective(phone, inBody, "padding"));
    }

    private static string ThemeBlock(string css, string theme) => theme switch
    {
        "light" => Regex.Match(css, @"^:root\s*\{(.*?)\n\}", RegexOptions.Singleline | RegexOptions.Multiline).Groups[1].Value,
        "auto-dark" => Regex.Match(css, @"@media \(prefers-color-scheme: dark\)\s*\{\s*:root:not\(\[data-theme=""light""\]\)\s*\{(.*?)\}", RegexOptions.Singleline).Groups[1].Value,
        _ => Regex.Match(css, @":root\[data-theme=""dark""\]\s*\{(.*?)\}", RegexOptions.Singleline).Groups[1].Value,
    };

    private static double[] Colour(string block, string token)
    {
        var m = Regex.Match(block, @"(?<![\w-])" + token + @":\s*(?:#([0-9a-fA-F]{6})|rgba\((\d+), (\d+), (\d+), (\.?\d+(?:\.\d+)?)\))");
        Assert.True(m.Success, $"{token} is not a hex or rgba colour");
        if (m.Groups[1].Success)
        {
            var h = m.Groups[1].Value;
            return [Convert.ToInt32(h[..2], 16), Convert.ToInt32(h[2..4], 16), Convert.ToInt32(h[4..], 16), 1];
        }
        return [.. new[] { 2, 3, 4, 5 }.Select(i => double.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture))];
    }

    private static double[] Over(double[] fg, double[] bg) => [.. Enumerable.Range(0, 3).Select(i => fg[i] * fg[3] + bg[i] * (1 - fg[3])), 1];

    private static double Lum(double[] c)
    {
        static double L(double v) { var s = v / 255; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        return 0.2126 * L(c[0]) + 0.7152 * L(c[1]) + 0.0722 * L(c[2]);
    }

    private static double Ratio(double[] a, double[] b) => (Math.Max(Lum(a), Lum(b)) + 0.05) / (Math.Min(Lum(a), Lum(b)) + 0.05);

    [Theory]
    [InlineData("light")]
    [InlineData("auto-dark")]
    [InlineData("forced-dark")]
    public void Knowledge_text_meets_AA_contrast_also_on_the_selected_row_and_the_pressed_button(string theme)
    {
        var block = ThemeBlock(WwwrootFiles.Read("app.css"), theme);
        Assert.NotEmpty(block);
        var grounds = new Dictionary<string, double[]>();
        foreach (var g in new[] { "--page", "--surface", "--raised" }) grounds[g] = Colour(block, g);
        // --sel is translucent: the selected tree row and the pressed Proposals button show it over the card
        // (--surface) or the page. A hovered row is never selected-over-raised: .tree-row.selected wins over :hover.
        var sel = Colour(block, "--sel");
        foreach (var g in new[] { "--page", "--surface" }) grounds["--sel over " + g] = Over(sel, grounds[g]);
        foreach (var (name, bg) in grounds)
            foreach (var fg in new[] { "--text", "--muted", "--link" })
            {
                var ratio = Ratio(Colour(block, fg), bg);
                Assert.True(ratio >= 4.5, $"{theme}: {fg} on {name} is {ratio:F2}:1");
            }
        // The focus ring (--blue) is a UI component: 3:1 on the surfaces it sits on.
        foreach (var g in new[] { "--page", "--surface", "--raised" })
            Assert.True(Ratio(Colour(block, "--blue"), grounds[g]) >= 3, $"{theme}: focus ring on {g}");
    }
}
