using System.Text.Json;
using Xunit;

namespace Autopilot.Web.Tests;

/// <summary>Task 785 (D-087): one next-step bar under the title on the Task, Pipeline and System diff tabs, from nextState.</summary>
public sealed class NextBarTests
{
    private const string Setup = """
        const { detailPanel, nextState } = await import('./pipeline.js');
        const api = await import('./api.js');
        const card = () => ({ detail: { meta: [], result: '-', note: '-' }, stages: [{ step: 'Qualify', state: 'pending', subSteps: [] }], dots: [], outsideAutopilot: false });
        const panel = (item, tab = 'progress', opts = {}, jobs = [], status = null) =>
          detailPanel('k', item, { ...card(), status }, { tab }, () => {}, jobs, async () => {}, null, null, { from: 'pipeline', ...opts });
        const bars = p => find(p, e => e.attrs['data-part'] === 'next-bar');
        const OLD = ['triage-this', 'implement-now', 'add-to-pool', 'triage-again', 'edit-task', 'triage-task', 'reopen-task', 'result-next'];
        const info = p => {
          const bar = bars(p)[0];
          if (!bar) return { count: 0 };
          const menu = find(bar, e => e.attrs['data-part'] === 'next-menu')[0] || null;
          const inMenu = new Set(menu ? find(menu, () => true) : []);
          const btn = e => ({ text: text(e), cls: [...e.set].join(' '), action: e.attrs['data-action'] });
          const visible = find(bar, e => has(e, 'bt') && !inMenu.has(e) && !has(e, 'i')).map(btn);
          const everywhere = find(p, e => has(e, 'bt') || e.attrs['data-action']);
          return {
            count: bars(p).length, state: bar.attrs['data-state'], cls: [...bar.set].join(' '),
            dot: find(bar, e => has(e, 'dot')).length, sentence: text(find(bar, e => e.attrs['data-part'] === 'next-sentence')[0]),
            line: (find(bar, e => e.attrs['data-part'] === 'next-line')[0] || { kids: [] }) && text(find(bar, e => e.attrs['data-part'] === 'next-line')[0] || { text: '' }),
            visible, more: find(bar, e => e.attrs['data-part'] === 'next-more').length,
            menu: menu ? menu.kids.map(k => (k.tag === 'hr' ? '---' : `${[...k.set].join('.')}:${k.kids[0].text}`)) : null,
            menuHidden: menu ? 'hidden' in menu.attrs : null,
            // The Edit pencil (a `.bt.i` icon button of its own task, D-087 rule 4) is not a run action.
            old: find(p, e => OLD.includes(e.attrs['data-action']) && !has(e, 'i')).length,
            outsideBar: find(p, e => e.tag === 'button' && ['triage', 'start', 'queue', 'close-task', 'reopen', 'stop-job', 'run-pool'].includes(e.attrs['data-action'])
              && !find(bars(p)[0], x => x === e).length).length,
            linkOrPrimary: find(p, e => e.tag === 'button' && (has(e, 'link') || has(e, 'primary')) && ['triage', 'start', 'queue', 'close-task', 'edit'].includes(e.attrs['data-action'])).length,
            inContent: find(find(p, e => e.attrs['data-part'] === 'task-tab' || e.attrs['data-part'] === 'diff' || has(e, 'pdetail-pipeline'))[0] || { kids: [], attrs: {} }, e => e.attrs['data-part'] === 'next-bar').length,
          };
        };
        const base = { id: 1, title: 'One', lastRun: { id: 'r' } };
        const items = {
          'not-triaged': { ...base, triage: null },
          'agent-ready': { ...base, triage: { label: 'agent-ready' } },
          stale: { ...base, triage: { label: 'agent-ready', stale: true } },
          'needs-human': { ...base, triage: { label: 'needs-human', reason: 'which database to use' } },
          closed: { ...base, closed: true, triage: { label: 'agent-ready' } },
        };
        const running = [{ job: { id: 'j1', workItemId: '1', kind: 'implement', isActive: true, status: 'running', step: 'Review 1', stepStartedAt: '2026-11-30T10:05:00Z' } }];
        const stateInfo = {
          'not-triaged': () => info(panel(items['not-triaged'])),
          'agent-ready': () => info(panel(items['agent-ready'])),
          stale: () => info(panel(items.stale)),
          'needs-human': () => info(panel(items['needs-human'])),
          'pool-stopped': () => info(panel({ ...items['agent-ready'], inPool: true }, 'progress', { pool: 'stopped' })),
          running: () => info(panel(items['agent-ready'], 'progress', {}, running)),
          merged: () => info(panel(items['agent-ready'], 'progress', {}, [], { text: 'Merged in PR #187', tone: 'ok', pill: 'Merged' })),
          closed: () => info(panel(items.closed)),
        };
        const click = async (el, extra = {}) => { await el.listeners.click({ currentTarget: el, target: el, stopPropagation() {}, ...extra }); await new Promise(r => setTimeout(r, 30)); };
        const dialog = new FakeEl('dialog');
        const dlg = { asked: 0, answer: true };
        dialog.close = () => {};
        dialog.showModal = () => { dlg.asked++; const bs = find(dialog, e => e.tag === 'button'); (dlg.answer ? bs[bs.length - 1] : bs[0]).listeners.click(); };
        const realGet = document.getElementById;
        document.getElementById = id => (id === 'dialog' ? dialog : realGet(id));
        """;

