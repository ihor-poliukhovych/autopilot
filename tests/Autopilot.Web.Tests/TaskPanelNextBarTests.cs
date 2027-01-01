using System.Text.Json;
using Xunit;

namespace Autopilot.Web.Tests;

/// <summary>
/// Task 853 (D-087): the task panel has one next-step bar under the title, the same on the Task, Pipeline and System diff
/// tabs, for every state of docs/design/button-design/task-pipeline.html: a sentence, at most one outlined and one blue
/// button, and ⋯ with only the actions valid now, Close task last.
/// </summary>
public sealed class TaskPanelNextBarTests
{
    /// <summary>The 21 states of the mockup, each as the facts the panel gets, and a function that reads one bar.</summary>
    internal const string States = """
        const { detailPanel } = await import('./pipeline.js');
        const nb = await import('./nextbar.js');
        const card = (o = {}) => ({ detail: { meta: [], result: '-', note: '-' }, stages: [], dots: [], outsideAutopilot: false, ...o });
        const tr = { label: 'agent-ready', triagedAt: '2026-12-01T00:00:00Z', risk: 'low', reason: 'clear' };
        const run = (o = {}) => ({ id: 30, workItemId: '1', ...o });
        const job = (o = {}) => ({ job: { id: 'j1', workItemId: '1', isActive: true, step: 'Gate', kind: 'implement', createdAt: '2026-12-07T15:02:00Z', ...o } });
        const S = {
          'not-triaged': { item: { triage: null } },
          'triaging': { item: { triage: null }, jobs: [job({ kind: 'triage', step: 'triage' })] },
          'triage-failed': { item: { triage: null }, jobs: [job({ kind: 'triage', isActive: false, status: 'failed', message: 'The model did not answer in time' })] },
          'question': { item: { triage: { ...tr, label: 'needs-human' } }, steps: { questions: [{ question: 'Close it by itself?', askedAt: '2026-12-07T10:00:00Z' }] } },
          'answered': { item: { triage: { ...tr, label: 'needs-human', stale: true } }, steps: { questions: [{ question: 'Close it?', answer: 'Close it by itself' }] } },
          'stale': { item: { triage: { ...tr, stale: true, rulesChanged: true } } },
          'ready': { item: { triage: tr }, opts: { place: { place: null, size: 37 } } },
          'queued': { item: { triage: tr, inPool: true }, opts: { pool: 'running', place: { place: 12, size: 37 } } },
          'queued-paused': { item: { triage: tr, inPool: true }, opts: { pool: 'paused' } },
          'running': { item: { triage: tr, lastRun: run() }, jobs: [job()] },
          'paused': { item: { triage: tr, lastRun: run() }, card: { status: { text: 'Paused: usage limit' } } },
          'failed': { item: { triage: tr, lastRun: run({ gateVerdict: 'rejected' }) }, card: { status: { text: 'Rejected by the gate: 2 of 412 tests failed' } } },
          'parked': { item: { triage: tr, lastRun: run() }, card: { status: { text: 'Parked: the pool stopped after 3 attempts' } } },
          'draft': { item: { triage: tr, lastRun: run({ gateVerdict: 'passed' }) }, card: { dots: [{ step: 'Merge', id: 'merge', state: 'current' }], status: { text: 'Draft waits for you' } } },
          'comments': { item: { triage: tr, lastRun: run({ gateVerdict: 'passed' }) }, card: { dots: [{ step: 'Merge', id: 'merge', state: 'current' }] }, pending: 2 },
          'pool-wait': { item: { triage: tr, inPool: true, lastRun: run({ gateVerdict: 'passed' }) }, card: { byPool: true } },
          'pool-merged': { item: { triage: tr, lastRun: run({ gateVerdict: 'passed' }) }, card: { byPool: true, dots: [{ step: 'Merge', id: 'merge', state: 'done' }], status: { text: 'Merged into autopilot/pool' } } },
          'rejected': { item: { triage: tr, lastRun: run({ humanDecision: 'rejected', humanDecidedAt: '2026-12-06T10:00:00' }) }, card: { dots: [{ step: 'Merge', id: 'merge', state: 'problem' }] } },
          'verify-dev': { item: { triage: tr, lastRun: run({ humanDecision: 'merged' }) }, card: { dots: [{ step: 'Merge', id: 'merge', state: 'done' }, { step: 'Verify', id: 'verify', state: 'current' }], actionDue: true, actionLabel: 'Verify on dev' } },
          'verify-prod': { item: { triage: tr, lastRun: run({ humanDecision: 'merged' }), labels: ['verified:dev'] }, card: { dots: [{ step: 'Merge', id: 'merge', state: 'done' }, { step: 'Verify', id: 'verify', state: 'current' }], actionDue: true, actionLabel: 'Verify in prod' } },
          'done': { item: { closed: true, triage: tr, lastRun: run({ humanDecision: 'merged' }), labels: ['verified:prod'] } },
          'closed': { item: { closed: true, triage: tr } },
        };
        const panelOf = (name, tab) => {
          const s = S[name];
          const item = { id: '1', title: 'Task one', ...s.item };
          nb.notifyPending('1', Array.from({ length: s.pending || 0 }, (_, i) => ({ id: 'c' + i, file: 'a.cs', line: i + 1, text: 'x' })));
          return detailPanel('k', item, card(s.card || {}), { tab }, () => {}, s.jobs || [], async () => {}, s.steps || null, null, { from: 'pipeline', ...(s.opts || {}) });
        };
        const label = e => text(find(e, x => has(x, 'nb-mi-label'))[0] || e);
        const barOf = p => find(p, e => e.attrs['data-part'] === 'next-bar');
        const read = (name, tab) => {
          const p = panelOf(name, tab);
          const bars = barOf(p);
          const b = bars[0];
          const inBar = new Set(find(b, () => true));
          return {
            bars: bars.length, state: b.attrs['data-state'],
            say: text(find(b, e => e.attrs['data-part'] === 'next-say')[0]),
            primary: find(b, e => e.tag === 'button' && has(e, 'bt') && has(e, 'p')).map(text),
            second: find(b, e => e.tag === 'button' && e.attrs.class === 'bt').map(text),
            stop: find(b, e => e.tag === 'button' && has(e, 'dz')).map(text),
            links: find(b, e => has(e, 'nb-link')).map(text),
            menu: find(b, e => e.attrs.role === 'menuitem').map(label),
            more: find(b, e => e.attrs['data-action'] === 'more').length,
            bluesInPanel: find(p, e => (e.tag === 'button' || e.tag === 'a') && has(e, 'bt') && has(e, 'p')).length,
            actionsOutside: find(p, e => !inBar.has(e) && e.attrs && ['triage', 'triage-again', 'triage-this', 'triage-task', 'implement', 'implement-now', 'retry', 'add-to-pool', 'remove-from-pool',
              'result-next', 'decide-merged', 'decide-rejected', 'stop', 'stop-job', 'close-task', 'reopen-task', 'unpark', 'start-rework', 'lc-rework'].includes(e.attrs['data-action'])).map(e => e.attrs['data-action']),
          };
        };
        """;

