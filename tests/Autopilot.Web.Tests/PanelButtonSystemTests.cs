using System.Text.Json;
using Xunit;

namespace Autopilot.Web.Tests;

/// <summary>
/// D-087 rules 4 and 5 (docs/knowledge/ui/panel-actions.md): the task panel and the group panel use only the .bt button
/// system, Edit is a .bt.i pencil next to the title and on the Description (never among the run actions), and Open in a new
/// tab is a .bt.i icon next to the close button. The panels are rendered in node with the fake DOM of the other UI tests.
/// </summary>
public sealed class PanelButtonSystemTests
{
    private const string Api = """
        export const calls = [];
        const detail = { task: { id: 7, number: 7, title: 'Seven', body: 'The story.\n\n## Acceptance criteria\n- It works', labels: [], author: 'me', createdAt: '2026-12-01T10:00:00Z', closed: false, state: 'open', parentNumber: null },
          triage: { label: 'agent-ready', stale: false }, triageJob: null, comments: [], history: [] };
        const group = { task: { ...detail.task, id: 5, number: 5, title: 'A group', body: 'Group text' }, triage: null, triageJob: null, comments: [], history: [] };
        const summary = { groupId: 5, taskCount: 2, openCount: 2, doneCount: 0, estimatedAgentRuns: 2, integrationBranch: 'b', settings: { concurrency: 2, retries: 1, overlap: 'off', unattended: false, stopAtUsagePercent: 90, maxAgentRuns: null }, message: '' };
        export const get = async url => url.endsWith('/tasks/7') ? detail : url.endsWith('/tasks/5') ? group : url.endsWith('/summary') ? summary : {};
        export const post = async (url, body) => { calls.push({ url, body }); return {}; };
        export const put = async () => ({});
        export const del = async () => ({});
        export const upload = async () => ({});
        export const api = async () => ({});
        export class ApiError extends Error {}
        """;

    private const string Setup = """
        const { detailPanel } = await import('./pipeline.js');
        const { renderTaskTab } = await import('./tasks.js');
        const { h } = await import('./dom.js');
        globalThis.window = globalThis;
        const BANNED = ['link', 'lnk', 'outline', 'primary', 'btn'];
        const card = () => ({ detail: { meta: [], result: '-', note: '-' }, stages: [{ step: 'Qualify', state: 'pending', subSteps: [] }, { step: 'Implement', state: 'pending', subSteps: [] }], dots: [], outsideAutopilot: false, hasDiff: true });
        const isButton = e => e.tag === 'button' || (e.tag === 'a' && e.set && e.set.has('bt'));
        const classes = e => [...(e.set || [])];
        const buttonsOf = root => find(root, e => e.tag === 'button' || e.tag === 'a');
        const banned = root => buttonsOf(root).filter(e => classes(e).some(c => BANNED.includes(c))).map(e => `${e.tag}.${classes(e).join('.')} "${text(e)}"`);
        // The items of the next-step bar's ⋯ menu (.mi, nextbar.js, D-087) are menu rows, not buttons of the .bt system.
        const notBt = root => find(root, e => e.tag === 'button' && e.attrs.role !== 'tab' && !classes(e).includes('bt') && !classes(e).includes('mi')).map(e => `button.${classes(e).join('.')} "${text(e)}"`);
        const parentOf = (root, el) => find(root, e => (e.kids || []).includes(el))[0];
        const taskTab = async id => { const view = h('div', {}); await renderTaskTab({ view, key: 'k' }, id, null, { tree: [{ id: 5, title: 'A group', counts: { done: 1, inProgress: 0, needsYou: 1, notStarted: 1, ready: 1, open: 2 }, children: [] }] }); return view; };
        const panel = async (item, tab, view, extra = {}) => detailPanel('k', item, card(), { tab }, () => {}, [], async () => {}, null, null, { from: 'tasks', taskTab: view, hash: null, onClose: () => {}, ...extra });
        const items = [
          { id: 7, title: 'Seven', lastRun: { id: 'r', branch: 'autopilot/7' }, triage: { label: 'agent-ready' } },
          { id: 7, title: 'Seven', lastRun: { id: 'r' }, triage: { label: 'needs-human', reason: 'which database' } },
          { id: 7, title: 'Seven', lastRun: { id: 'r' }, triage: null },
          { id: 7, title: 'Seven', lastRun: { id: 'r' }, triage: { label: 'agent-ready' }, inPool: true },
        ];
        """;

