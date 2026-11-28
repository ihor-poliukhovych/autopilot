using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

public sealed class TasksToolbarTests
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
        throw new FileNotFoundException(relative);
    }

    [Fact]
    public void Toolbar_has_title_and_counts_left_and_search_refresh_add_right_and_no_search_button_or_banner()
    {
        var js = Wwwroot("js/tasks.js");
        Assert.Contains("data-part': 'tasks-toolbar'", js);
        Assert.Contains("class: 'tb-title'", js);
        Assert.Contains("`${data.counts.all} open`", js);
        Assert.Contains("class: 'tb-controls'", js);
        Assert.Contains("'Refresh'", js);
        Assert.Contains("'+ Add a task'", js);
        Assert.DoesNotContain("'Search')", js);
        Assert.DoesNotContain("A run is active (${data.status.owner}). `", js);
        Assert.DoesNotContain("banner info", js);
    }

    [Fact]
    public void Live_search_is_debounced_and_enter_still_works()
    {
        var js = Wwwroot("js/tasks.js");
        Assert.Contains("search.addEventListener('input'", js);
        Assert.Contains("setTimeout(runSearch, 300)", js);
        Assert.Contains("ev.key === 'Enter'", js);
        Assert.Contains("query.q = search.value.trim()", js);
        Assert.Contains("if (keepFocus) search.focus()", js);

        // The input handler must debounce into runSearch, which rebuilds the query and reloads the list.
        Assert.Matches(@"search\.addEventListener\('input', \(\) => \{ clearTimeout\(debounce\); debounce = setTimeout\(runSearch, 300\); \}\);", js);
        Assert.Matches(@"const runSearch = \(\) => \{ query\.q = search\.value\.trim\(\); query\.page = 1; load\(\)", js);
        // The list request carries the query to the server, whose filtering is covered by TaskTriageAndListTests.
        Assert.Contains("if (query.q) params.set('q', query.q)", js);
    }

    [Fact]
    public void Search_input_is_always_in_the_toolbar_and_clear_the_filter_empties_it()
    {
        var js = Wwwroot("js/tasks.js");
        Assert.DoesNotContain("hasTasks || query.q ? search : null", js);
        Assert.Matches(@"h\('div', \{ class: 'tb-controls' \},\s*search,", js);
        Assert.Contains("query.q = ''; search.value = '';", js);
    }

    [Fact]
    public void Filter_chips_show_counts_and_mark_the_active_one()
    {
        var js = Wwwroot("js/tasks.js");
        foreach (var label in new[] { "'All'", "'Needs a person'", "'Agent-ready'", "'Not triaged'", "'Stale triage'" })
            Assert.Contains(label, js);
        Assert.Contains("data-part': 'task-filters'", js);
        Assert.Contains("tb-chip${query.state === value ? ' active' : ''}", js);
        Assert.Contains("'aria-pressed': String(query.state === value)", js);
        Assert.Contains("class: 'tb-chip-count'", js);
        Assert.Contains("String(data.counts[count])", js);
    }

    [Fact]
    public void Run_chip_links_to_the_runs_page_only_when_a_run_is_active()
    {
        var js = Wwwroot("js/tasks.js");
        Assert.Contains("data.status.busy", js);
        Assert.Matches(@"class: 'chip run tb-run', href: `#/p/\$\{encodeURIComponent\(ctx\.key\)\}/runs`", js);
    }

    [Fact]
    public void Toolbar_css_uses_tokens_32px_controls_and_44px_touch_targets_on_a_phone()
    {
        var css = Wwwroot("app.css");
        Assert.Contains("gap: var(--gutter)", Regex.Match(css, @"^\.tasks-toolbar \{([^}]*)\}", RegexOptions.Multiline).Groups[1].Value);
        Assert.Contains("font-size: var(--fs-body)", Regex.Match(css, @"^\.tasks-toolbar \{([^}]*)\}", RegexOptions.Multiline).Groups[1].Value);
        Assert.Contains("min-height: var(--h-control)", Regex.Match(css, @"^\.tb-btn \{([^}]*)\}", RegexOptions.Multiline).Groups[1].Value);
        Assert.Contains("min-height: var(--h-control)", Regex.Match(css, @"^\.tb-chip \{([^}]*)\}", RegexOptions.Multiline).Groups[1].Value);
        Assert.Matches(@"--h-control:\s*32px", css);
        Assert.Matches(@"--h-touch:\s*44px", css);
        Assert.Matches(@"--fs-body:\s*13px", css);
        Assert.Matches(@"--gutter:\s*10px", css);
        Assert.Matches(@"@media \(max-width: 640px\) \{\s*\.tasks-toolbar \{[^}]*\}[^@]*\.tb-btn, \.tb-chip, \.tb-run \{ min-height: var\(--h-touch\)", css);
    }
}