    private static JsonElement? Bars() => PipelineLiveStepsTests.RunNode(States + """
        const out = {};
        for (const name of Object.keys(S)) out[name] = { task: read(name, 'task'), progress: read(name, 'progress'), diff: read(name, 'diff') };
        console.log(JSON.stringify(out));
        """);

    private static string[] Strings(JsonElement e) => e.EnumerateArray().Select(x => x.GetString()!).ToArray();

    // One row per state of the mockup: the sentence (start), the blue button, the outlined button and the ⋯ items in order.
    public static TheoryData<string, string, string, string, string> Rows() => new()
    {
        { "not-triaged", "Not triaged yet", "Triage", "", "Add to the pool|Implement now|Close task" },
        { "triaging", "Triaging · since", "", "", "" },
        { "triage-failed", "Triage failed: The model did not answer in time", "Triage again", "", "Implement now|Close task" },
        { "question", "The agent asks you one thing before it can go on", "", "", "Triage again|Close task" },
        { "answered", "You answered · triage again to go on", "Triage again", "Change the answer", "Close task" },
        { "stale", "The triage rules changed after triage", "Triage again", "", "Add to the pool anyway|Implement now anyway|Close task" },
        { "ready", "Ready for an agent · not in the pool", "Add to the pool", "Implement now", "Triage again|Close task" },
        { "queued", "In the pool queue · 12th of 37 · nothing to press", "", "", "Triage again|Remove from the pool|Implement now|Close task" },
        { "queued-paused", "In the pool, but the pool is paused", "Run pool", "", "Remove from the pool|Implement now|Close task" },
        { "running", "Running: gate", "", "", "" },
        { "paused", "Paused · usage limit · nothing to press", "", "", "" },
        { "failed", "Failed: the gate rejected the run", "Retry", "", "Triage again|Send back with comments|Close task" },
        { "parked", "Parked: the pool stopped after 3 attempts", "Retry", "", "Triage again|Close task" },
        { "draft", "Draft PR waits for your review", "I merged it", "Review the change", "I rejected it|Close task" },
        { "comments", "2 line comments not sent", "Start rework", "Discard", "" },
        { "pool-wait", "Waiting to merge into the pool branch · nothing to press", "", "", "Remove from the pool|Implement again" },
        { "pool-merged", "In the integration branch · nothing to press", "", "", "" },
        { "rejected", "You rejected the draft on 6 Dec", "Close task", "Implement again", "Triage again|I merged it after all" },
        { "verify-dev", "Merged · check it on dev", "Works on dev", "Found a problem", "" },
        { "verify-prod", "Works on dev · check it on prod", "Works on prod", "Found a problem", "" },
        { "done", "Done · verified on prod", "", "Reopen", "" },
        { "closed", "Closed", "", "Reopen", "" },
    };

