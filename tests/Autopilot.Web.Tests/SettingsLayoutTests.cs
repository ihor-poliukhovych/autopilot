using System.Globalization;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

public sealed class SettingsLayoutTests
{
    private static string Wwwroot(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot", relative);
            if (File.Exists(path)) return File.ReadAllText(path);
            dir = dir.Parent;
        }
        throw new FileNotFoundException(relative + " not found above " + AppContext.BaseDirectory);
    }

    private static string Normalize(string s) => Regex.Replace(s, @"\s+", " ");

    private static string Section()
    {
        var css = Wwwroot("app.css");
        var start = css.IndexOf("/* Settings page (settings.js)", StringComparison.Ordinal);
        Assert.True(start >= 0, "settings section missing");
        return css[start..];
    }

    private static string Rule(string css, string selector)
    {
        var m = Regex.Match(css, Regex.Escape(selector) + @" \{([^}]*)\}");
        Assert.True(m.Success, "rule missing: " + selector);
        return m.Groups[1].Value;
    }

    [Fact]
    public void Desktop_left_column_is_the_left_col_token_and_only_on_wide_screens()
    {
        var css = Normalize(Wwwroot("app.css"));
        Assert.Contains("@media (min-width: 761px) { .settings-page .settings-layout { grid-template-columns: var(--left-col) minmax(0, 1fr); }", css);
        Assert.Matches(@"--left-col:\s*340px", css);
        // No unconditional rule may set the column, or it would out-rank the 760px stacking rule on phones.
        Assert.DoesNotMatch(@"\n\.settings-page \.settings-layout", Wwwroot("app.css"));
    }

    [Fact]
    public void Rows_and_bands_are_36px_on_desktop()
    {
        var section = Section();
        var row = Rule(section, "\n.settings-page .set-row");
        Assert.Contains("height: 36px", row);
        Assert.Contains("min-height: 36px", row);
        Assert.Contains("height: 36px", Rule(section, ".settings-page .set-band"));
    }

    [Fact]
    public void Touch_and_phone_query_keeps_44px_targets_on_the_settings_page()
    {
        var css = Wwwroot("app.css");
        var m = Regex.Match(css, @"@media \(pointer: coarse\), \(max-width: 640px\) \{(.*?)\n\}", RegexOptions.Singleline);
        Assert.True(m.Success, "touch block missing");
        var block = m.Groups[1].Value;
        Assert.Contains("min-height: var(--h-touch)", Rule(block, ".settings-page .set-row, .settings-page .set-band"));
        Assert.Contains("min-height: var(--h-touch)", Rule(block, ".settings-page select"));
        Assert.Matches(@"--h-touch:\s*44px", css);
    }

    [Fact]
    public void Settings_styles_use_theme_tokens_only_so_light_and_dark_both_work_and_the_page_stacks_on_phones()
    {
        var section = Regex.Replace(Section(), @"/\*.*?\*/", "", RegexOptions.Singleline);
        // No hard-coded colour: every colour comes from a token that the light and dark blocks define.
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b|\brgba?\(|\bhsla?\(", section);
        Assert.Contains("@media (max-width: 760px)", Normalize(Wwwroot("app.css")));
        // Load time: opening the page reads one setup document and no live check (see SettingsModelTests).
        Assert.DoesNotContain("setInterval", Wwwroot("js/settings.js"));
    }

    [Fact]
    public void Every_settings_rule_is_scoped_to_the_settings_page()
    {
        var section = Regex.Replace(Section(), @"/\*.*?\*/", "", RegexOptions.Singleline);
        var selectors = Regex.Matches(section, @"([^{}]+)\{[^{}]*\}").Select(m => m.Groups[1].Value.Trim())
            .Select(s => Regex.Replace(s, @"^@media[^{]*\{\s*", "")).ToArray();
        Assert.NotEmpty(selectors);
        foreach (var sel in selectors)
            foreach (var part in sel.Split(','))
                Assert.StartsWith(".settings-page ", part.Trim());
    }

    [Fact]
    public void Page_has_no_title_and_shows_one_section_band_at_a_time_in_the_two_column_layout()
    {
        var js = Wwwroot("js/settings.js");
        Assert.DoesNotContain("h('h1'", js);
        Assert.DoesNotContain("Project settings", js);
        Assert.DoesNotContain("page-head", js);
        Assert.Contains("class: 'set-band'", js);
        Assert.Contains("class: 'app-layout settings-layout'", js);
        Assert.Contains("class: 'settings-page', 'data-page': 'settings'", js);
        var model = Wwwroot("js/settingsmodel.js");
        foreach (var title in new[] { "'General'", "'Build and tests'", "'Access and safety'", "'Tasks and tracker'", "'Agent'", "'Advanced'" })
            Assert.Contains("title: " + title, model);
        // Every wizard step (1 to 5) sits in exactly one section.
        var steps = Regex.Matches(model, @"steps: \[([\d, ]*)\]").SelectMany(m => m.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Select(int.Parse).OrderBy(i => i);
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, steps);
    }

    [Fact]
    public void Tasks_section_shows_the_current_source_and_the_connect_panel_for_a_local_project()
    {
        var js = Wwwroot("js/settings.js");
        Assert.Contains("import { connectAzureDevOps } from './connect.js'", js);
        Assert.Contains("'data-current-source': 'true'", js);
        Assert.Contains("Current source: ", js);
        Assert.Contains("if (draft.taskSource === 'local')", js);
        Assert.Contains("connectAzureDevOps(draft, { onSourceChange: () => open(id) })", js);
    }

    [Fact]
    public void Settings_reads_only_the_setup_draft_and_context_files_on_load_and_open()
    {
        var js = Wwwroot("js/settings.js");
        var gets = Regex.Matches(js, @"get\(`([^`]*)`").Select(m => m.Groups[1].Value).ToArray();
        Assert.All(gets, g => Assert.Matches(@"^\$\{base\(key\)\}/(setup|planned-settings|context|context/file\?path=.*|pool/status|pool/schedule)$", g));
        // The knowledge folder check is a POST, sent only when the field loses focus or a saved value is shown.
        Assert.Single(Regex.Matches(js, @"post\(`\$\{base\(key\)\}/kb/folder-check`"));
        // The two pool reads sit in poolBody, which only open('pool') calls: nothing is read for the Pool section on load.
        Assert.Equal(2, gets.Count(g => g.Contains("/pool/")));
        var pool = js[js.IndexOf("async function poolBody", StringComparison.Ordinal)..];
        Assert.Equal(2, Regex.Matches(pool[..pool.IndexOf("/** The default hint", StringComparison.Ordinal)], @"get\(`\$\{base\(key\)\}/pool/").Count);
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public void Band_and_stat_label_colours_meet_AA_in_both_themes(string theme)
    {
        var css = Wwwroot("app.css");
        var block = theme == "light"
            ? Regex.Match(css, @"^:root\s*\{(.*?)\n\}", RegexOptions.Singleline | RegexOptions.Multiline).Groups[1].Value
            : Regex.Match(css, @":root\[data-theme=""dark""\]\s*\{(.*?)\}", RegexOptions.Singleline).Groups[1].Value;
        string T(string name) => Regex.Match(block, @"(?<![\w-])" + Regex.Escape(name) + @":\s*(#[0-9a-fA-F]{6})").Groups[1].Value;
        Assert.True(Contrast(T("--muted"), T("--raised")) >= 4.5, "band text on band");
        Assert.True(Contrast(T("--muted"), T("--surface")) >= 4.5, "stat label on strip");
        Assert.True(Contrast(T("--muted"), T("--raised")) >= 4.5, "row value on hover");
    }

    private static double Luminance(string hex)
    {
        static double C(int v) { var s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
        int P(int i) => int.Parse(hex.Substring(i, 2), NumberStyles.HexNumber);
        return 0.2126 * C(P(1)) + 0.7152 * C(P(3)) + 0.0722 * C(P(5));
    }

    private static double Contrast(string a, string b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }
}
