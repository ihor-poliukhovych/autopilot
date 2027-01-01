using System.Net;
using System.Text.Json;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>
/// Task 927: the Pipeline page can show finished work. The server lists closed tasks only for State "closed" (the open
/// list stays as it was), and the page reads them only when that state is chosen, read only.
/// </summary>
public sealed class PipelineClosedTasksTests : IClassFixture<NodeRunner>
{
    private readonly NodeRunner node;

    public PipelineClosedTasksTests(NodeRunner node) => this.node = node;

    private static string Tasks() => "/api/projects/demo/tasks";

    [Fact]
    public async Task The_closed_state_lists_closed_tasks_with_their_pipeline_steps_and_the_default_list_stays_open_only()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var open = tasks.Add("Still open");
        var old = tasks.Add("Closed first");
        var recent = tasks.Add("Closed last");
        tasks.Close(old.Number);
        tasks.Close(recent.Number);

        var (_, defaults) = await ui.GetAsync(Tasks());
        var (status, closed) = await ui.GetAsync(Tasks() + "?state=closed");

        Assert.Equal([open.Id], defaults.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()));
        Assert.Equal(HttpStatusCode.OK, status);
        var ids = closed.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).ToList();
        Assert.Equal([recent.Id, old.Id], ids); // most recently closed first
        Assert.Equal(2, closed.GetProperty("total").GetInt32());
        foreach (var id in ids)
        {
            var dots = closed.GetProperty("cards").GetProperty(id!).GetProperty("dots").EnumerateArray().ToList();
            Assert.NotEmpty(dots);
            // Closed with no merge: no step is green, Done included.
            Assert.All(dots, d => Assert.Equal("skipped", d.GetProperty("state").GetString()!.ToLowerInvariant()));
            Assert.Equal("closed", closed.GetProperty("items").EnumerateArray().First(i => i.GetProperty("id").GetString() == id).GetProperty("state").GetString());
        }
    }

    [Fact]
    public async Task The_closed_list_is_capped_to_the_most_recent_and_can_be_searched()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        for (var i = 1; i <= TaskQuery.ClosedPageSize + 3; i++)
        {
            tasks.Close(tasks.Add(i == 1 ? "Findable oldest" : $"Task {i}").Number);
        }

        var (_, capped) = await ui.GetAsync(Tasks() + "?state=closed");
        var (_, found) = await ui.GetAsync(Tasks() + "?state=closed&q=findable");

        Assert.Equal(TaskQuery.ClosedPageSize, capped.GetProperty("items").GetArrayLength());
        Assert.Equal(TaskQuery.ClosedPageSize + 3, capped.GetProperty("total").GetInt32());
        Assert.DoesNotContain(capped.GetProperty("items").EnumerateArray(), i => i.GetProperty("title").GetString() == "Findable oldest");
        Assert.Equal("Findable oldest", Assert.Single(found.GetProperty("items").EnumerateArray()).GetProperty("title").GetString());
    }

    private const string Routes = """
        (method, path, body, full) => {
          if (method !== 'GET') return undefined;
          if (path === '/projects/demo/runs') return { jobs: [], runs: [] };
          if (path === '/projects/demo/inbox') return [];
          const card = (done, outside = false, due = false) => ({ dots: [{ step: 'Build', id: 'build', state: 'done' }, { step: 'Done', id: 'done', state: done }], stages: [{ step: 'Build', id: 'build', state: 'done', subSteps: [] }, { step: 'Done', id: 'done', state: done, subSteps: [] }],
            detail: { meta: [], result: 'merged', note: '-' }, outsideAutopilot: outside, actionDue: due, actionLabel: due ? 'Verify on dev' : null, labels: [] });
          const open = { id: '1', title: 'Open one', state: 'open', triage: null, lastRun: null, inPool: false };
          const done = { id: '2', title: 'Finished two', state: 'closed', triage: null, lastRun: null, inPool: false };
          const bare = { id: '3', title: 'Closed outside the pool', state: 'closed', triage: null, lastRun: null, inPool: false };
          const list = (items, cards) => ({ page: 1, pageSize: 50, total: items.length, items, cards, counts: { all: items.length, needsHuman: 0, agentReady: 0, notTriaged: 0, stale: 0 },
            status: { busy: false, owner: 'x' }, triageJobs: {}, activeJobs: {}, localTasks: true, legacyTaskFiles: false });
          if (full === '/projects/demo/tasks?state=closed&pageSize=1') return { ...list([done], { 2: card('done', false, true) }), total: 2 };
          if (full === '/projects/demo/tasks?state=closed&q=2&pageSize=200') return list([done], { 2: card('done', false, true) });
          if (full === '/projects/demo/tasks?state=closed') { globalThis.closedReads = (globalThis.closedReads || 0) + 1; return list([done, bare], { 2: card('done', false, true), 3: card('done', true, true) }); }
          if (full === '/projects/demo/tasks') return list([open], { 1: card('pending') });
          if (path === '/projects/demo/tasks/2/steps') return { log: [], questions: [], cost: null, regressions: 0, models: [] };
          return undefined;
        }
        """;

    private JsonElement? Page(string rest, string body, string? routes = null) => node.RunJson($$"""
        const env = await import('{{NodeRunner.TestFile("js/page-env.mjs")}}');
        const e = env.install({ routes: [{{routes ?? Routes}}, env.tasksRoutes({ key: 'demo' }), env.poolRoutes()] });
        const page = await import('{{NodeRunner.Wwwroot("js/pipeline.js")}}');
        const view = e.element('div');
        const stop = await page.render({ view, key: 'demo', rest: {{rest}}, project: {}, state: {}, go() {}, refreshState() {} });
        await e.settle();
        const text = el => el.textContent.replace(/\s+/g, ' ').trim();
        const rows = () => view.querySelectorAll('[role="row"]').map(r => r.getAttribute('data-id')).filter(Boolean);
        const out = {};
        const tick = async (value, on) => {
          const box = view.querySelector('[data-filter="state"]').querySelectorAll('input').find(i => i.value === value);
          box.checked = on;
          box.fire('change');
          for (let i = 0; i < 4; i++) await e.settle();
        };
        const pickClosed = async () => { await tick('closed', true); await tick('open', false); };
        const pickAll = async () => {
          const all = view.querySelector('[data-filter="state"]').querySelector('.all input');
          all.checked = true;
          all.fire('change');
          for (let i = 0; i < 4; i++) await e.settle();
        };
        {{body}}
        if (typeof stop === 'function') stop();
        console.log(JSON.stringify(out));
        """);

    // The router is added first and the event's own flag says nothing afterwards, as in a browser.
    [Fact]
    public void The_router_runs_after_the_handlers_of_a_page_and_not_at_all_when_one_of_them_stopped_the_event()
    {
        var r = Page("[]", $$"""
            const { routeLast } = await import('{{NodeRunner.Wwwroot("js/dom.js")}}');
            const { leaveGuard } = await import('{{NodeRunner.Wwwroot("js/taskedit-guard.js")}}');
            const win = Object.assign(new EventTarget(), { location: { hash: '#/a' } });
            let routed = 0, asked = 0, stay = true;
            routeLast(() => { routed++; }, win);
            const change = () => Object.defineProperty(new Event('hashchange'), 'cancelBubble', { get: () => false });
            const go = async hash => { win.location.hash = hash; win.dispatchEvent(change()); await new Promise(f => setTimeout(f, 20)); };
            await go('#/b');
            out.plain = routed;
            const off = leaveGuard({ isDirty: () => true }, { win, confirm: () => { asked++; return !stay; } });
            await go('#/c');
            out.stayed = [routed, asked, win.location.hash];
            win.dispatchEvent(change()); // the browser reports the restored address
            await new Promise(f => setTimeout(f, 20));
            stay = false;
            await go('#/d');
            out.left = [routed, asked];
            off();
            // A task opened from a direct link: moving to another task adds no entry, and the way back shows the list.
            globalThis.matchMedia = () => ({ matches: true });
            let pushes = 0, backs = 0, lists = 0;
            globalThis.location = { hash: '#/p/demo/pipeline/5/task' };
            globalThis.history = { pushState: () => { pushes++; }, replaceState: (a, b, hash) => { globalThis.location.hash = hash; }, back: () => { backs++; } };
            const nav = page.listNavigation({ listHash: '#/p/demo/pipeline', onList: () => { lists++; } });
            nav.open('#/p/demo/pipeline/6/task', '6');
            nav.back();
            out.direct = [pushes, backs, lists];
            """);
        if (r is not { } o) return;
        Assert.Equal(1, o.GetProperty("plain").GetInt32());
        Assert.Equal("""[1,1,"#/b"]""", o.GetProperty("stayed").GetRawText());
        Assert.Equal("[2,2]", o.GetProperty("left").GetRawText());
        Assert.Equal("[0,0,1]", o.GetProperty("direct").GetRawText());
    }

    [Fact]
    public void At_a_narrow_width_an_open_task_hides_the_list_and_every_way_back_shows_it_once_with_the_focus_on_its_row()
    {
        var r = Page("[]", """
            globalThis.matchMedia = () => ({ matches: true });
            const entries = ['#/p/demo/pipeline'], scrolls = [], heard = [];
            let backs = 0;
            globalThis.location = { hash: entries[0] };
            globalThis.scrollY = 300; globalThis.scrollTo = (x, y) => scrolls.push(y);
            globalThis.addEventListener = (t, fn) => heard.push(fn);
            globalThis.removeEventListener = (t, fn) => heard.splice(heard.indexOf(fn), 1);
            globalThis.history = { pushState: (a, b, hash) => { entries.push(hash); globalThis.location.hash = hash; },
              replaceState: (a, b, hash) => { entries[entries.length - 1] = hash; globalThis.location.hash = hash; }, back: () => { backs++; } };
            const arrive = async () => { entries.pop(); globalThis.location.hash = entries.at(-1); for (const fn of [...heard]) fn({ stopImmediatePropagation() {} }); for (let i = 0; i < 4; i++) await e.settle(); };
            out.steps = [];
            for (const way of ['[data-action="all-tasks"]', '[data-action="close-panel"]']) {
              view.querySelector('[data-id="1"]').fire('click');
              for (let i = 0; i < 4; i++) await e.settle();
              const open = { page: view.querySelector('.pipeline-page').className, entries: entries.length, focus: document.activeElement?.getAttribute('data-action') };
              backs = 0;
              view.querySelector(way).fire('click'); view.querySelector(way).fire('click');
              await arrive();
              out.steps.push({ open, page: view.querySelector('.pipeline-page').className, entries: entries.length, backs, focus: document.activeElement?.getAttribute('data-id'), rows: rows(), heard: heard.length, scroll: scrolls.at(-1) });
            }
            """);
        if (r is not { } o) return;
        Assert.All(o.GetProperty("steps").EnumerateArray(), s =>
        {
            Assert.Equal("""{"page":"pipeline-page pipe-open","entries":2,"focus":"all-tasks"}""", s.GetProperty("open").GetRawText());
            Assert.Equal("pipeline-page", s.GetProperty("page").GetString());
            Assert.Equal(1, s.GetProperty("entries").GetInt32());
            Assert.Equal(1, s.GetProperty("backs").GetInt32());
            Assert.Equal("1", s.GetProperty("focus").GetString());
            Assert.Equal(["1"], s.GetProperty("rows").EnumerateArray().Select(x => x.GetString()));
            Assert.Equal(0, s.GetProperty("heard").GetInt32());
            Assert.Equal(300, s.GetProperty("scroll").GetInt32());
        });
    }

    [Fact]
    public void The_Pipeline_page_opens_on_the_open_tasks_and_counts_them_against_all()
    {
        var r = Page("[]", """
            out.rows = rows();
            out.reads = globalThis.closedReads || 0;
            out.shown = text(view.querySelector('.shown'));
            out.chip = text(view.querySelector('[data-filter="state"] .dd-value'));
            out.stats = text(view.querySelector('[data-part="pipeline-stats"]'));
            """);
        if (r is not { } o) return;
        Assert.Equal(["1"], o.GetProperty("rows").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, o.GetProperty("reads").GetInt32()); // only the one-row read for the count
        Assert.Equal("1 of 3", o.GetProperty("shown").GetString());
        Assert.Equal("open", o.GetProperty("chip").GetString());
        Assert.StartsWith("Work items1", o.GetProperty("stats").GetString());
    }

    [Fact]
    public void The_State_choice_is_remembered_per_project()
    {
        var r = Page("[]", """
            await pickAll();
            out.saved = localStorage.getItem('autopilot.pipeline.state.demo');
            const store = new Map([['autopilot.pipeline.state.demo', out.saved], ['autopilot.pipeline.state.bad', '{']]);
            const s = { getItem: k => store.get(k) ?? null, setItem: (k, v) => store.set(k, v) };
            out.read = ['demo', 'other', 'bad'].map(k => page.readState(k, s));
            const again = e.element('div');
            const stop2 = await page.render({ view: again, key: 'demo', rest: [], project: {}, state: {}, go() {}, refreshState() {} });
            for (let i = 0; i < 4; i++) await e.settle();
            out.reopened = again.querySelectorAll('[role="row"]').map(r => r.getAttribute('data-id')).filter(Boolean).sort();
            if (typeof stop2 === 'function') stop2();
            """);
        if (r is not { } o) return;
        Assert.Equal("[]", o.GetProperty("saved").GetString());
        Assert.Equal("""[[],["open"],["open"]]""", o.GetProperty("read").GetRawText());
        Assert.Equal(["1", "2", "3"], o.GetProperty("reopened").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void An_address_of_a_closed_task_opens_its_panel_while_State_shows_open_ones()
    {
        var r = Page("['2']", """
            for (let i = 0; i < 4; i++) await e.settle();
            out.panel = !!view.querySelector('[data-part="closed-note"]');
            out.rows = rows();
            """);
        if (r is not { } o) return;
        Assert.True(o.GetProperty("panel").GetBoolean());
        Assert.Equal(["1"], o.GetProperty("rows").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void Choosing_State_closed_on_the_Pipeline_page_lists_closed_tasks_with_their_pipeline_steps()
    {
        var r = Page("[]", """
            out.before = rows();
            out.stateOptions = view.querySelector('[data-filter="state"]').querySelectorAll('input').map(i => i.value).filter(Boolean);
            out.readsBefore = globalThis.closedReads || 0;
            await pickClosed();
            out.after = rows();
            out.readsAfter = globalThis.closedReads || 0;
            out.dots = view.querySelectorAll('[role="row"] .steps *').length > 0;
            """);
        if (r is not { } o) return;
        Assert.Equal(["1"], o.GetProperty("before").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("closed", o.GetProperty("stateOptions").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, o.GetProperty("readsBefore").GetInt32());
        Assert.Equal(["2", "3"], o.GetProperty("after").EnumerateArray().Select(x => x.GetString()).Order());
        Assert.True(o.GetProperty("dots").GetBoolean());
    }

    [Fact]
    public void Opening_a_closed_task_on_the_Pipeline_page_shows_how_its_pipeline_ended_and_offers_no_actions()
    {
        var r = Page("[]", """
            await pickClosed();
            view.querySelectorAll('[role="row"]').find(r => r.getAttribute('data-id') === '2').click();
            for (let i = 0; i < 4; i++) await e.settle();
            const panel = view.querySelector('.pdetail');
            out.panel = !!panel;
            out.stages = panel ? panel.querySelectorAll('.stage').map(s => s.getAttribute('data-stage')) : [];
            out.note = panel ? text(panel.querySelector('[data-part="closed-note"]')) : '';
            out.tabs = panel ? panel.querySelectorAll('[data-tab]').map(t => t.getAttribute('data-tab')) : [];
            out.actions = panel ? panel.querySelectorAll('[data-action]').map(a => a.getAttribute('data-action')).filter(a => a !== 'open-new-tab' && a !== 'close-panel') : [];
            """);
        if (r is not { } o) return;
        Assert.True(o.GetProperty("panel").GetBoolean());
        Assert.Equal(["Build", "Done"], o.GetProperty("stages").EnumerateArray().Select(x => x.GetString()));
        Assert.False(string.IsNullOrWhiteSpace(o.GetProperty("note").GetString()));
        Assert.DoesNotContain("task", o.GetProperty("tabs").EnumerateArray().Select(x => x.GetString()));
        Assert.Empty(o.GetProperty("actions").EnumerateArray());
    }

    // One open task and 1008 closed ones, two to a page. Task 900 is older than the pages read at first: only a search finds it.
    private const string PagedRoutes = """
        (method, path, body, full) => {
          if (method !== 'GET') return undefined;
          if (path === '/projects/demo/runs') return { jobs: [], runs: [] };
          if (path === '/projects/demo/inbox') return [];
          const card = { dots: [{ step: 'Done', id: 'done', state: 'done' }], stages: [{ step: 'Done', id: 'done', state: 'done', subSteps: [] }],
            detail: { meta: [], result: 'merged', note: '-' }, outsideAutopilot: false, actionDue: false, labels: [] };
          const item = (id, state, title) => ({ id, title, state, triage: null, lastRun: null, inPool: false });
          const list = (items, total) => ({ page: 1, pageSize: 2, total, items, cards: Object.fromEntries(items.map(i => [i.id, card])),
            counts: { all: items.length, needsHuman: 0, agentReady: 0, notTriaged: 0, stale: 0 }, status: { busy: false, owner: 'x' },
            triageJobs: {}, activeJobs: {}, localTasks: true, legacyTaskFiles: false });
          const closed = id => item(id, 'closed', `Finished ${id}`);
          if (full === '/projects/demo/tasks') return list([item('1', 'open', 'Open one')], 1);
          if (path !== '/projects/demo/tasks') return undefined;
          if (full.includes('q=ancient')) return list([item('900', 'closed', 'ancient one')], 1);
          if (full.includes('&page=2')) return list([closed('3'), closed('4')], 1008);
          return list([closed('2'), closed('3')], 1008);
        }
        """;

    [Fact]
    public void Closed_rows_state_the_real_totals_and_Show_more_reads_the_next_page()
    {
        var r = Page("[]", """
            out.open = text(view.querySelector('.shown'));
            out.moreOnOpen = !!view.querySelector('[data-action="show-more-closed"]');
            await pickAll();
            out.first = text(view.querySelector('.shown'));
            out.button = text(view.querySelector('[data-action="show-more-closed"]'));
            view.querySelector('[data-action="show-more-closed"]').click();
            for (let i = 0; i < 4; i++) await e.settle();
            out.second = text(view.querySelector('.shown'));
            out.rows = rows().sort();
            await e.tick();
            out.afterRefresh = rows().sort();
            await pickClosed();
            out.closedOnly = text(view.querySelector('.shown'));
            """, PagedRoutes);
        if (r is not { } o) return;
        Assert.Equal("1 of 1009", o.GetProperty("open").GetString());
        Assert.False(o.GetProperty("moreOnOpen").GetBoolean());
        Assert.Equal("1 open · 2 of 1008 closed shown", o.GetProperty("first").GetString());
        Assert.Equal("Show more closed (1006 not loaded)", o.GetProperty("button").GetString());
        Assert.Equal("1 open · 3 of 1008 closed shown", o.GetProperty("second").GetString());
        Assert.Equal(["1", "2", "3", "4"], o.GetProperty("rows").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["1", "2", "3", "4"], o.GetProperty("afterRefresh").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("3 of 1008 closed shown", o.GetProperty("closedOnly").GetString());
    }

    [Fact]
    public void A_search_with_closed_rows_shown_asks_the_server_for_the_closed_tasks_it_has_not_read()
    {
        var r = Page("[]", """
            await pickAll();
            const search = view.querySelector('input[type="search"]');
            const type = async value => {
              search.value = value;
              search.fire('input');
              await new Promise(done => setTimeout(done, 400));
              for (let i = 0; i < 4; i++) await e.settle();
            };
            await type('ancient');
            out.found = rows();
            out.shown = text(view.querySelector('.shown'));
            await type('');
            out.back = rows().sort();
            """, PagedRoutes);
        if (r is not { } o) return;
        Assert.Equal(["900"], o.GetProperty("found").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("0 open · 1 of 1 closed shown", o.GetProperty("shown").GetString());
        Assert.Equal(["1", "2", "3"], o.GetProperty("back").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void Clear_on_the_Pipeline_page_resets_State_to_open()
    {
        var r = Page("[]", """
            await pickAll();
            out.narrowed = rows().sort();
            out.chipNarrowed = text(view.querySelector('[data-filter="state"] .dd-value'));
            view.querySelector('[data-action="clear-filters"]').click();
            for (let i = 0; i < 4; i++) await e.settle();
            out.cleared = rows().sort();
            out.chipCleared = text(view.querySelector('[data-filter="state"] .dd-value'));
            """);
        if (r is not { } o) return;
        Assert.Equal(["1", "2", "3"], o.GetProperty("narrowed").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("All", o.GetProperty("chipNarrowed").GetString());
        Assert.Equal(["1"], o.GetProperty("cleared").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("open", o.GetProperty("chipCleared").GetString());
    }

    [Fact]
    public void State_All_on_the_Pipeline_page_lists_open_and_closed_tasks_and_State_open_narrows_it()
    {
        var r = Page("[]", """
            out.chipBefore = text(view.querySelector('[data-filter="state"] .dd-value'));
            await pickAll();
            out.chipAll = text(view.querySelector('[data-filter="state"] .dd-value'));
            out.all = rows().sort();
            out.shown = text(view.querySelector('.shown'));
            await tick('open', true);
            out.openOnly = rows().sort();
            """);
        if (r is not { } o) return;
        Assert.Equal("open", o.GetProperty("chipBefore").GetString());
        Assert.Equal("All", o.GetProperty("chipAll").GetString());
        Assert.Equal(["1", "2", "3"], o.GetProperty("all").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("1 open · 2 of 2 closed shown", o.GetProperty("shown").GetString());
        Assert.Equal(["1"], o.GetProperty("openOnly").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void A_closed_task_in_the_Pipeline_list_shows_no_needs_you_mark_and_no_action_button()
    {
        var r = Page("[]", """
            await pickClosed();
            const row = id => view.querySelectorAll('[role="row"]').find(r => r.getAttribute('data-id') === id);
            out.wide = ['2', '3'].map(id => text(row(id)));
            row('2').click();
            for (let i = 0; i < 4; i++) await e.settle();
            out.compact = ['2', '3'].map(id => text(row(id)));
            out.marks = view.querySelectorAll('.cc-tag').length + view.querySelectorAll('[data-part="next-action"]').length;
            """);
        if (r is not { } o) return;
        foreach (var t in o.GetProperty("wide").EnumerateArray().Concat(o.GetProperty("compact").EnumerateArray()))
        {
            Assert.DoesNotContain("needs you", t.GetString()!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Verify on dev", t.GetString()!);
        }
        Assert.Equal(0, o.GetProperty("marks").GetInt32());
    }

    [Fact]
    public void A_closed_task_without_a_run_says_it_was_closed_without_a_pool_run()
    {
        var r = Page("[]", """
            await pickClosed();
            view.querySelectorAll('[role="row"]').find(r => r.getAttribute('data-id') === '3').click();
            for (let i = 0; i < 4; i++) await e.settle();
            const panel = view.querySelector('.pdetail');
            out.empty = panel ? text(panel.querySelector('[data-part="pipeline-empty"]')) : '';
            out.panel = text(panel);
            """);
        if (r is not { } o) return;
        Assert.Equal("This task was closed without a pool run.", o.GetProperty("empty").GetString());
        Assert.DoesNotContain("No run yet", o.GetProperty("panel").GetString()!);
    }

    // Task 931: no open task. closedTotal is what the server reports for the closed tasks.
    private static string NoOpenRoutes(int closedTotal) => $$"""
        (method, path, body, full) => {
          if (method !== 'GET') return undefined;
          if (path === '/projects/demo/runs') return { jobs: [], runs: [] };
          if (path === '/projects/demo/inbox') return [];
          const card = { dots: [{ step: 'Done', id: 'done', state: 'done' }], stages: [{ step: 'Done', id: 'done', state: 'done', subSteps: [] }],
            detail: { meta: [], result: 'merged', note: '-' }, outsideAutopilot: false, actionDue: false, labels: [] };
          const done = { id: '2', title: 'Finished two', state: 'closed', triage: null, lastRun: null, inPool: false };
          const list = (items, total) => ({ page: 1, pageSize: 50, total, items, cards: items.length ? { 2: card } : {}, counts: { all: items.length, needsHuman: 0, agentReady: 0, notTriaged: 0, stale: 0 },
            status: { busy: false, owner: 'x' }, triageJobs: {}, activeJobs: {}, localTasks: true, legacyTaskFiles: false });
          const closed = {{closedTotal}} > 0;
          if (full === '/projects/demo/tasks?state=closed&pageSize=1') { globalThis.probes = (globalThis.probes || 0) + 1; return list(closed ? [done] : [], {{closedTotal}}); }
          if (full === '/projects/demo/tasks?state=closed') return list(closed ? [done] : [], {{closedTotal}});
          if (full === '/projects/demo/tasks') return list([], 0);
          return undefined;
        }
        """;

    [Fact]
    public void With_no_open_tasks_and_some_closed_ones_the_Pipeline_page_says_no_open_tasks_and_State_All_lists_the_closed_ones()
    {
        var r = Page("[]", """
            out.filter = !!view.querySelector('[data-filter="state"]');
            out.message = text(view.querySelector('[data-part="pipeline-list"]'));
            out.before = rows();
            await pickAll();
            out.all = rows();
            """, NoOpenRoutes(1));
        if (r is not { } o) return;
        Assert.True(o.GetProperty("filter").GetBoolean());
        Assert.Contains("No open tasks. Choose State closed or All", o.GetProperty("message").GetString());
        Assert.Empty(o.GetProperty("before").EnumerateArray());
        Assert.Equal(["2"], o.GetProperty("all").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void With_no_tasks_at_all_the_Pipeline_page_still_shows_the_first_run_empty_state()
    {
        var r = Page("[]", """
            out.filter = !!view.querySelector('[data-filter="state"]');
            out.title = text(view.querySelector('.empty h2'));
            out.add = text(view.querySelector('.empty a'));
            """, NoOpenRoutes(0));
        if (r is not { } o) return;
        Assert.False(o.GetProperty("filter").GetBoolean());
        Assert.Equal("Nothing in the pipeline yet", o.GetProperty("title").GetString());
        Assert.Equal("Add your first task", o.GetProperty("add").GetString());
    }
}
