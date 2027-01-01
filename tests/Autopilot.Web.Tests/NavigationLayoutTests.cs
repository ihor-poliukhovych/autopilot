using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>
/// The shell, the tab bar, the routes and the page layouts. The real modules (app.js, routes.js, dom.js, inbox.js, tasks.js,
/// pipeline.js, pool.js) run in the shared Node process against the fake browser of js/page-env.mjs, and a test asserts on
/// what they draw and return. Style rules are read from the parsed sheet (CssSheet), not searched as text.
/// </summary>
public sealed class NavigationLayoutTests : IClassFixture<NodeRunner>
{
    private readonly NodeRunner node;

    public NavigationLayoutTests(NodeRunner node) => this.node = node;

    /// <summary>
    /// Starts the real app.js (the shell) on an address and runs the body when its first route has drawn. In scope: e (the fake
    /// browser), view (the page area), tabs (the tab bar element), text, out.
    /// </summary>
    private JsonElement? Shell(string hash, string body)
    {
        var script = $$"""
            const env = await import('{{NodeRunner.TestFile("js/page-env.mjs")}}');
            const known = (method, path) => {
              if (method !== 'GET') return undefined;
              if (path === '/state') return { projects: [{ key: 'demo', displayName: 'Demo' }], build: 'b1' };
              if (path === '/pauses') return [];
              if (path === '/update') return { current: { display: '1.0.0 (abc1234)' }, latest: null };
              if (path === '/projects/demo/inbox' || path === '/projects/demo/inbox/answered') return [];
              if (path === '/projects/demo/runs') return { jobs: [], runs: [] };
              if (path === '/projects/demo/runs/7') return { run: { workItemId: '42' } };
              return undefined;
            };
            const e = env.install({ routes: [known, env.tasksRoutes({ key: 'demo' }), env.poolRoutes()], hash: '{{hash}}' });
            await import('{{NodeRunner.Wwwroot("js/app.js")}}?shell=' + Math.random());
            for (let i = 0; i < 4; i++) await e.settle();
            const view = e.document.getElementById('view');
            const tabs = e.document.getElementById('tabs');
            const text = el => el.textContent.replace(/\s+/g, ' ').trim();
            const out = {};
            {{body}}
            console.log(JSON.stringify(out));
            """;
        return node.RunJson(script);
    }

    /// <summary>Runs a page module of its own (render is called with the key "demo") and then the body.</summary>
    private JsonElement? PageOf(string module, string body, string rest = "[]", string routes = "")
    {
        var script = $$"""
            const env = await import('{{NodeRunner.TestFile("js/page-env.mjs")}}');
            const extra = {{(routes.Length == 0 ? "() => undefined" : routes)}};
            const e = env.install({ routes: [extra, env.tasksRoutes({ key: 'demo' }), env.poolRoutes()] });
            const page = await import('{{NodeRunner.Wwwroot("js/" + module)}}');
            const view = e.element('div');
            const stop = await page.render({ view, key: 'demo', rest: {{rest}}, project: {}, state: {}, go() {}, refreshState() {} });
            await e.settle();
            const text = el => el.textContent.replace(/\s+/g, ' ').trim();
            const out = {};
            {{body}}
            if (typeof stop === 'function') stop();
            console.log(JSON.stringify(out));
            """;
        return node.RunJson(script);
    }

    [Fact]
    public void Page_column_token_exists_and_header_tabs_and_main_use_it_without_fixed_widths()
    {
        var css = CssSheet.Load();
        Assert.Equal("1440px", css.Value(":root", "--page-max"));
        Assert.Equal("340px", css.Value(":root", "--left-col"));
        foreach (var sel in new[] { ".topbar", ".tabs", "main" })
        {
            var rule = Assert.Single(css.For(sel), r => r.Get("max-width") is not null);
            Assert.Equal("var(--page-max)", rule.Get("max-width"));
            Assert.Equal("auto", rule.Get("margin-inline"));
            // No fixed width, so the column shrinks below 1440px and never scrolls sideways at 1280, 1440 or 1920.
            Assert.DoesNotContain(rule.Declarations, d => d.Property is "width" or "min-width");
        }

        Assert.DoesNotContain(css.Rules.SelectMany(r => r.Declarations), d => d.Property is "width" or "min-width" && Regex.IsMatch(d.Value, @"^\d{4,}px"));
    }

