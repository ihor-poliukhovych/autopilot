using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

public sealed class NavigationLayoutTests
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

    [Fact]
    public void Page_column_token_exists_and_header_tabs_and_main_use_it_without_fixed_widths()
    {
        var css = Wwwroot("app.css");
        Assert.Matches(@":root\s*\{[^}]*--page-max:\s*1440px", css);
        Assert.Matches(@"--left-col:\s*340px", css);
        foreach (var sel in new[] { @"\.topbar", @"\.tabs", "main" })
        {
            var rule = Regex.Match(css, @"^" + sel + @" \{([^}]*)\}", RegexOptions.Multiline).Groups[1].Value;
            Assert.Contains("max-width: var(--page-max)", rule);
            Assert.Contains("margin-inline: auto", rule);
            // No fixed width, so the column shrinks below 1440px and never scrolls sideways at 1280, 1440 or 1920.
            Assert.DoesNotMatch(@"(^|[\s;])(min-)?width:", rule);
        }
        Assert.DoesNotMatch(@"(^|[\s;])(min-)?width:\s*\d{4,}px", css);
    }

    [Fact]
    public void Main_keeps_the_page_padding_and_the_stats_strip_is_34px()
    {
        var css = Wwwroot("app.css");
        var main = Regex.Match(css, @"^main \{([^}]*)\}", RegexOptions.Multiline).Groups[1].Value;
        Assert.Matches(@"padding: \S+ var\(--page-pad\)", main);
        var strip = Regex.Match(css, @"^\.stats-strip \{([^}]*)\}", RegexOptions.Multiline).Groups[1].Value;
        Assert.Contains("height: 34px", strip);
        Assert.DoesNotContain("overflow", strip);
    }

    [Fact]
    public void Stats_strip_helper_is_exported_and_the_pool_view_has_its_own_live_indicator()
    {
        var dom = Wwwroot("js/dom.js");
        Assert.Contains("export function statsStrip(", dom);
        Assert.Contains("'Refresh'", dom);
        Assert.Contains("export function liveIndicator(", dom);
        Assert.Contains("const live = liveIndicator({", dom);
        // #574: the Pool page shows the live indicator in its own state bar; the shell adds no "N in pool" strip.
        Assert.DoesNotContain("statsStrip({", Wwwroot("js/app.js"));
        Assert.Contains("liveIndicator({ every: EVERY_S", Wwwroot("js/pool.js"));
    }

    [Fact]
    public void Tab_bar_is_exactly_Inbox_Tasks_Pipeline_Pool_Automations_Knowledge_Decisions_Settings_in_order()
    {
        var js = Wwwroot("js/app.js");
        var block = Regex.Match(js, @"const TABS = \[(.*?)\];", RegexOptions.Singleline).Groups[1].Value;
        var labels = Regex.Matches(block, @"\['(\w+)', '([^']+)'").Select(m => m.Groups[2].Value).ToArray();
        Assert.Equal(new[] { "Inbox", "Tasks", "Pipeline", "Pool", "Automations", "Knowledge", "Decisions", "Settings" }, labels);
    }

    [Fact]
    public void A_project_address_without_a_tab_lands_on_Inbox()
    {
        Assert.Contains("tab: parts[2] || 'inbox'", Wwwroot("js/routes.js"));
        Assert.Contains("let lastTab = 'inbox'", Wwwroot("js/app.js"));
    }

    [Fact]
    public void The_old_needs_address_still_routes_to_its_page_and_run_addresses_redirect()
    {
        var js = Wwwroot("js/app.js");
        Assert.Contains("const LEGACY = { needs: needs }", js);
        Assert.Contains("const page = projectPage(r.tab);", js);
        Assert.Contains("isOldRuns(r.tab)", js); // D-056: the Runs pages are gone
    }

    [Fact]
    public void Inbox_lists_questions_and_parked_tasks_from_the_inbox_api()
    {
        var js = Wwwroot("js/inbox.js");
        Assert.Contains("/inbox`", js);
        Assert.Contains("/inbox/answered?all=true`", js);
        Assert.Contains("/pool/parked/", js);
        Assert.Contains("'Retry with a note'", js);
        Assert.Contains("Nothing waits for you", js);
        Assert.Contains("class: 'inbox', 'data-page': 'inbox'", js);
        Assert.DoesNotContain("content comes later", js);
        Assert.Contains("/inbox`", Wwwroot("js/app.js"));
    }

    [Fact]
    public void Inbox_uses_the_two_group_layout_and_highlights_the_open_question()
    {
        var css = Wwwroot("app.css");
        Assert.Contains(".inbox-cols { display: grid; grid-template-columns: minmax(0, 1.6fr) minmax(0, 1fr)", css);
        Assert.Contains(".inbox .w-row.open { background: var(--q-bg)", css);
        Assert.Contains(".inbox .w-title { font-weight: 600; min-width: 0; flex: 1 1 auto; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }", css);
        Assert.DoesNotContain(".inbox-card", css);
    }

    [Fact]
    public void Css_defines_left_col_340px_and_the_shared_layout_class()
    {
        var css = Wwwroot("app.css");
        Assert.Matches(@"--left-col:\s*340px", css);
        Assert.Matches(@"\.app-layout\s*\{[^}]*grid-template-columns:\s*var\(--left-col\)\s+minmax\(0,\s*1fr\)", css);
        Assert.Matches(@"@media \(max-width: 760px\)\s*\{[^@]*\.app-right\s*\{[^}]*position: static", css);
    }

    [Fact]
    public void Shell_reserves_no_empty_left_column_and_pages_draw_their_own_layout()
    {
        var js = Wwwroot("js/app.js");
        Assert.DoesNotContain("LAYOUT", js);
        Assert.DoesNotContain("class: 'app-layout'", js);
        Assert.DoesNotContain("class: 'app-left'", js);
        Assert.Contains("view: stage", js);
        Assert.Contains("class: 'pool-page'", Wwwroot("js/pool.js"));
        Assert.Contains("class: 'app-layout tasks-layout'", Wwwroot("js/tasks.js"));
    }

    [Fact]
    public void Tasks_tab_keeps_the_list_left_and_shows_the_selected_task_right()
    {
        var js = Wwwroot("js/tasks.js");
        var css = Wwwroot("app.css");
        Assert.Contains("h('div', { class: 'app-layout tasks-layout', 'data-page': 'tasks' }, left, right)", js);
        Assert.Contains("class: 'app-left stack', 'data-part': 'task-list'", js);
        Assert.Contains("class: 'app-right open', 'data-part': 'task-detail'", js);
        Assert.Contains("renderList({ ...ctx, view: left, head: top }", js);
        // The right side is the shared detail panel (D-036), opened on the Task tab once a task is opened (task 436):
        // without one the table takes the page and no task is picked for the person.
        Assert.Contains("renderTaskPanel({ ...ctx, view: box }", js);
        Assert.Contains("layout.classList.toggle('has-detail', !!sel.id)", js);
        Assert.DoesNotContain("sel.id = String(data.items[0].id)", js);
        Assert.DoesNotContain("sel.id = String(tree[0].id)", js);
        Assert.DoesNotContain("All tasks", js);
        Assert.Matches(@"\.tasks-layout\s*\{[^}]*var\(--left-col\)\s+minmax\(0,\s*1fr\)", css);
    }

    [Fact]
    public void Pool_and_tasks_collapse_to_one_column_without_overflow_at_800px_and_fill_two_at_1400px()
    {
        var css = Wwwroot("app.css");
        Assert.Matches(@"@media \(max-width: 900px\)\s*\{[^@]*\.pool-layout,\s*\.tasks-layout\s*\{\s*grid-template-columns:\s*minmax\(0,\s*1fr\)", css);
        Assert.Matches(@"\.pool-layout \.app-right,\s*\.tasks-layout \.app-right\s*\{[^}]*position: static[^}]*transform: none", css);
        Assert.Contains("overflow-x: hidden", css);
        // Above 900px the left column is a fixed width and the right one takes all the rest, so no gap is left.
        Assert.Matches(@"\.tasks-layout\s*\{[^}]*var\(--left-col\)\s+minmax\(0,\s*1fr\)", css);
        Assert.Matches(@"\.pool-layout\s*\{[^}]*var\(--left-col\)\s+minmax\(0,\s*1fr\)", css);
    }

    [Fact]
    public void Pipeline_page_has_one_layout_with_chips_left_and_detail_or_hint_right()
    {
        var js = Wwwroot("js/pipeline.js");
        var css = Wwwroot("app.css");
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(js, "class: 'app-layout'"));
        Assert.DoesNotContain("app-right open' }, h('div', { class: 'app-layout'", js);
        Assert.Contains("h('div', { class: 'pipeline-page' }, filterBar,", js);
        Assert.Contains("h('div', { class: 'app-left' }, list)", js);
        Assert.Contains("'Select a task'", js);
        Assert.DoesNotContain("Waiting for a person", js);
        Assert.DoesNotContain("waitingPanel", js);
        // The owner removed the Inbox and Runs links and the Refresh button: the page reads itself (D-047).
        Assert.DoesNotContain("link(key, 'inbox') }, 'Inbox'", js);
        Assert.DoesNotContain("link(key, 'runs') }, 'Runs'", js);
        Assert.Contains("liveIndicator({ every: 10", js);
        Assert.Contains("class: 'filters pipeline-filters'", js);
        Assert.Matches(@"\.pipeline-filters\s*\{[^}]*flex-wrap: wrap", css);
        Assert.DoesNotMatch(@"\.pipeline-filters\s*\{[^}]*overflow", css);
        Assert.DoesNotContain("pipeline-list\"]", css);
    }

    [Fact]
    public void Pages_scroll_as_one_document_with_no_inner_scroll_containers()
    {
        var css = Wwwroot("app.css");
        // Only code and log blocks (pre) may scroll inside themselves; no other rule may set overflow auto/scroll.
        // The one exception is the body of the pool settings modal (#618): a modal is fixed over the page, so on a short
        // or 375px screen the page cannot scroll it; its own body scrolls between the fixed header and the Save row.
        // Task 213: a file block of the Changed lines section (.lc-file) scrolls long diff lines sideways inside itself.
        foreach (var rule in Regex.Matches(css, @"([^{}]+)\{([^{}]*)\}").Select(m => (Sel: m.Groups[1].Value.Trim(), Body: m.Groups[2].Value)))
        {
            if (Regex.IsMatch(rule.Body, @"overflow(-x|-y)?:\s*(auto|scroll)"))
                Assert.True(rule.Sel is "pre" or ".pool-dlg-body" or ".lc-file", "inner scroll on: " + rule.Sel);
        }
        Assert.DoesNotMatch(@"max-height:\s*calc\(100vh", css);
        Assert.Matches(@"\.tabs\s*\{[^}]*flex-wrap: wrap", css);
        Assert.Matches(@"\.app-right > \.is-sticky\s*\{[^}]*position: sticky", css);
        Assert.Contains("keepStickyFit", Wwwroot("js/pipeline.js"));
    }

    [Fact]
    public void Left_column_is_filled_and_never_hidden_as_empty()
    {
        var js = Wwwroot("js/app.js");
        var css = Wwwroot("app.css");
        Assert.DoesNotContain("function leftColumn(", js);
        Assert.DoesNotContain("app-links", js);
        Assert.DoesNotContain("app-links", css);
        Assert.DoesNotContain(":empty", css);
    }

    [Fact]
    public void Phone_width_never_covers_the_page_with_a_drawer()
    {
        var css = Wwwroot("app.css");
        Assert.DoesNotMatch(@"\.app-right[^{]*\{[^}]*position: fixed", css);
        Assert.Matches(@"\.drawer-open,\s*\.drawer-close\s*\{\s*display:\s*none", css);
    }

    [Fact]
    public void Phone_block_puts_the_header_controls_on_their_own_row_and_wraps_the_tabs()
    {
        // D-050: at phone width the brand sits on the first row and the controls (project, Autopilot mode, theme,
        // Feedback) on a full-width second row, with the 16px side padding; nothing scrolls sideways.
        var css = Wwwroot("app.css");
        var blocks = Regex.Matches(css, @"@media \(max-width: 640px\) \{(.*?)\n\}", RegexOptions.Singleline)
            .Select(m => m.Groups[1].Value).ToArray();
        var block = Assert.Single(blocks, b => b.Contains(".topbar {") && b.Contains("--page-pad"));
        Assert.Matches(@"--page-pad:\s*16px", block);
        Assert.Matches(@"\.topbar-end \{[^}]*margin-left: auto", css); // task 662: one row with the brand
        Assert.Matches(@"\.tabs\s*\{[^}]*flex-wrap:\s*wrap", block);
        Assert.Matches(@"\.tabs a\s*\{[^}]*flex-shrink:\s*0[^}]*white-space:\s*nowrap", block);
    }

    [Fact]
    public void Legacy_lookup_ignores_inherited_object_keys()
    {
        // The page decision lives in routes.js and checks plain lists, so keys such as "constructor" are not found
        // (NotFoundRouteTests runs this in Node); app.js only looks LEGACY up with a page that decision returned.
        var js = Wwwroot("js/app.js");
        Assert.Contains("LEGACY_IDS.includes(tab)", Wwwroot("js/routes.js"));
        Assert.Contains("const page = projectPage(r.tab);", js);
        Assert.DoesNotContain("LEGACY[r.tab] ?", js);
        Assert.DoesNotContain("LEGACY[page] ?", js);
    }
}