    private static JsonElement? cached;
    private static readonly object Gate = new();
    private static JsonElement? All() { lock (Gate) { return cached ??= Bars(); } }

    [Theory]
    [MemberData(nameof(Rows))]
    public void Every_state_of_the_mockup_has_its_sentence_buttons_and_menu_on_all_three_tabs(string state, string say, string primary, string second, string menu)
    {
        if (All() is not { } all) return;
        var tabs = all.GetProperty(state);
        foreach (var tab in new[] { "task", "progress", "diff" })
        {
            var b = tabs.GetProperty(tab);
            Assert.Equal(1, b.GetProperty("bars").GetInt32());
            Assert.Equal(state, b.GetProperty("state").GetString());
            Assert.StartsWith(say, b.GetProperty("say").GetString(), StringComparison.Ordinal);
            Assert.Equal(primary.Length == 0 ? [] : [primary], Strings(b.GetProperty("primary")));
            // "Review the change" opens System diff, so it is hidden there.
            var expectedSecond = second.Length == 0 || (tab == "diff" && second == "Review the change") ? Array.Empty<string>() : [second];
            Assert.Equal(expectedSecond, Strings(b.GetProperty("second")));
            Assert.Equal(menu.Length == 0 ? [] : menu.Split('|'), Strings(b.GetProperty("menu")));
            Assert.Equal(menu.Length == 0 ? 0 : 1, b.GetProperty("more").GetInt32());
        }

        // The same sentence on every tab: the task has one next step whatever tab you look at.
        Assert.Equal(tabs.GetProperty("task").GetProperty("say").GetString(), tabs.GetProperty("progress").GetProperty("say").GetString());
        Assert.Equal(tabs.GetProperty("task").GetProperty("say").GetString(), tabs.GetProperty("diff").GetProperty("say").GetString());
    }

    [Fact]
    public void The_panel_never_shows_more_than_one_blue_button_and_no_run_action_outside_the_bar()
    {
        if (All() is not { } all) return;
        foreach (var state in all.EnumerateObject())
        {
            foreach (var tab in state.Value.EnumerateObject())
            {
                Assert.True(tab.Value.GetProperty("bluesInPanel").GetInt32() <= 1, $"{state.Name} on {tab.Name} has more than one blue button");
                Assert.True(tab.Value.GetProperty("actionsOutside").GetArrayLength() == 0, $"{state.Name} on {tab.Name}: {tab.Value.GetProperty("actionsOutside")}");
            }
        }
    }

    [Fact]
    public void Close_task_is_only_in_the_menu_and_last_except_for_a_rejected_draft_where_it_is_the_blue_step()
    {
        if (All() is not { } all) return;
        foreach (var state in all.EnumerateObject())
        {
            var b = state.Value.GetProperty("progress");
            var menu = Strings(b.GetProperty("menu"));
            if (menu.Contains("Close task")) Assert.Equal("Close task", menu[^1]);
            var visible = Strings(b.GetProperty("primary")).Concat(Strings(b.GetProperty("second"))).ToArray();
            if (state.Name == "rejected") Assert.Equal(["Close task"], Strings(b.GetProperty("primary")));
            else Assert.DoesNotContain("Close task", visible);
            // An item never repeats a visible button.
            Assert.Empty(menu.Intersect(visible));
        }
    }

    [Fact]
    public void Running_has_Stop_and_Live_log_and_no_menu_and_the_links_follow_the_state()
    {
        if (All() is not { } all) return;
        var running = all.GetProperty("running").GetProperty("progress");
        Assert.Equal(["Stop"], Strings(running.GetProperty("stop")));
        Assert.Equal(["Live log"], Strings(running.GetProperty("links")));
        Assert.Equal(["Gate report ↓"], Strings(all.GetProperty("failed").GetProperty("progress").GetProperty("links")));
        Assert.Equal(["Why ↓"], Strings(all.GetProperty("parked").GetProperty("progress").GetProperty("links")));
        Assert.Equal(["Open log"], Strings(all.GetProperty("triage-failed").GetProperty("progress").GetProperty("links")));
        Assert.Equal(["Acceptance tests ↓"], Strings(all.GetProperty("verify-dev").GetProperty("progress").GetProperty("links")));
        Assert.Empty(Strings(all.GetProperty("closed").GetProperty("progress").GetProperty("stop")));
    }