    [Fact]
    public void Main_keeps_the_page_padding_and_the_stats_strip_is_34px()
    {
        var css = CssSheet.Load();
        Assert.Matches(@"^\S+ var\(--page-pad\)( \S+)?$", css.Value("main", "padding"));
        var strip = css.For(".stats-strip").ToList();
        Assert.Equal("34px", css.Value(".stats-strip", "height"));
        Assert.DoesNotContain(strip.SelectMany(r => r.Declarations), d => d.Property.StartsWith("overflow", StringComparison.Ordinal));
    }

    [Fact]
    public void Stats_strip_helper_is_exported_and_the_pool_view_has_its_own_live_indicator()
    {
        var r = Shell("#/p/demo/pool", """
            const dom = await import('{{DOM}}');
            out.exports = [typeof dom.statsStrip, typeof dom.liveIndicator];
            let reads = 0;
            const strip = dom.statsStrip({ counts: [['Open', 3], ['Done', 1]], onRefresh: async () => { reads++; return [['Open', 2]]; } });
            out.counts = text(strip.querySelector('.stats-counts'));
            out.refresh = text(strip.querySelector('button.refresh'));
            out.live = strip.querySelector('[data-part="live"]').getAttribute('data-state');
            await strip.querySelector('button.refresh').click();
            out.afterRefresh = [reads, text(strip.querySelector('.stats-counts'))];
            const timers = e.intervals.filter(t => t.live).length;
            strip.stop();
            out.timerStopped = timers - e.intervals.filter(t => t.live).length;
            // #574: the shell adds no "N in pool" strip; the Pool page puts its own live indicator in the header slot.
            out.shellStrips = view.querySelectorAll('.stats-strip').length;
            out.slot = e.document.getElementById('header-live').querySelectorAll('[data-part="live"]').length;
            out.poolEvery = e.intervals.filter(t => t.live && t.ms === 10000).length;
            """.Replace("{{DOM}}", NodeRunner.Wwwroot("js/dom.js")));
        if (r is null) return;
        var o = r.Value;
        Assert.Equal("""["function","function"]""", o.GetProperty("exports").GetRawText());
        Assert.Equal("3 Open1 Done", o.GetProperty("counts").GetString());
        Assert.Equal("Refresh", o.GetProperty("refresh").GetString());
        Assert.Equal("ok", o.GetProperty("live").GetString());
        Assert.Equal("""[1,"2 Open"]""", o.GetProperty("afterRefresh").GetRawText());
        Assert.Equal(1, o.GetProperty("timerStopped").GetInt32());
        Assert.Equal(0, o.GetProperty("shellStrips").GetInt32());
        Assert.Equal(1, o.GetProperty("slot").GetInt32());
        Assert.True(o.GetProperty("poolEvery").GetInt32() >= 1);
    }

    [Fact]
    public void Tab_bar_is_exactly_Inbox_Tasks_Pipeline_Pool_Automations_Knowledge_Settings_in_order()
    {
        var r = Shell("#/p/demo/pool", """
            out.links = tabs.querySelectorAll('a').map(a => [text(a), a.getAttribute('href')]);
            out.current = tabs.querySelectorAll('[aria-current="page"]').map(a => text(a));
            """);
        if (r is null) return;
        var links = r.Value.GetProperty("links").EnumerateArray().Select(a => (a[0].GetString(), a[1].GetString())).ToArray();
        Assert.Equal(
            new[] { "Inbox", "Tasks", "Pipeline", "Pool", "Automations", "Knowledge", "Settings" },
            links.Select(l => l.Item1).ToArray());
        Assert.Equal(
            new[] { "inbox", "tasks", "pipeline", "pool", "automations", "knowledge", "settings" }.Select(t => "#/p/demo/" + t).ToArray(),
            links.Select(l => l.Item2).ToArray());
        Assert.Equal("""["Pool"]""", r.Value.GetProperty("current").GetRawText());
    }

