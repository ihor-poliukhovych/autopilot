using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>
/// The Tasks page sits in the same centred width as the header and every other page (D-048): no rule widens its main
/// column, and neither the table nor the list with the open task is wider than that column.
/// </summary>
public sealed class TasksCentredWidthTests
{
    private static string Css() => File.ReadAllText(WwwrootFiles.FullPath("app.css"));

    [Fact]
    public void No_rule_takes_the_Tasks_page_out_of_the_page_width()
    {
        var css = Css();
        Assert.DoesNotMatch(@"main:has\(\.tasks-layout\)\s*\{[^}]*max-width:\s*none", css);
        Assert.Matches(@"(?m)^main \{[^}]*max-width: var\(--page-max\)", css);
    }

    [Fact]
    public void The_table_and_the_open_task_fill_the_page_width_and_no_more()
    {
        var css = Css();
        foreach (Match rule in Regex.Matches(css, @"([^{}]*\.tasks-layout[^{}]*)\{([^{}]*)\}"))
        {
            var body = rule.Groups[2].Value;
            Assert.DoesNotMatch(@"max-width:\s*\d+px", body);
            Assert.DoesNotMatch(@"(?<!-)width:\s*\d{4}px", body);
        }

        Assert.Matches(@"\.tasks-layout:not\(\.has-detail\):not\(\.split\)\s*\{[^}]*max-width:\s*100%", css);
    }

    [Fact]
    public void With_a_task_open_on_a_wide_screen_the_list_column_fits_the_count_chips_on_one_line()
    {
        // The five count chips need about 510 px; a 380 px column wrapped them onto two lines.
        Assert.Matches(@"@media \(min-width: 1200px\) \{ \.tasks-layout\.has-detail \{ --left-col: 520px; \} \}", Css());
    }
}
