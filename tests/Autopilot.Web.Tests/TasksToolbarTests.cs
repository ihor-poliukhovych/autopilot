using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>The head of the Tasks page (task 436, new look in #572): stats, live indicator, Group, New task, chips and search.</summary>
public sealed class TasksToolbarTests
{
    private static string Wwwroot(string relative) => WwwrootFiles.Read(relative);

    [Fact]
    public void Toolbar_has_the_stats_strip_left_and_live_indicator_group_new_task_right_and_no_search_button_or_banner()
    {
        var js = Wwwroot("js/tasks.js");
        Assert.Contains("data-part': 'tasks-toolbar'", js);
        Assert.Contains("class: 'tb-stats'", js);
        Assert.Contains("class: 'tb-controls'", js);
        Assert.Contains("liveIndicator({ every: 5", js);
        Assert.Contains("viewMenu()", js); // #860: Flat list, Labels and grouping live in the quiet View ▾ menu
        Assert.DoesNotContain("groupMenu(", js);
        Assert.DoesNotContain("columnsMenu(", js);
        Assert.Contains("'+ New task'", js);
        Assert.DoesNotContain("'Refresh')", js);
        Assert.DoesNotContain("'Search')", js);
        Assert.DoesNotContain("banner info", js);
    }

    [Fact]
    public void Live_search_is_debounced_and_enter_still_works()
    {
        var js = Wwwroot("js/tasks.js");
        Assert.Matches(@"search\.addEventListener\('input', \(\) => \{ clearTimeout\(debounce\); debounce = setTimeout\(runSearch, 300\); \}\);", js);
        Assert.Contains("ev.key === 'Enter'", js);
        // The search filters the loaded list in the page (#572); the rules match TaskQuery on the server.
        Assert.Contains("const runSearch = () => { filter.q = search.value.trim(); paint(); };", js);
        Assert.Contains("title.toLowerCase().includes(q.toLowerCase()) || entry.id === q.replace(/^#/, '')", Wwwroot("js/tasks-filter.js"));
    }

    [Fact]
    public void Search_input_sits_in_the_filter_row_and_Clear_empties_it_and_every_chip()
    {
        var js = Wwwroot("js/tasks.js");
        Assert.Matches(@"h\('div', \{ class: 'filters tb-filters', 'data-part': 'task-search' \},\s*CHIPS\.map", js);
        Assert.Contains("h('label', { class: 'tb-searchbox' }, svgIcon(LOUPE, 13, 13), search)", js);
        Assert.Contains("search.value = '';\n    for (const [k] of CHIPS) chips[k].choose(filter[k]);", js.Replace("\r\n", "\n"));
    }

    [Fact]
    public void Stats_strip_shows_counts_filters_and_marks_the_active_one()
    {
        var js = Wwwroot("js/tasks.js");
        foreach (var label in new[] { "'All'", "'Needs you'", "'Ready'", "'Not triaged'", "In the pool" })
            Assert.Contains(label, js);
        Assert.Contains("data-part': 'task-filters'", js);
        Assert.Contains("tb-stat${on ? ' active' : ''}", js);
        Assert.Contains("class: 'bt-c tb-stat-count'", js);
        Assert.Contains("String(data.counts[count])", js);
    }

    [Fact]
    public void Toolbar_css_uses_tokens_32px_controls_and_44px_touch_targets_on_a_phone()
    {
        var css = Wwwroot("app.css");
        Assert.Contains("gap: var(--gutter)", Regex.Match(css, @"^\.tasks-toolbar \{([^}]*)\}", RegexOptions.Multiline).Groups[1].Value);
        Assert.Contains("min-height: 28px", Regex.Match(css, @"^\.bt \{([^}]*)\}", RegexOptions.Multiline).Groups[1].Value);
        Assert.Matches(@"--h-control:\s*32px", css);
        Assert.Matches(@"--h-touch:\s*44px", css);
        Assert.Contains(":root .bt { height: var(--h-touch); min-height: var(--h-touch); }", css);
    }
}