    [Fact]
    public void A_project_address_without_a_tab_lands_on_Inbox()
    {
        var routes = Modules("""
            const routes = await import('{{ROUTES}}');
            out.route = routes.parseRoute('#/p/demo');
            out.slash = routes.parseRoute('#/p/demo/');
            out.page = routes.projectPage(out.route.tab);
            """.Replace("{{ROUTES}}", NodeRunner.Wwwroot("js/routes.js")));
        if (routes is null) return;
        Assert.Equal("inbox", routes.Value.GetProperty("route").GetProperty("tab").GetString());
        Assert.Equal("inbox", routes.Value.GetProperty("slash").GetProperty("tab").GetString());
        Assert.Equal("inbox", routes.Value.GetProperty("page").GetString());

        var r = Shell("#/p/demo", """
            out.current = tabs.querySelectorAll('[aria-current="page"]').map(a => text(a));
            out.title = e.document.title;
            out.inboxRequested = e.calls.includes('GET /projects/demo/inbox');
            out.page = view.querySelectorAll('[data-page="inbox"]').length;
            """);
        if (r is null) return;
        Assert.Equal("""["Inbox"]""", r.Value.GetProperty("current").GetRawText());
        Assert.StartsWith("Inbox", r.Value.GetProperty("title").GetString());
        Assert.True(r.Value.GetProperty("inboxRequested").GetBoolean());
        Assert.Equal(1, r.Value.GetProperty("page").GetInt32());
    }

    private JsonElement? Modules(string body)
    {
        var script = $$"""
            const env = await import('{{NodeRunner.TestFile("js/page-env.mjs")}}');
            const e = env.install({ routes: env.poolRoutes() });
            const text = el => el.textContent.replace(/\s+/g, ' ').trim();
            const out = {};
            {{body}}
            console.log(JSON.stringify(out));
            """;
        return node.RunJson(script);
    }

    [Fact]
    public void The_old_needs_address_still_routes_to_its_page_and_run_addresses_redirect()
    {
        var needs = Shell("#/p/demo/needs", """
            out.current = tabs.querySelectorAll('[aria-current="page"]').map(a => text(a));
            out.notFound = view.querySelectorAll('.not-found').length;
            out.title = e.document.title;
            """);
        if (needs is null) return;
        // The old address sits under the Inbox tab and is not a "page not found".
        Assert.Equal("""["Inbox"]""", needs.Value.GetProperty("current").GetRawText());
        Assert.Equal(0, needs.Value.GetProperty("notFound").GetInt32());
        Assert.StartsWith("Inbox", needs.Value.GetProperty("title").GetString());

        // D-056: the Runs pages are gone; a run address opens the run's task in the Pipeline panel.
        var run = Shell("#/p/demo/runs/7", "out.replaced = e.location.replaced; out.asked = e.calls.includes('GET /projects/demo/runs/7');");
        if (run is null) return;
        Assert.True(run.Value.GetProperty("asked").GetBoolean());
        Assert.Equal("#/p/demo/pipeline/42", run.Value.GetProperty("replaced").GetString());
        var bare = Shell("#/p/demo/runs", "out.replaced = e.location.replaced;");
        if (bare is null) return;
        Assert.Equal("#/p/demo/pipeline", bare.Value.GetProperty("replaced").GetString());
    }