    // tasks.js (Start, Queue, Triage) loads attachments.js, which needs `upload` from the api module.
    private const string RecordingApi = """
        export const calls = [];
        export const get = async url => ({});
        export const post = async (url, body) => { calls.push({ url, body }); return {}; };
        export const put = async () => ({});
        export const del = async () => ({});
        export const upload = async () => ({});
        export const api = async () => ({});
        export class ApiError extends Error {}
        """;

    private static JsonElement? Run(string body, string? api = null) => PipelineLiveStepsTests.RunNode(Setup + body, api);

    [Fact]
    public void Each_tab_shows_exactly_one_bar_outside_the_tab_content_and_no_other_run_action_buttons()
    {
        var r = Run("""
            const out = {};
            for (const state of ['not-triaged', 'agent-ready', 'running', 'merged', 'closed']) {
              const item = state === 'closed' ? items.closed : items['agent-ready'];
              const jobs = state === 'running' ? running : [];
              const status = state === 'merged' ? { text: 'Merged', pill: 'Merged' } : null;
              const one = state === 'not-triaged' ? items['not-triaged'] : item;
              out[state] = ['task', 'progress', 'diff'].map(tab => info(panel(one, tab, {}, jobs, status)));
            }
            console.log(JSON.stringify(out));
            """);
        if (r is not { } v) return;
        foreach (var state in v.EnumerateObject())
            foreach (var tab in state.Value.EnumerateArray())
            {
                Assert.Equal(1, tab.GetProperty("count").GetInt32());
                Assert.Equal(0, tab.GetProperty("old").GetInt32());
                Assert.Equal(0, tab.GetProperty("outsideBar").GetInt32());
                Assert.Equal(0, tab.GetProperty("linkOrPrimary").GetInt32());
                Assert.Equal(0, tab.GetProperty("inContent").GetInt32());
            }
    }

    [Fact]
    public void Each_state_gives_the_sentence_the_dot_and_the_primary_of_the_spec_table()
    {
        var r = Run("console.log(JSON.stringify(Object.fromEntries(Object.entries(stateInfo).map(([k, f]) => [k, f()]))));");
        if (r is not { } v) return;
        void Check(string state, string sentence, string? primary, string? cls)
        {
            var s = v.GetProperty(state);
            Assert.Contains(sentence, s.GetProperty("sentence").GetString());
            Assert.Equal(1, s.GetProperty("dot").GetInt32());
            if (primary is null) { Assert.Equal(0, s.GetProperty("visible").GetArrayLength()); return; }
            var first = s.GetProperty("visible")[0];
            Assert.Equal(primary, first.GetProperty("text").GetString());
            Assert.Equal(cls, first.GetProperty("cls").GetString());
        }
        Check("not-triaged", "Not triaged yet", "Triage", "bt p");
        Check("agent-ready", "Ready for an agent", "Start", "bt p");
        Check("stale", "The text changed after triage", "Re-triage", "bt p");
        Check("needs-human", "Waits on you", null, null);
        Check("pool-stopped", "Queued, the pool is stopped", "Run pool", "bt p");
        Check("running", "Running: Review 1", "Stop", "bt dz");
        Check("merged", "Merged in PR #187", "Close task", "bt p");
        Check("closed", "Closed", "Reopen", "bt");
        Assert.Contains("Missing: which database to use", v.GetProperty("needs-human").GetProperty("line").GetString());
    }