    private const string Api404 = """
        export const calls = [];
        const missing = ['/pool/slots/', '/verify'];
        export const get = async () => ({});
        export const post = async (url, body) => {
          calls.push({ url, body });
          if (missing.some(m => url.includes(m))) { const e = new Error('Not found'); e.status = 404; throw e; }
          return { number: 99 };
        };
        export const del = async url => { calls.push({ url, method: 'DELETE' }); return {}; };
        export const put = async () => ({});
        """;

    [Fact]
    public void A_pool_slot_Stop_and_Works_on_dev_are_hidden_once_their_route_answers_404()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const nb = await import('./nextbar.js');
            const api = await import('./api.js');
            const item = { id: '5', title: 't', triage: { label: 'agent-ready' } };
            const slotFacts = nb.barFacts(item, {}, [], { running: { pool: true, stage: 'implementer', since: '2026-12-07T15:00:00Z' } });
            const verifyFacts = nb.barFacts({ ...item, lastRun: { id: 3, humanDecision: 'merged' } }, { actionLabel: 'Verify on dev', dots: [] }, [], {});
            const before = { stop: nb.barModel(slotFacts).stop, verify: (nb.barModel(verifyFacts).primary || {}).label };
            // The call answers 404 (the server task 852 is not merged yet): the button goes, Found a problem stays.
            const ctx = { key: 'k', item, reload: async () => {}, repaint: () => {} };
            await nb.runAction('verify-dev', null, { ...ctx, item: { ...item, lastRun: { id: 3 } } });
            // Stop asks first; the fake dialog answers "Stop".
            const toastBox = document.getElementById('toasts');
            const dlg = document.createElement('dialog');
            dlg.close = () => {};
            dlg.showModal = () => queueMicrotask(() => find(dlg, e => e.tag === 'button' && text(e) === 'Stop')[0].listeners.click());
            document.getElementById = id => (id === 'dialog' ? dlg : toastBox);
            await nb.runAction('stop', null, { ...ctx, slot: slotFacts.slot, job: null });
            const after = { verify: (nb.barModel(verifyFacts).primary || null), stop: nb.barModel(slotFacts).stop, urls: api.calls.map(c => c.url) };
            console.log(JSON.stringify({ before, after, second: nb.barModel(verifyFacts).second.label }));
            """, Api404);
        if (r is not { } v) return;
        Assert.Equal("slot", v.GetProperty("before").GetProperty("stop").GetString());
        Assert.Equal("Works on dev", v.GetProperty("before").GetProperty("verify").GetString());
        Assert.Equal(JsonValueKind.Null, v.GetProperty("after").GetProperty("verify").ValueKind);
        Assert.Contains("/projects/k/tasks/5/verify", Strings(v.GetProperty("after").GetProperty("urls")));
        Assert.Contains("/projects/k/pool/slots/5/stop", Strings(v.GetProperty("after").GetProperty("urls")));
        Assert.Equal(JsonValueKind.Null, v.GetProperty("after").GetProperty("stop").ValueKind);
        Assert.Equal("Found a problem", v.GetProperty("second").GetString());
    }

    [Fact]
    public void The_new_actions_call_their_routes()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const nb = await import('./nextbar.js');
            const api = await import('./api.js');
            const item = { id: '5', title: 't', triage: { label: 'agent-ready' }, lastRun: { id: 3 } };
            const ctx = { key: 'k', item, reload: async () => {} };
            for (const a of ['add-to-pool', 'remove-from-pool', 'unpark', 'implement', 'decide-merged', 'decide-rejected', 'reopen']) await nb.runAction(a, null, ctx);
            console.log(JSON.stringify(api.calls.map(c => `${c.method || 'POST'} ${c.url}${c.body && Object.keys(c.body).length ? ' ' + JSON.stringify(c.body) : ''}`)));
            """, Api404);
        if (r is not { } v) return;
        Assert.Equal([
            "POST /projects/k/pool {\"id\":\"5\"}",
            "DELETE /projects/k/pool/5",
            "POST /projects/k/pool/parked/5/unpark",
            "POST /projects/k/tasks/5/start",
            "POST /projects/k/runs/3/decision {\"decision\":\"merged\"}",
            "POST /projects/k/runs/3/decision {\"decision\":\"rejected\"}",
            "POST /projects/k/tasks/5/reopen",
        ], Strings(v));
    }

    [Fact]
    public void Close_task_closes_at_once_and_offers_Undo_that_reopens()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const nb = await import('./nextbar.js');
            const api = await import('./api.js');
            const item = { id: '5', title: 't' };
            await nb.runAction('close-task', null, { key: 'k', item, reload: async () => {} });
            const box = document.getElementById('toasts');
            const undo = find(box, e => e.attrs['data-action'] === 'undo')[0];
            const toastText = text(find(box, e => e.attrs['data-part'] === 'undo-toast')[0]);
            await undo.listeners.click();
            console.log(JSON.stringify({ urls: api.calls.map(c => c.url), toastText }));
            """, Api404);
        if (r is not { } v) return;
        var urls = Strings(v.GetProperty("urls"));
        Assert.Equal("/projects/k/tasks/5/close", urls[0]);
        Assert.Contains("/projects/k/tasks/5/reopen", urls);
        Assert.Contains("Task #5 closed.", v.GetProperty("toastText").GetString());
    }

    [Fact]
    public void The_question_card_hangs_under_the_bar_on_the_Task_and_the_Pipeline_tab_and_the_bar_then_has_no_blue_button()
    {
        var r = PipelineLiveStepsTests.RunNode(States + """
            const needsCard = document.createElement('section');
            needsCard.append({ text: 'the needs card' });
            const item = { id: '1', title: 't', triage: { label: 'needs-human' } };
            const at = tab => {
              const p = detailPanel('k', item, { detail: { meta: [], result: '-', note: '-' }, stages: [], dots: [] }, { tab }, () => {}, [], async () => {}, null, needsCard, { from: 'pipeline' });
              const step = find(p, e => e.attrs['data-part'] === 'next-step')[0];
              return { form: find(step, e => e.attrs['data-part'] === 'next-form').map(text), blue: find(barOf(p)[0], e => has(e, 'p') && has(e, 'bt')).length };
            };
            console.log(JSON.stringify({ task: at('task'), progress: at('progress') }));
            """);
        if (r is not { } v) return;
        foreach (var tab in new[] { "task", "progress" })
        {
            Assert.Equal(["the needs card"], Strings(v.GetProperty(tab).GetProperty("form")));
            Assert.Equal(0, v.GetProperty(tab).GetProperty("blue").GetInt32());
        }
    }

    // Task 1421: the question and its answer form are in the bar on every tab, the System diff tab included.
    [Fact]
    public void A_question_of_the_agent_is_answered_in_the_bar_on_the_Task_Pipeline_and_System_diff_tabs()
    {
        var r = PipelineLiveStepsTests.RunNode(States + """
            const needsCard = document.createElement('section');
            needsCard.append({ text: 'the needs card' });
            const item = { id: '1', title: 't', triage: { label: 'needs-human' } };
            const at = tab => {
              const p = detailPanel('k', item, { detail: { meta: [], result: '-', note: '-' }, stages: [], dots: [] }, { tab }, () => {}, [], async () => {}, null, needsCard, { from: 'pipeline' });
              const step = find(p, e => e.attrs['data-part'] === 'next-step')[0];
              return find(step, e => e.attrs['data-part'] === 'next-form').map(text);
            };
            console.log(JSON.stringify({ task: at('task'), progress: at('progress'), diff: at('diff') }));
            """);
        if (r is not { } v) return;
        foreach (var tab in new[] { "task", "progress", "diff" })
            Assert.Equal(["the needs card"], Strings(v.GetProperty(tab)));
    }

    [Fact]
    public void The_queue_place_counts_the_tasks_in_the_pool_by_position()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { queuePlace, ordinal } = await import('./nextbar.js');
            const items = [{ id: '1', inPool: true, poolPosition: 5 }, { id: '2', inPool: true, poolPosition: 1 }, { id: '3', inPool: false }, { id: '4', inPool: true, poolPosition: 9 }];
            console.log(JSON.stringify({ a: queuePlace(items, '1'), b: queuePlace(items, '3'), o: [1, 2, 3, 4, 11, 12, 13, 21, 22, 112].map(ordinal) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(2, v.GetProperty("a").GetProperty("place").GetInt32());
        Assert.Equal(3, v.GetProperty("a").GetProperty("size").GetInt32());
        Assert.Equal(JsonValueKind.Null, v.GetProperty("b").GetProperty("place").ValueKind);
        Assert.Equal(["1st", "2nd", "3rd", "4th", "11th", "12th", "13th", "21st", "22nd", "112th"], Strings(v.GetProperty("o")));
    }
}