    [Fact]
    public void Inbox_lists_questions_and_parked_tasks_from_the_inbox_api()
    {
        var parked = """
            (method, path, body, full) => {
              if (method === 'GET' && path === '/projects/demo/inbox') return [{ kind: 'parked', id: '5', title: 'Parked one', parkReason: 'needs a person', createdAt: new Date().toISOString() }];
              if (method === 'GET' && path === '/projects/demo/inbox/answered') return [];
              return undefined;
            }
            """;
        var r = PageOf("inbox.js", """
            out.root = [view.querySelector('.inbox').getAttribute('data-page'), view.querySelectorAll('.inbox-cols').length];
            out.requests = e.calls.filter(c => c.includes('/inbox'));
            out.row = text(view.querySelector('.w-row[data-kind="parked"]'));
            out.empty = text(view).includes('Nothing waits for you');
            out.later = text(view).includes('content comes later');
            // A note is needed first; then "Send back with a note" sends it for this task.
            const retry = view.querySelector('[data-action="retry-with-note"]');
            out.button = text(retry);
            await retry.click();
            out.sentWithoutNote = e.sent.length;
            const note = view.querySelector('[data-part="retry-note"]');
            note.value = 'try again'; note.fire('input');
            await retry.click();
            await e.settle();
            out.sent = e.sent;
            """, routes: parked);
        if (r is null) return;
        var o = r.Value;
        Assert.Equal("""["inbox",1]""", o.GetProperty("root").GetRawText());
        Assert.Contains("GET /projects/demo/inbox", o.GetProperty("requests").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("GET /projects/demo/inbox/answered", o.GetProperty("requests").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("Parked one", o.GetProperty("row").GetString());
        Assert.False(o.GetProperty("empty").GetBoolean());
        Assert.False(o.GetProperty("later").GetBoolean());
        Assert.Equal("Send back with a note", o.GetProperty("button").GetString());
        Assert.Equal(0, o.GetProperty("sentWithoutNote").GetInt32());
        var sent = Assert.Single(o.GetProperty("sent").EnumerateArray());
        Assert.Equal("/projects/demo/pool/parked/5/retry", sent.GetProperty("path").GetString());
        Assert.Equal("try again", sent.GetProperty("body").GetProperty("text").GetString());

        var empty = PageOf("inbox.js", "out.text = text(view); out.answered = e.calls.includes('GET /projects/demo/inbox/answered');", routes: """
            (method, path) => (method === 'GET' && path.startsWith('/projects/demo/inbox') ? [] : undefined)
            """);
        if (empty is null) return;
        Assert.Contains("Nothing waits for you", empty.Value.GetProperty("text").GetString());
        Assert.True(empty.Value.GetProperty("answered").GetBoolean());
    }

    [Fact]
    public void Inbox_uses_the_two_group_layout_and_highlights_the_open_question()
    {
        var css = CssSheet.Load();
        Assert.Equal("grid", css.Value(".inbox-cols", "display"));
        Assert.StartsWith("minmax(0, 1.6fr) minmax(0, 1fr)", css.Value(".inbox-cols", "grid-template-columns"));
        Assert.StartsWith("var(--q-bg)", css.Value(".inbox .w-row.open", "background"));
        var title = css.For(".inbox .w-title").Single();
        Assert.Equal("600", title.Get("font-weight"));
        Assert.Equal("0", title.Get("min-width"));
        Assert.Equal("1 1 auto", title.Get("flex"));
        Assert.Equal("nowrap", title.Get("white-space"));
        Assert.Equal("hidden", title.Get("overflow"));
        Assert.Equal("ellipsis", title.Get("text-overflow"));
        Assert.False(css.Where(s => s.Contains(".inbox-card", StringComparison.Ordinal)).Any());

        // The oldest question is the open one; the others stay closed.
        var questions = """
            (method, path) => {
              if (method !== 'GET') return undefined;
              if (path === '/projects/demo/inbox') return [
                { kind: 'question', id: '1', title: 'Old question', createdAt: '2026-12-01T10:00:00Z', question: 'Which?', options: [] },
                { kind: 'question', id: '2', title: 'New question', createdAt: '2026-12-05T10:00:00Z', question: 'Which?', options: [] }];
              if (path === '/projects/demo/inbox/answered') return [];
              return undefined;
            }
            """;
        var r = PageOf("inbox.js", "out.rows = view.querySelectorAll('.w-row').map(x => [x.getAttribute('data-id'), x.className.split(' ').includes('open')]);", routes: questions);
        if (r is null) return;
        Assert.Equal("""[["1",true],["2",false]]""", r.Value.GetProperty("rows").GetRawText());
    }

    [Fact]
    public void Css_defines_left_col_340px_and_the_shared_layout_class()
    {
        var css = CssSheet.Load();
        Assert.Equal("340px", css.Value(":root", "--left-col"));
        Assert.StartsWith("var(--left-col) minmax(0, 1fr)", css.Value(".app-layout", "grid-template-columns"));
        Assert.Equal("static", css.Value(".app-right", "position", "(max-width: 760px)"));
    }

    [Fact]
    public void Shell_reserves_no_empty_left_column_and_pages_draw_their_own_layout()
    {
        var pool = Shell("#/p/demo/pool", """
            out.shell = view.querySelectorAll('.app-layout, .app-left, .app-links').length;
            out.stage = view.children.length;
            out.pool = view.querySelectorAll('.pool-page').length;
            """);
        if (pool is null) return;
        Assert.Equal(0, pool.Value.GetProperty("shell").GetInt32());
        Assert.Equal(1, pool.Value.GetProperty("stage").GetInt32());
        Assert.Equal(1, pool.Value.GetProperty("pool").GetInt32());

        var tasks = Shell("#/p/demo/tasks", """
            const layout = view.querySelector('.tasks-layout');
            out.layout = [layout.className.split(' ').includes('app-layout'), layout.children.map(c => c.className.split(' ')[0]), view.querySelectorAll('.app-layout').length];
            """);
        if (tasks is null) return;
        Assert.Equal("""[true,["app-left","app-right"],1]""", tasks.Value.GetProperty("layout").GetRawText());
    }

    [Fact]
    public void Tasks_tab_keeps_the_list_left_and_shows_the_selected_task_right()
    {
        var r = PageOf("tasks.js", """
            const layout = view.querySelector('.tasks-layout');
            out.layout = [layout.getAttribute('data-page'), layout.children.map(c => c.getAttribute('data-part')), layout.className.includes('has-detail')];
            out.noPick = view.querySelectorAll('.pdetail').length;
            out.allTasks = text(view).includes('All tasks');
            out.rows = view.querySelectorAll('[data-part="task-list"] tr, [data-part="task-list"] li').length > 0;
            """);
        if (r is null) return;
        var o = r.Value;
        Assert.Equal("""["tasks",["task-list","task-detail"],false]""", o.GetProperty("layout").GetRawText());
        // Without an open task the table takes the page and no task is picked for the person.
        Assert.Equal(0, o.GetProperty("noPick").GetInt32());
        Assert.False(o.GetProperty("allTasks").GetBoolean());

        // The right side is the shared detail panel (D-036), opened once a task is opened.
        var open = PageOf("tasks.js", """
            const layout = view.querySelector('.tasks-layout');
            out.layout = [layout.className.includes('has-detail'), layout.children[1].className.split(' ').includes('open')];
            out.panel = view.querySelectorAll('.pdetail').length;
            out.title = text(view.querySelector('.pdetail-title'));
            """, "['2']");
        if (open is null) return;
        Assert.Equal("[true,true]", open.Value.GetProperty("layout").GetRawText());
        Assert.Equal(1, open.Value.GetProperty("panel").GetInt32());
        Assert.Equal("Task 2", open.Value.GetProperty("title").GetString());

        var css = CssSheet.Load();
        Assert.StartsWith("var(--left-col) minmax(0, 1fr)", css.Value(".tasks-layout", "grid-template-columns"));
    }

    [Fact]
    public void Pool_and_tasks_collapse_to_one_column_without_overflow_at_800px_and_fill_two_at_1400px()
    {
        var css = CssSheet.Load();
        Assert.StartsWith("minmax(0, 1fr)", css.Value(".pool-layout", "grid-template-columns", "(max-width: 900px)"));
        Assert.StartsWith("minmax(0, 1fr)", css.Value(".tasks-layout", "grid-template-columns", "(max-width: 900px)"));
        var stack = css.Rules.Where(r => r.Selectors.Contains(".pool-layout .app-right") && r.Selectors.Contains(".tasks-layout .app-right")).ToList();
        Assert.Contains(stack, r => r.Get("position") == "static" && r.Get("transform") == "none");
        Assert.Contains(css.Rules, r => r.Get("overflow-x") == "hidden");
        // Above 900px the left column is a fixed width and the right one takes all the rest, so no gap is left.
        Assert.StartsWith("var(--left-col) minmax(0, 1fr)", css.Value(".tasks-layout", "grid-template-columns"));
        Assert.StartsWith("var(--left-col) minmax(0, 1fr)", css.Value(".pool-layout", "grid-template-columns"));
    }

    [Fact]
    public void Pipeline_page_has_one_layout_with_chips_left_and_detail_or_hint_right()
    {
        var routes = """
            (method, path) => {
              if (method !== 'GET') return undefined;
              if (path === '/projects/demo/runs') return { jobs: [], runs: [] };
              if (path === '/projects/demo/inbox') return [];
              return undefined;
            }
            """;
        var r = PageOf("pipeline.js", """
            out.layouts = view.querySelectorAll('.app-layout').length;
            out.page = !!view.querySelector('.pipeline-page');
            out.left = view.querySelectorAll('.app-left').length;
            out.hint = text(view).includes('Select a task');
            out.waiting = ['Waiting for a person'].some(t => text(view).includes(t));
            // The owner removed the Inbox and Runs links and the Refresh button: the page reads itself (D-047).
            out.links = view.querySelectorAll('a').map(a => text(a)).filter(t => t === 'Inbox' || t === 'Runs');
            out.refreshButton = view.querySelectorAll('button').map(b => text(b)).filter(t => t === 'Refresh').length;
            out.every = e.intervals.filter(t => t.live).map(t => t.ms);
            const filters = view.querySelector('.filters.pipeline-filters');
            out.filters = !!filters;
            """, routes: routes);
        if (r is null) return;
        var o = r.Value;
        Assert.Equal(1, o.GetProperty("layouts").GetInt32());
        Assert.True(o.GetProperty("page").GetBoolean());
        Assert.Equal(1, o.GetProperty("left").GetInt32());
        Assert.True(o.GetProperty("hint").GetBoolean());
        Assert.False(o.GetProperty("waiting").GetBoolean());
        Assert.Equal(0, o.GetProperty("links").GetArrayLength());
        Assert.Equal(0, o.GetProperty("refreshButton").GetInt32());
        Assert.Contains(10000, o.GetProperty("every").EnumerateArray().Select(x => x.GetInt32()));
        Assert.True(o.GetProperty("filters").GetBoolean());

        var css = CssSheet.Load();
        Assert.Equal("wrap", css.Value(".pipeline-filters", "flex-wrap"));
        Assert.DoesNotContain(css.For(".pipeline-filters").SelectMany(x => x.Declarations), d => d.Property.StartsWith("overflow", StringComparison.Ordinal));
        Assert.False(css.Where(s => s.Contains("pipeline-list", StringComparison.Ordinal)).Any());
    }

    [Fact]
    public void Pages_scroll_as_one_document_with_no_inner_scroll_containers()
    {
        var css = CssSheet.Load();
        // Only code and log blocks (pre) may scroll inside themselves; no other rule may set overflow auto/scroll.
        // The one exception is the body of the pool settings modal (#618): a modal is fixed over the page, so on a short
        // or 375px screen the page cannot scroll it; its own body scrolls between the fixed header and the Save row.
        // Task 213: a file block of the Changed lines section (.lc-file) scrolls long diff lines sideways inside itself.
        // Task 675: the result list of the Ctrl+K command palette (.cp-list) is a modal like that: the dialog is fixed over the page.
        // Task 845: on a phone the three tabs of the detail panel (.rp .ptabs) scroll sideways instead of wrapping or dropping one.
        // Knowledge merge review: one side of the merge (.kb-merge-side) is a capped text block that scrolls inside itself, like a log block.
        // Task 1069: the funnel table (.pool-insights .funnel-wrap) scrolls sideways inside itself on a phone.
        // Task 1418: a wide table of a description or comment (.md-table-wrap) scrolls sideways inside its own box, never the page.
        // Task 1420: the drawing of the enlarged repository file (.rf-stage) is in a window fixed over the page, like the pool modal body.
        var allowed = new[] { "pre", ".pool-dlg-body", ".lc-file", ".cp-list", ".rp .ptabs", ".kb-merge-side", ".pool-insights .funnel-wrap", ".md-table-wrap", ".rf-stage" };
        foreach (var rule in css.Rules.Where(r => r.Declarations.Any(d => d.Property is "overflow" or "overflow-x" or "overflow-y" && d.Value is "auto" or "scroll")))
        {
            Assert.All(rule.Selectors, s => Assert.True(allowed.Contains(s), "inner scroll on: " + s));
        }

        Assert.DoesNotContain(css.Rules.SelectMany(r => r.Declarations), d => d.Property == "max-height" && d.Value.StartsWith("calc(100vh", StringComparison.Ordinal));
        Assert.Equal("wrap", css.Value(".tabs", "flex-wrap"));
        Assert.Equal("sticky", css.Value(".app-right > .is-sticky", "position"));

        // The detail panel sticks only while it fits the window; otherwise it scrolls with the page.
        var r = Modules($$"""
            const dom = await import('{{NodeRunner.Wwwroot("js/dom.js")}}');
            const fits = e.element('div'); fits.offsetHeight = 300;
            const tall = e.element('div'); tall.offsetHeight = 2000;
            dom.keepStickyFit(fits); dom.keepStickyFit(tall);
            out.sticky = [fits.className.includes('is-sticky'), tall.className.includes('is-sticky')];
            """);
        if (r is null) return;
        Assert.Equal("[true,false]", r.Value.GetProperty("sticky").GetRawText());
    }

    [Fact]
    public void Left_column_is_filled_and_never_hidden_as_empty()
    {
        var css = CssSheet.Load();
        Assert.False(css.Where(s => s.Contains("app-links", StringComparison.Ordinal)).Any());
        Assert.False(css.Where(s => s.Contains(":empty", StringComparison.Ordinal)).Any());
        var r = Shell("#/p/demo/pipeline", "out.shell = view.querySelectorAll('.app-links').length; out.left = view.querySelectorAll('.app-left').length; out.leftChildren = view.querySelector('.app-left').children.length;");
        if (r is null) return;
        Assert.Equal(0, r.Value.GetProperty("shell").GetInt32());
        Assert.Equal(1, r.Value.GetProperty("left").GetInt32());
        Assert.True(r.Value.GetProperty("leftChildren").GetInt32() > 0);
    }

    [Fact]
    public void Phone_width_never_covers_the_page_with_a_drawer()
    {
        var css = CssSheet.Load();
        Assert.DoesNotContain(css.Where(s => s.Contains(".app-right", StringComparison.Ordinal)), r => r.Get("position") == "fixed");
        Assert.Equal("none", css.Value(".drawer-open", "display"));
        Assert.Equal("none", css.Value(".drawer-close", "display"));
    }

    [Fact]
    public void Phone_block_puts_the_header_controls_on_their_own_row_and_wraps_the_tabs()
    {
        // D-050: at phone width the brand sits on the first row and the controls (project, Autopilot mode, theme,
        // Feedback) on a full-width second row, with the 16px side padding; nothing scrolls sideways.
        var css = CssSheet.Load();
        const string phone = "(max-width: 640px)";
        Assert.Equal("16px", css.Value(":root", "--page-pad", phone));
        Assert.True(css.Has(".topbar", phone));
        Assert.Equal("auto", css.Value(".topbar-end", "margin-left")); // task 662: one row with the brand
        Assert.Equal("wrap", css.Value(".tabs", "flex-wrap", phone));
        Assert.Equal("0", css.Value(".tabs a", "flex-shrink", phone));
        Assert.Equal("nowrap", css.Value(".tabs a", "white-space", phone));
    }

    [Fact]
    public void Legacy_lookup_ignores_inherited_object_keys()
    {
        // The page decision lives in routes.js and checks plain lists, so keys such as "constructor" are not found;
        // app.js only looks LEGACY up with a page that decision returned.
        var routes = Modules($$"""
            const routes = await import('{{NodeRunner.Wwwroot("js/routes.js")}}');
            out.pages = ['constructor', '__proto__', 'toString', 'hasOwnProperty', 'needs', 'pool', 'runs'].map(t => routes.projectPage(t));
            """);
        if (routes is null) return;
        Assert.Equal("""["not-found","not-found","not-found","not-found","needs","pool","not-found"]""", routes.Value.GetProperty("pages").GetRawText());

        var r = Shell("#/p/demo/constructor", "out.notFound = text(view.querySelector('.not-found')); out.current = tabs.querySelectorAll('[aria-current=\"page\"]').length;");
        if (r is null) return;
        Assert.Contains("Page not found", r.Value.GetProperty("notFound").GetString());
        Assert.Equal(0, r.Value.GetProperty("current").GetInt32());
    }
}