    [Fact]
    public void Only_the_agent_ready_state_shows_a_second_visible_button_and_a_running_task_shows_Stop_alone_without_the_menu()
    {
        var r = Run("console.log(JSON.stringify(Object.fromEntries(Object.entries(stateInfo).map(([k, f]) => [k, f()]))));");
        if (r is not { } v) return;
        foreach (var s in v.EnumerateObject())
        {
            var n = s.Value.GetProperty("visible").GetArrayLength();
            Assert.Equal(s.Name == "agent-ready" ? 2 : s.Name == "needs-human" ? 0 : 1, n);
        }
        Assert.Equal("Queue", v.GetProperty("agent-ready").GetProperty("visible")[1].GetProperty("text").GetString());
        Assert.Equal("bt", v.GetProperty("agent-ready").GetProperty("visible")[1].GetProperty("cls").GetString());
        var run = v.GetProperty("running");
        Assert.Equal(0, run.GetProperty("more").GetInt32());
        Assert.Equal(JsonValueKind.Null, run.GetProperty("menu").ValueKind);
        Assert.Equal(0, v.GetProperty("closed").GetProperty("more").GetInt32());
    }

    [Fact]
    public void The_menu_lists_Re_triage_Start_now_Queue_a_divider_then_Close_task_in_red_and_starts_closed()
    {
        var r = Run("""
            const out = stateInfo['agent-ready']();
            console.log(JSON.stringify({ menu: out.menu, hidden: out.menuHidden, merged: stateInfo.merged().menu }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["mi:Re-triage", "mi:Start now", "mi:Queue", "---", "mi.dz:Close task"], v.GetProperty("menu").EnumerateArray().Select(x => x.GetString()));
        Assert.True(v.GetProperty("hidden").GetBoolean());
        // A merged task has Close task as the primary, so the menu does not repeat it.
        Assert.Equal(["mi:Re-triage", "mi:Start now", "mi:Queue"], v.GetProperty("merged").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void Close_task_from_the_menu_asks_first_and_closes_only_after_a_yes_and_the_merged_primary_closes_at_once()
    {
        var r = Run("""
            const p = panel(items['agent-ready']);
            const closeItem = find(p, e => e.attrs['data-action'] === 'close-task')[0];
            const alone = find(p, e => e.attrs['data-action'] === 'close-task').length;
            dlg.answer = false; await click(closeItem);
            const afterNo = { asked: dlg.asked, posts: api.calls.map(c => c.url) };
            dlg.answer = true; await click(closeItem);
            const afterYes = { asked: dlg.asked, posts: api.calls.map(c => c.url) };
            api.calls.length = 0; dlg.asked = 0;
            const m = panel(items['agent-ready'], 'progress', {}, [], { text: 'Merged', pill: 'Merged' });
            await click(find(m, e => e.attrs['data-part'] === 'next-primary')[0]);
            const merged = { asked: dlg.asked, posts: api.calls.map(c => c.url) };
            api.calls.length = 0;
            await click(find(panel(items.closed), e => e.attrs['data-part'] === 'next-primary')[0]);
            console.log(JSON.stringify({ alone, afterNo, afterYes, merged, reopen: api.calls.map(c => c.url) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(1, v.GetProperty("alone").GetInt32());
        Assert.Equal(1, v.GetProperty("afterNo").GetProperty("asked").GetInt32());
        Assert.Empty(v.GetProperty("afterNo").GetProperty("posts").EnumerateArray());
        Assert.Equal(["/projects/k/tasks/1/close"], v.GetProperty("afterYes").GetProperty("posts").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("merged").GetProperty("asked").GetInt32());
        Assert.Equal(["/projects/k/tasks/1/close"], v.GetProperty("merged").GetProperty("posts").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["/projects/k/tasks/1/reopen"], v.GetProperty("reopen").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void Close_task_is_in_the_menu_only_in_every_state_but_merged()
    {
        var r = Run("""
            const closeButtons = f => { const p = f(); return p; };
            const where = {};
            for (const [name, item, opts, jobs, status] of [
              ['not-triaged', items['not-triaged'], {}, [], null], ['agent-ready', items['agent-ready'], {}, [], null], ['stale', items.stale, {}, [], null],
              ['needs-human', items['needs-human'], {}, [], null], ['pool-stopped', { ...items['agent-ready'], inPool: true }, { pool: 'stopped' }, [], null]]) {
              const p = panel(item, 'task', opts, jobs, status);
              const menu = find(p, e => e.attrs['data-part'] === 'next-menu')[0];
              where[name] = { all: find(p, e => e.attrs['data-action'] === 'close-task').length, inMenu: find(menu, e => e.attrs['data-action'] === 'close-task').length };
            }
            console.log(JSON.stringify(where));
            """);
        if (r is not { } v) return;
        foreach (var s in v.EnumerateObject())
        {
            Assert.Equal(1, s.Value.GetProperty("all").GetInt32());
            Assert.Equal(1, s.Value.GetProperty("inMenu").GetInt32());
        }
    }

    [Fact]
    public void Start_and_Queue_call_the_start_and_pool_endpoints_and_Run_pool_links_to_the_pool_confirm()
    {
        var r = Run("""
            globalThis.window = globalThis;
            const p = panel({ ...items['agent-ready'], id: 7 });
            await click(find(p, e => e.attrs['data-part'] === 'next-primary')[0]);
            await click(find(p, e => e.attrs['data-part'] === 'next-second')[0]);
            await new Promise(r => setTimeout(r, 300));
            const posts = api.calls.map(c => c.url);
            const rp = find(panel({ ...items['agent-ready'], inPool: true }, 'progress', { pool: 'paused' }), e => e.attrs['data-action'] === 'run-pool')[0];
            console.log(JSON.stringify({ posts, href: rp.attrs.href, text: text(rp) }));
            """, RecordingApi);
        if (r is not { } v) return;
        Assert.Equal(["/projects/k/tasks/7/start", "/projects/k/pool"], v.GetProperty("posts").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("#/p/k/pool/run", v.GetProperty("href").GetString());
        Assert.Equal("Run pool", v.GetProperty("text").GetString());
    }

    [Fact]
    public void A_needs_human_task_has_no_Edit_button_in_the_bar_and_the_pencil_opens_the_editor_on_the_Task_tab_and_the_Task_tab_from_the_others()
    {
        var r = Run("""
            FakeEl.prototype.querySelector = function (sel) { const part = /data-part="([^"]+)"/.exec(sel)[1]; return find(this, e => e.attrs['data-part'] === part)[0] || null; };
            const opened = { n: 0 };
            const editor = new FakeEl('button');
            editor.attrs['data-part'] = 'description-edit';
            editor.click = () => { opened.n++; };
            const taskTab = new FakeEl('div');
            taskTab.append(editor);
            const hashes = [];
            const tasksPanel = detailPanel('k', items['needs-human'], { ...card(), status: null }, { tab: 'task' }, () => {}, [], async () => {}, null, (id, tab) => { hashes.push(tab); return `#/x/${id}/${tab}`; },
              { from: 'tasks', taskTab });
            const bar = bars(tasksPanel)[0];
            const barButtons = find(bar, e => e.tag === 'button' && !has(e, 'i') && e.attrs['data-part'] !== 'next-more' && !(e.attrs.role === 'menuitem')).map(text);
            const pencil = find(tasksPanel, e => e.attrs['data-part'] === 'head-edit')[0];
            await click(pencil);
            const pipelinePanel = panel(items['needs-human'], 'progress');
            console.log(JSON.stringify({ barButtons, editAnywhereInBar: find(bar, e => e.attrs['data-action'] === 'edit' || text(e) === 'Edit task').length, opened: opened.n,
              pencilOnPipeline: find(pipelinePanel, e => e.attrs['data-part'] === 'head-edit').length }));
            """);
        if (r is not { } v) return;
        Assert.Empty(v.GetProperty("barButtons").EnumerateArray());
        Assert.Equal(0, v.GetProperty("editAnywhereInBar").GetInt32());
        Assert.Equal(1, v.GetProperty("opened").GetInt32());
        Assert.Equal(1, v.GetProperty("pencilOnPipeline").GetInt32());
    }

    [Fact]
    public void An_agent_ready_task_with_a_job_running_has_Start_disabled_with_the_reason()
    {
        var r = Run("""
            const jobs = [{ job: { id: 'j1', workItemId: '1', kind: 'triage', isActive: true, status: 'running' } }];
            const b = find(panel(items['agent-ready'], 'progress', {}, jobs), e => e.attrs['data-part'] === 'next-primary')[0];
            console.log(JSON.stringify({ disabled: !!(b.disabled || b.attrs.disabled), title: b.attrs.title || '' }));
            """);
        if (r is not { } v) return;
        Assert.True(v.GetProperty("disabled").GetBoolean());
        Assert.Contains("job is running", v.GetProperty("title").GetString());
    }

    [Fact]
    public void The_old_run_actions_are_gone_from_the_sources()
    {
        var tasks = WwwrootFiles.Read("js/tasks.js");
        foreach (var gone in new[] { "'Start now'", "'Add to pool'", "'triage-task'", "'reopen-task'", "task-acts" })
            Assert.DoesNotContain(gone, tasks, StringComparison.Ordinal);
        var pipeline = WwwrootFiles.Read("js/pipeline.js");
        foreach (var gone in new[] { "nextBanner", "next-banner", "'triage-again'", "'Triage again'", "label: 'Edit task'", "implement-now", "add-to-pool", "triage-this" })
            Assert.DoesNotContain(gone, pipeline, StringComparison.Ordinal);
        Assert.Contains("nextBar(", pipeline, StringComparison.Ordinal);
        // The taskedit-*.js files have no run action either: no Triage, Add to pool or Close button, no sheet item for them.
        var header = WwwrootFiles.Read("js/taskedit-header.js");
        foreach (var gone in new[] { "'te-triage'", "'te-add-pool'", "'te-close'", "'Triage'", "'Add to pool'", "CLOSE_QUESTION", "'Close task'", "'Reopen'" })
            Assert.DoesNotContain(gone, header, StringComparison.Ordinal);
        var triageCard = WwwrootFiles.Read("js/taskedit-triage.js");
        foreach (var gone in new[] { "te-triage-again", "te-add-pool", "te-add-anyway", "'Triage again'", "'Add to pool'", "'Add anyway'", "requestTriage" })
            Assert.DoesNotContain(gone, triageCard, StringComparison.Ordinal);
        var phone = WwwrootFiles.Read("js/taskedit-phone.js");
        foreach (var gone in new[] { "Add to pool", "Triage again", "Close task", "Reopen task", "te-bar-triage", "'Triage'" })
            Assert.DoesNotContain(gone, phone, StringComparison.Ordinal);
        var bar =WwwrootFiles.Read("js/nextbar.js");
        Assert.DoesNotContain("class: 'link'", bar, StringComparison.Ordinal);
        Assert.DoesNotContain("class: 'primary'", bar, StringComparison.Ordinal);
        Assert.Contains("/pool/run", bar, StringComparison.Ordinal);
    }

    [Fact]
    public void The_bar_styles_use_tokens_only_and_stack_at_phone_width()
    {
        var lines = WwwrootFiles.Read("app.css").Split('\n').Where(l => l.Contains(".nb ", StringComparison.Ordinal) || l.Contains(".nb.", StringComparison.Ordinal) || l.TrimStart().StartsWith(".menu", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(lines);
        foreach (var l in lines.Where(l => !l.Contains("@media", StringComparison.Ordinal)))
            Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b|rgba?\(", l);
        Assert.Contains(lines, l => l.Contains("@media (max-width: 640px)", StringComparison.Ordinal) && l.Contains(".nb .acts", StringComparison.Ordinal));
    }

    [Fact]
    public void The_task_panel_reads_the_jobs_and_the_pool_state_on_every_reload_and_passes_them_to_the_panel()
    {
        var js = WwwrootFiles.Read("js/tasks.js");
        var start = js.IndexOf("async function renderTaskPanel", StringComparison.Ordinal);
        Assert.True(start > 0);
        var body = js[start..js.IndexOf("function triageNotes", start, StringComparison.Ordinal)];
        Assert.Contains("/runs`", body, StringComparison.Ordinal);
        Assert.Contains("const reload = async () => { await refresh(); paint();", body, StringComparison.Ordinal);
        Assert.Contains("runningOf(sel.data, jobs)", body, StringComparison.Ordinal);
        Assert.Contains("state, paint, jobs, reload", body, StringComparison.Ordinal);
    }

    [Fact]
    public void The_pool_run_address_opens_the_confirm_dialog_of_pool_js_and_the_bar_links_to_it()
    {
        var js = WwwrootFiles.Read("js/pool.js");
        Assert.Contains("rest[0] === 'run'", js, StringComparison.Ordinal);
        Assert.Contains("runPool(run.resume)", js, StringComparison.Ordinal);
        Assert.Contains("title: 'Run this pool?'", js, StringComparison.Ordinal);
        Assert.Contains("/pool/run", WwwrootFiles.Read("js/nextbar.js"), StringComparison.Ordinal);
    }
}