    private static JsonElement? Run(string body) => PipelineLiveStepsTests.RunNode(Setup + body, Api);

    [Fact]
    public void No_button_of_the_task_panel_on_any_tab_carries_a_banned_class()
    {
        var r = Run("""
            const out = {};
            const view = await taskTab(7);
            for (const [n, item] of items.entries()) for (const tab of ['task', 'progress', 'diff']) {
              const p = await panel(item, tab, view);
              out[`${n}-${tab}`] = { banned: banned(p), plain: notBt(p), count: buttonsOf(p).length };
            }
            console.log(JSON.stringify(out));
            """);
        if (r is not { } v) return;
        foreach (var p in v.EnumerateObject())
        {
            Assert.True(p.Value.GetProperty("count").GetInt32() > 0, p.Name + ": no buttons were rendered");
            Assert.True(p.Value.GetProperty("banned").GetArrayLength() == 0, p.Name + ": " + p.Value.GetProperty("banned"));
            Assert.True(p.Value.GetProperty("plain").GetArrayLength() == 0, p.Name + " has buttons outside the .bt system: " + p.Value.GetProperty("plain"));
        }
    }

    [Fact]
    public void Buttons_drawn_only_in_some_states_are_in_the_bt_system_too()
    {
        // An active job (Stop), an answered question with its change form open (Cancel), and the pool and triage cards of the editor.
        var r = Run("""
            const view = await taskTab(7);
            const jobs = [{ job: { id: 3, workItemId: 7, status: 'running', isActive: true, step: 'Implement', startedAt: '2026-12-06T10:00:00Z' }, logTail: 'out' }];
            const steps = { questions: [{ question: 'Which database?', answer: 'Postgres', askedAt: '2026-12-05T10:00:00Z', answeredAt: '2026-12-05T11:00:00Z' }], cost: null, log: [], stages: [], models: [] };
            const p = detailPanel('k', items[0], card(), { tab: 'progress' }, () => {}, jobs, async () => {}, steps, null, { from: 'tasks', taskTab: view, hash: null, onClose: () => {} });
            const stop = find(p, e => e.attrs['data-action'] === 'stop-job').length;
            const change = find(p, e => e.attrs['data-action'] === 'change-answer')[0];
            change.listeners.click({ currentTarget: change });
            const cancelForm = find(p, e => e.tag === 'button' && text(e) === 'Cancel').length;
            const panelPlain = notBt(p);
            const panelBanned = banned(p);
            const { PoolCard } = await import('./taskedit-pool.js');
            const { TriageCard } = await import('./taskedit-triage.js');
            const pools = [{ parked: true, parkReason: 'x' }, { inPool: true, position: 1, total: 2 }, {}].map(s => PoolCard({ state: s }));
            const triages = [TriageCard({ triage: { verdict: 'agent-ready', reasons: [], triagedAt: '2026-12-01T10:00:00Z' }, textChangedAt: '2026-12-02T10:00:00Z' }), TriageCard({ triage: null })];
            const all = h('div', {}, ...pools, ...triages);
            console.log(JSON.stringify({ stop, change: !!change, cancelForm, panelPlain, panelBanned,
              cards: buttonsOf(all).map(e => classes(e).join('.')), cardPlain: notBt(all), cardBanned: banned(all) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(1, v.GetProperty("stop").GetInt32());
        Assert.Equal(1, v.GetProperty("cancelForm").GetInt32());
        Assert.True(v.GetProperty("panelPlain").GetArrayLength() == 0, "outside .bt: " + v.GetProperty("panelPlain"));
        Assert.True(v.GetProperty("panelBanned").GetArrayLength() == 0, "banned: " + v.GetProperty("panelBanned"));
        var cards = v.GetProperty("cards").EnumerateArray().Select(x => x.GetString()!).ToList();
        Assert.True(cards.Count >= 3, "pool and triage cards drew " + cards.Count + " buttons");
        Assert.Contains(cards, c => c.Contains("te-unpark"));
        Assert.Contains(cards, c => c.Contains("te-remove"));
        // Triage again and Add anyway are run actions: they moved to the next-step bar (D-087, task 785).
        Assert.DoesNotContain(cards, c => c.Contains("te-add-anyway") || c.Contains("te-triage-again"));
        Assert.True(v.GetProperty("cardPlain").GetArrayLength() == 0, "outside .bt: " + v.GetProperty("cardPlain"));
        Assert.True(v.GetProperty("cardBanned").GetArrayLength() == 0, "banned: " + v.GetProperty("cardBanned"));
    }

    [Fact]
    public void No_button_of_the_group_panel_carries_a_banned_class_also_after_its_forms_open()
    {
        var r = Run("""
            const view = await taskTab(5);
            const before = { banned: banned(view), plain: notBt(view), count: buttonsOf(view).length };
            const press = async action => { const b = find(view, e => e.attrs['data-action'] === action)[0]; b.listeners.click({ currentTarget: b }); await new Promise(r => setTimeout(r, 50)); };
            await press('run-pool-group');
            const run = { banned: banned(view), plain: notBt(view), confirm: find(view, e => e.attrs['data-action'] === 'confirm-group-run').map(e => classes(e).join(' ')) };
            console.log(JSON.stringify({ before, run, group: find(view, e => e.attrs['data-part'] === 'group-detail').length }));
            """);
        if (r is not { } v) return;
        Assert.Equal(1, v.GetProperty("group").GetInt32());
        Assert.True(v.GetProperty("before").GetProperty("count").GetInt32() >= 4);
        foreach (var step in new[] { "before", "run" })
        {
            Assert.True(v.GetProperty(step).GetProperty("banned").GetArrayLength() == 0, step + ": " + v.GetProperty(step).GetProperty("banned"));
            Assert.True(v.GetProperty(step).GetProperty("plain").GetArrayLength() == 0, step + ": " + v.GetProperty(step).GetProperty("plain"));
        }
        Assert.Equal(["bt p"], v.GetProperty("run").GetProperty("confirm").EnumerateArray().Select(x => x.GetString()));
    }

    private const string GroupView = """
        const tree = [{ id: 5, title: 'A group', counts: { done: 1, inProgress: 0, needsYou: 1, notStarted: 2, ready: 2, open: 3 }, children: [
          { id: 6, title: 'Merged one', status: 'done', closed: true, children: [] },
          { id: 7, title: 'Ready one', status: 'not started', ready: true, children: [] },
          { id: 8, title: 'Asks you', status: 'needs you', children: [] }] }];
        const view = h('div', {});
        await renderTaskTab({ view, key: 'k' }, 5, null, { tree });
        const hasClass = (e, c) => classes(e).includes(c);
        const inside = (root, e) => find(root, x => x === e).length > 0;
        """;

    [Fact]
    public void Run_N_open_is_the_only_primary_button_of_the_group_panel_and_opens_the_run_summary()
    {
        var r = Run(GroupView + """
            const primaries = buttonsOf(view).filter(e => hasClass(e, 'bt') && hasClass(e, 'p'));
            const run = primaries[0];
            const before = find(view, e => e.attrs['data-part'] === 'group-run-summary').length;
            run.listeners.click({ currentTarget: run });
            await new Promise(r => setTimeout(r, 50));
            const after = find(view, e => e.attrs['data-part'] === 'group-run-summary').length;
            const addRow = find(view, e => e.attrs['data-part'] === 'group-children')[0];
            console.log(JSON.stringify({ count: primaries.length, label: text(run), action: run.attrs['data-action'], before, after,
              line: text(find(view, e => e.attrs['data-part'] === 'group-progress-line')[0]),
              states: find(view, e => e.attrs['data-part'] === 'group-child-state').map(text),
              lastRow: text(find(addRow, e => e.tag === 'button').at(-1)),
              segments: find(view, e => hasClass(e, 'group-seg')).map(e => classes(e).join(' ')) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(1, v.GetProperty("count").GetInt32());
        Assert.Equal("Run 3 open", v.GetProperty("label").GetString());
        Assert.Equal("run-pool-group", v.GetProperty("action").GetString());
        Assert.Equal(0, v.GetProperty("before").GetInt32());
        Assert.Equal(1, v.GetProperty("after").GetInt32());
        Assert.Equal("2 of 4 ready · 1 merged · 1 waits on you", v.GetProperty("line").GetString());
        Assert.Equal(["merged", "ready", "waits on you"], v.GetProperty("states").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("+ Add a task to this group", v.GetProperty("lastRow").GetString());
        Assert.Equal(["group-seg is-merged", "group-seg is-ready", "group-seg is-waits"], v.GetProperty("segments").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void New_sub_group_and_Move_group_are_reachable_only_from_the_more_menu()
    {
        var r = Run(GroupView + """
            const menu = find(view, e => hasClass(e, 'group-menu'))[0];
            const named = label => buttonsOf(view).filter(e => text(e) === label);
            const outside = buttonsOf(view).filter(e => !inside(menu, e)).map(text);
            console.log(JSON.stringify({ menuItems: buttonsOf(menu).map(text), outside,
              sub: named('New sub-group').length, move: named('Move group…').length,
              oldButtons: buttonsOf(view).map(text).filter(t => /New task in this group|^\+ New sub-group|Move group\.\.\.|Run pool for this group/.test(t)),
              more: find(view, e => e.attrs['data-action'] === 'group-more').map(text) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["New sub-group", "Move group…"], v.GetProperty("menuItems").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(1, v.GetProperty("sub").GetInt32());
        Assert.Equal(1, v.GetProperty("move").GetInt32());
        Assert.DoesNotContain("New sub-group", v.GetProperty("outside").EnumerateArray().Select(x => x.GetString()));
        Assert.DoesNotContain("Move group…", v.GetProperty("outside").EnumerateArray().Select(x => x.GetString()));
        Assert.Empty(v.GetProperty("oldButtons").EnumerateArray());
        Assert.Equal(["⋯"], v.GetProperty("more").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void Edit_is_a_pencil_icon_button_next_to_the_title_and_on_the_Description_and_never_a_run_action()
    {
        var r = Run("""
            const view = await taskTab(7);
            const out = {};
            for (const [n, item] of items.entries()) for (const tab of ['task', 'progress', 'diff']) {
              const p = await panel(item, tab, view);
              const head = find(p, e => e.attrs['data-part'] === 'head-edit');
              const title = find(p, e => classes(e).includes('pdetail-title'))[0];
              const desc = find(p, e => e.attrs['data-part'] === 'description-edit');
              const inRun = find(p, e => ['task-actions', 'next-banner'].includes(e.attrs['data-part']) || classes(e).includes('next-acts') || classes(e).includes('acts'))
                .flatMap(a => find(a, e => e.attrs['data-action'] === 'edit-task'));
              out[`${n}-${tab}`] = {
                head: head.map(e => ({ cls: classes(e).join(' '), title: e.attrs.title, tag: e.tag, text: text(e) })),
                nextToTitle: head.length === 1 && parentOf(p, head[0]) === parentOf(p, title),
                desc: desc.map(e => ({ cls: classes(e).join(' '), title: e.attrs.title })),
                descInHead: desc.length === 1 && classes(parentOf(p, desc[0]) || {}).includes('task-sec-row') && text(parentOf(p, desc[0])).startsWith('Description'),
                editElsewhere: find(p, e => e.attrs['data-action'] === 'edit-task').length,
                inRun: inRun.length,
              };
            }
            console.log(JSON.stringify(out));
            """);
        if (r is not { } v) return;
        foreach (var p in v.EnumerateObject())
        {
            var o = p.Value;
            var head = Assert.Single(o.GetProperty("head").EnumerateArray());
            Assert.Equal("button", head.GetProperty("tag").GetString());
            Assert.Equal("bt i", head.GetProperty("cls").GetString());
            Assert.False(string.IsNullOrWhiteSpace(head.GetProperty("title").GetString()), p.Name);
            Assert.Equal("", head.GetProperty("text").GetString());
            Assert.True(o.GetProperty("nextToTitle").GetBoolean(), p.Name + ": the pencil is not next to the title");
            Assert.Equal(0, o.GetProperty("inRun").GetInt32());
            if (!p.Name.EndsWith("-task", StringComparison.Ordinal)) continue;
            var d = Assert.Single(o.GetProperty("desc").EnumerateArray());
            Assert.Equal("bt i", d.GetProperty("cls").GetString());
            Assert.False(string.IsNullOrWhiteSpace(d.GetProperty("title").GetString()), p.Name);
            Assert.True(o.GetProperty("descInHead").GetBoolean(), p.Name + ": the pencil is not on the Description section");
        }
    }

    [Fact]
    public void Open_in_a_new_tab_is_an_icon_button_with_a_title_next_to_the_close_button()
    {
        var r = Run("""
            const view = await taskTab(7);
            const p = await panel(items[0], 'task', view);
            const open = find(p, e => e.attrs['data-action'] === 'open-new-tab')[0];
            const close = find(p, e => e.attrs['data-action'] === 'close-panel')[0];
            console.log(JSON.stringify({ cls: classes(open).join(' '), title: open.attrs.title, text: text(open), target: open.attrs.target, closeCls: classes(close).join(' '),
              sameRow: parentOf(p, open) === parentOf(p, close), order: parentOf(p, open).kids.indexOf(open) < parentOf(p, open).kids.indexOf(close) }));
            """);
        if (r is not { } v) return;
        Assert.Equal("bt i", v.GetProperty("cls").GetString());
        Assert.Equal("Open in a new tab", v.GetProperty("title").GetString());
        Assert.Equal("↗", v.GetProperty("text").GetString());
        Assert.Equal("_blank", v.GetProperty("target").GetString());
        Assert.Equal("bt i", v.GetProperty("closeCls").GetString());
        Assert.True(v.GetProperty("sameRow").GetBoolean());
        Assert.True(v.GetProperty("order").GetBoolean());
    }

    [Fact]
    public void The_pencil_in_the_head_opens_the_Task_tab_from_another_tab()
    {
        var r = Run("""
            const view = await taskTab(7);
            let chosen = null;
            const p = detailPanel('k', items[0], card(), { tab: 'progress' }, () => { chosen = 'repainted'; }, [], async () => {}, null, null, { from: 'tasks', taskTab: view, hash: null });
            const pencil = find(p, e => e.attrs['data-part'] === 'head-edit')[0];
            pencil.listeners.click({ currentTarget: pencil });
            console.log(JSON.stringify({ chosen }));
            """);
        if (r is not { } v) return;
        Assert.Equal("repainted", v.GetProperty("chosen").GetString());
    }

    [Fact]
    public void The_task_and_group_panel_scripts_use_no_old_class_on_a_button_or_anchor()
    {
        foreach (var f in new[] { "tasks.js", "pipeline.js", "taskedit-header.js", "taskedit-pool.js", "taskedit-spec.js", "taskedit-tabs.js", "taskedit-triage.js", "acceptance.js", "linecomments.js", "logviewer.js", "modelpanel.js", "taskcomments.js", "taskquestions.js" })
            Assert.Empty(OldButtonClassGuardTests.OldClassesUsed(WwwrootFiles.Read("js/" + f)));
    }
}
