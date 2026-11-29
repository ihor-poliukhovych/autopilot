using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>
/// The top bar, the tabs and the page content share one column: the same max width, the same centering
/// and the same side padding, so the left edge of the Tasks tree lines up with the left edge of the logo.
/// </summary>
public sealed class PageColumnCssTests
{
    private static string Css()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot", "app.css");
            if (File.Exists(path)) return File.ReadAllText(path);
            dir = dir.Parent;
        }
        throw new FileNotFoundException("app.css not found above " + AppContext.BaseDirectory);
    }

    /// <summary>Body of the first top-level rule whose selector is exactly <paramref name="selector"/>.</summary>
    private static string Rule(string css, string selector)
    {
        var m = Regex.Match(css, @"(?m)^" + Regex.Escape(selector) + @"\s*\{([^}]*)\}");
        Assert.True(m.Success, "rule not found: " + selector);
        return m.Groups[1].Value;
    }

    /// <summary>Bodies of every @media block with this query, matched by braces.</summary>
    private static IEnumerable<string> MediaBlocks(string css, string query)
    {
        var marker = "@media " + query + " {";
        for (var start = css.IndexOf(marker, StringComparison.Ordinal); start >= 0; start = css.IndexOf(marker, start + 1, StringComparison.Ordinal))
            yield return BlockAt(css, start, query);
    }

    /// <summary>The @media block with this query that contains <paramref name="needle"/>.</summary>
    private static string MediaBlock(string css, string query, string needle)
    {
        var block = MediaBlocks(css, query).FirstOrDefault(b => b.Contains(needle, StringComparison.Ordinal));
        Assert.True(block is not null, "no " + query + " media block contains: " + needle);
        return block!;
    }

    private static string BlockAt(string css, int start, string query)
    {
        var open = css.IndexOf('{', start);
        var depth = 0;
        for (var i = open; i < css.Length; i++)
        {
            if (css[i] == '{') depth++;
            else if (css[i] == '}' && --depth == 0) return css.Substring(open + 1, i - open - 1);
        }
        throw new InvalidOperationException("unclosed media block: " + query);
    }

    private static string Decl(string body, string property)
    {
        var m = Regex.Match(body, @"(?:^|[;{\s])" + Regex.Escape(property) + @"\s*:\s*([^;]+)");
        return m.Success ? m.Groups[1].Value.Trim() : "";
    }

    /// <summary>Horizontal value of a padding shorthand (CSS: one value = all sides, two or more = second is left/right).</summary>
    private static string HorizontalPadding(string body)
    {
        var padding = Decl(body, "padding");
        Assert.False(string.IsNullOrEmpty(padding), "no padding in: " + body);
        Assert.Equal("", Decl(body, "padding-left"));
        Assert.Equal("", Decl(body, "padding-right"));
        Assert.Equal("", Decl(body, "padding-inline"));
        var parts = padding.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 1 ? parts[0] : parts[1];
    }

    [Theory]
    [InlineData(".topbar")]
    [InlineData(".tabs")]
    [InlineData("main")]
    public void Header_tabs_and_main_use_the_shared_max_width_and_centering(string selector)
    {
        var body = Rule(Css(), selector);
        Assert.Equal("var(--page-max)", Decl(body, "max-width"));
        Assert.Equal("auto", Decl(body, "margin-inline"));
    }

    [Fact]
    public void Header_tabs_and_main_use_the_same_horizontal_padding()
    {
        var css = Css();
        var top = HorizontalPadding(Rule(css, ".topbar"));
        Assert.Equal(top, HorizontalPadding(Rule(css, ".tabs")));
        Assert.Equal(top, HorizontalPadding(Rule(css, "main")));
    }

    [Fact]
    public void Header_tabs_and_main_use_the_same_horizontal_padding_on_a_phone()
    {
        var phone = MediaBlock(Css(), "(max-width: 640px)", "  .topbar {");
        var top = HorizontalPadding(Rule(phone, "  .topbar"));
        Assert.Equal(top, HorizontalPadding(Rule(phone, "  .tabs")));
        Assert.Equal(top, HorizontalPadding(Rule(phone, "  main")));
    }

    [Fact]
    public void Tasks_page_does_not_override_the_shared_page_column()
    {
        var css = Css();
        foreach (Match m in Regex.Matches(css, @"main:has\([^)]*tasks-layout[^)]*\)[^{]*\{([^}]*)\}"))
        {
            var body = m.Groups[1].Value;
            Assert.DoesNotMatch(@"max-width|margin|padding", body);
        }
    }

    [Fact]
    public void Tasks_layout_still_stacks_without_horizontal_overflow_on_narrow_widths()
    {
        var narrow = MediaBlock(Css(), "(max-width: 900px)", ".pool-layout, .tasks-layout {");
        Assert.Matches(@"\.pool-layout, \.tasks-layout\s*\{\s*grid-template-columns:\s*minmax\(0, 1fr\)", narrow);
        Assert.Matches(@"\.pool-layout, \.tasks-layout\s*\{\s*overflow-x:\s*hidden", narrow);
    }
}
