using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// The one detail panel of the Tasks and the Pipeline page (D-036): the tabs Task, Pipeline and System diff always show,
/// and an empty one says why (D-123). From Tasks it opens on Task, from Pipeline on Pipeline.
/// </summary>
public sealed class SharedTaskPanelTests
{
    private static JsonElement? RunPanel(string body) => PipelineLiveStepsTests.RunNode(body);

    private const string Setup = """
        const { detailPanel, panelTabs, resolveTab, tabFromRest, taskHash } = await import('./pipeline.js');
        const card = (extra = {}) => ({ detail: { meta: [], result: '-', note: '-' }, stages: [], dots: [{ step: 'Merge', state: 'pending' }], outsideAutopilot: false, ...extra });
        const info = p => ({
          tabs: find(p, e => e.attrs['data-tab']).map(e => `${e.attrs['data-tab']}:${text(e)}`),
          selected: find(p, e => e.attrs['aria-selected'] === 'true').map(e => e.attrs['data-tab']),
          task: find(p, e => e.attrs['data-part'] === 'task-tab').length,
          ownTask: find(p, e => e.attrs['data-own'] === 'task-body').length,
          stepper: find(p, e => has(e, 'stepper')).length,
        });
        const taskBody = () => { const el = document.createElement('div'); el.setAttribute('data-own', 'task-body'); return el; };

        """;

    [Fact]
    public void From_the_Pipeline_page_the_panel_opens_on_Pipeline_and_offers_Task_and_System_diff()
    {
        var r = RunPanel(Setup + """
            const item = { id: 7, title: 'Seven', lastRun: { id: 'r1' } };
            const p = detailPanel('k', item, card({ hasSystemDiff: true }), { tab: null }, () => {}, [], async () => {}, null, null, { from: 'pipeline', taskTab: taskBody() });
            console.log(JSON.stringify(info(p)));
            """);
        if (r is not { } v) return;
        Assert.Equal(["task:Task", "progress:Pipeline", "diff:System diff"], v.GetProperty("tabs").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["progress"], v.GetProperty("selected").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(1, v.GetProperty("stepper").GetInt32());
        Assert.Equal(0, v.GetProperty("ownTask").GetInt32());
    }

    // #571, D-055: the tabs sit at the very top with ↗ and ✕, then the big number, the title and ✎ (#854).
    [Fact]
    public void The_tabs_come_first_then_the_head_with_icon_buttons_only_then_the_next_step_bar()
    {
        var r = RunPanel(Setup + """
            const item = { id: 7, title: 'Seven', lastRun: { id: 'r1' } };
            let closed = 0;
            const onClose = () => { closed++; };
            const p = detailPanel('k', item, card(), { tab: null }, () => {}, [], async () => {}, { questions: [
              { question: 'Wait for 307?', askedAt: '2026-11-29T08:30:00Z', answer: 'Yes', answeredAt: '2026-11-29T09:12:00Z' }] }, null,
              { from: 'pipeline', taskTab: taskBody(), onClose });
            const kids = p.kids.filter(k => k && k.tag);
            find(p, e => e.attrs['data-action'] === 'close-panel')[0].listeners.click();
            const onTask = detailPanel('k', item, card(), { tab: 'task' }, () => {}, [], async () => {}, null, null, { from: 'pipeline', taskTab: taskBody() });
            const running = detailPanel('k', item, card(), { tab: 'task' }, () => {}, [], async () => {}, null, null,
              { from: 'pipeline', taskTab: taskBody(), onClose, running: { pool: true, stage: 'implementer', since: '2026-12-07T15:00:00Z' } });
            const head = el => find(el, e => has(e, 'rp-head'))[0];
            const strip = el => find(el, e => has(e, 'end'))[0];
            const iconsOf = el => find(el, e => (e.tag === 'button' || e.tag === 'a') && has(e, 'bt')).map(e => `${[...e.set].join(' ')}|${e.attrs.title}|${text(e)}`);
            console.log(JSON.stringify({
              order: kids.map(k => [...k.set][0]), closed,
              train: text(find(p, e => has(e, 'train'))[0]),
              newTab: find(p, e => e.attrs['data-action'] === 'open-new-tab').map(e => e.attrs.target),
              acts: find(p, e => e.attrs['data-action'] === 'edit-task' || e.attrs['data-action'] === 'triage-again').map(text),
              headIcons: iconsOf(head(p)), stripIcons: iconsOf(strip(p)),
              runningHead: find(head(running), e => e.tag === 'button').length, runningStrip: iconsOf(strip(running)).length,
              onTaskActs: find(onTask, e => e.attrs['data-action'] === 'edit-task' || e.attrs['data-action'] === 'triage-again').length,
              noClose: find(onTask, e => e.attrs['data-action'] === 'close-panel').length,
              sections: find(p, e => e.tag === 'h4').map(e => [...e.set].join(' ')),
            }));
            """);
        if (r is not { } v) return;
        // Task 853: the next-step bar follows the head (and the meta line) on every tab.
        Assert.Equal(["tabs", "rp-head"], v.GetProperty("order").EnumerateArray().Take(2).Select(x => x.GetString()));
        Assert.Contains("nstep", v.GetProperty("order").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(1, v.GetProperty("closed").GetInt32());
        Assert.Equal("#7", v.GetProperty("train").GetString());
        Assert.Equal(["_blank"], v.GetProperty("newTab").EnumerateArray().Select(x => x.GetString()));
        // #854: the head has only ✎ ↗ ✕, all quiet .bt.i icons with a title; Triage again is on the bar or in its ⋯ (#853).
        Assert.Equal(["✎"], v.GetProperty("acts").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["bt i pico|Edit the task|✎"], v.GetProperty("headIcons").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["bt i pico|Open in a new tab|↗", "bt i pico|Close the panel|✕"], v.GetProperty("stripIcons").EnumerateArray().Select(x => x.GetString()));
        // ✎ is on the Task tab too, and gone while the task runs (↗ and ✕ stay).
        Assert.Equal(1, v.GetProperty("onTaskActs").GetInt32());
        Assert.Equal(0, v.GetProperty("runningHead").GetInt32());
        Assert.Equal(2, v.GetProperty("runningStrip").GetInt32());
        Assert.Equal(0, v.GetProperty("noClose").GetInt32());
        Assert.All(v.GetProperty("sections").EnumerateArray(), x => Assert.Equal("sec", x.GetString()));
        Assert.True(v.GetProperty("sections").GetArrayLength() >= 2);
    }

    [Fact]
    public void From_the_Tasks_page_the_same_panel_opens_on_Task_and_shows_the_task_body()
    {
        var r = RunPanel(Setup + """
            const item = { id: 7, title: 'Seven', lastRun: { id: 'r1' } };
            const p = detailPanel('k', item, card(), { tab: null }, () => {}, [], async () => {}, null, null, { from: 'tasks', taskTab: taskBody() });
            console.log(JSON.stringify(info(p)));
            """);
        if (r is not { } v) return;
        Assert.Equal(["task:Task", "progress:Pipeline", "diff:System diff"], v.GetProperty("tabs").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["task"], v.GetProperty("selected").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(1, v.GetProperty("task").GetInt32());
        Assert.Equal(1, v.GetProperty("ownTask").GetInt32());
        Assert.Equal(0, v.GetProperty("stepper").GetInt32());
    }

    // One panel per case, tab and page: what the bar says and what the body holds.
    private const string Cases = """
        const cases = {
          fresh: { item: { id: 8, title: 'Eight', lastRun: null }, card: card({ outsideAutopilot: true }), tracker: false },
          pooled: { item: { id: 9, title: 'Nine', lastRun: null, inPool: true }, card: card({ outsideAutopilot: false }), tracker: false },
          ran: { item: { id: 10, title: 'Ten', lastRun: { id: 'r1' } }, card: card({ outsideAutopilot: false }), tracker: false },
          tracked: { item: { id: 11, title: 'Eleven', lastRun: null }, card: card({ outsideAutopilot: true }), tracker: true },
        };
        const view = p => ({
          tabs: find(p, e => e.attrs['data-tab']).map(e => `${e.attrs['data-tab']}:${text(e)}`),
          roles: find(p, e => e.attrs['data-tab']).map(e => `${e.tag}:${e.attrs.role}:${has(e, 'ptab')}`),
          empty: find(p, e => e.attrs['data-tab'] && has(e, 'empty')).map(e => e.attrs['data-tab']),
          titles: find(p, e => e.attrs['data-tab']).map(e => e.attrs.title || ''),
          hidden: find(p, e => e.attrs['data-tab']).flatMap(t => find(t, e => has(e, 'sr-only'))).map(text),
          selected: find(p, e => e.attrs['aria-selected'] === 'true').map(e => e.attrs['data-tab']),
          sentences: find(p, e => has(e, 'tab-empty')).map(e => `${e.attrs['data-part']}:${text(e)}`),
          line: find(p, e => e.attrs['data-part'] === 'pipeline-empty' && !has(e, 'tab-empty')).map(text),
          stepper: find(p, e => has(e, 'stepper')).length,
          sections: find(p, e => e.tag === 'h4').length,
          rawDiff: find(p, e => e.attrs['data-part'] === 'raw-diff').length,
          task: find(p, e => e.attrs['data-own'] === 'task-body').length,
        });
        const out = {};
        for (const [name, c] of Object.entries(cases)) {
          out[name] = { tabs: panelTabs(c.item, c.card, null, []) };
          for (const from of ['tasks', 'pipeline']) {
            for (const tab of [null, 'task', 'progress', 'diff']) {
              out[name][`${from}-${tab || 'first'}`] = view(detailPanel('k', c.item, c.card, { tab }, () => {}, [], async () => {}, null, null,
                { from, tracker: c.tracker, taskTab: taskBody(), hash: null }));
            }
          }
        }
        console.log(JSON.stringify(out));

        """;

    private const string NoRunSentence = "No run yet. Triage this task or add it to the pool to start one.";
    private const string NoChangeSentence = "No run yet, so there is no change to show.";
    private const string TrackerSentence = "This work item has not been triaged or run here yet.";

    private static string[] Strings(JsonElement e) => e.EnumerateArray().Select(x => x.GetString()!).ToArray();

    // Every panel of one case, from both pages and on every tab: three tabs, the same marks, the right first tab.
    private static void AssertThreeTabs(JsonElement c, string[] empty, string pipelineFirst)
    {
        Assert.Equal(["task", "progress", "diff"], Strings(c.GetProperty("tabs")));
        foreach (var from in new[] { "tasks", "pipeline" })
        {
            foreach (var tab in new[] { "first", "task", "progress", "diff" })
            {
                var p = c.GetProperty($"{from}-{tab}");
                string Label(string id, string label) => $"{id}:{label}{(empty.Contains(id) ? " (empty)" : "")}";
                Assert.Equal(["task:Task", Label("progress", "Pipeline"), Label("diff", "System diff")], Strings(p.GetProperty("tabs")));
                Assert.Equal(["button:tab:true", "button:tab:true", "button:tab:true"], Strings(p.GetProperty("roles")));
                Assert.Equal(empty, Strings(p.GetProperty("empty")));
                Assert.Equal(empty.Select(_ => " (empty)"), Strings(p.GetProperty("hidden")));
                var first = from == "tasks" ? "task" : pipelineFirst;
                Assert.Equal([tab == "first" ? first : tab], Strings(p.GetProperty("selected")));
            }

            Assert.Equal(1, c.GetProperty($"{from}-task").GetProperty("task").GetInt32());
            Assert.Empty(c.GetProperty($"{from}-task").GetProperty("sentences").EnumerateArray());
        }
    }

    private static void AssertOnlySentence(JsonElement panel, string part, string sentence)
    {
        Assert.Equal([$"{part}:{sentence}"], Strings(panel.GetProperty("sentences")));
        Assert.Equal(0, panel.GetProperty("stepper").GetInt32());
        Assert.Equal(0, panel.GetProperty("sections").GetInt32());
        Assert.Equal(0, panel.GetProperty("rawDiff").GetInt32());
    }

    [Fact]
    public void The_panel_never_renders_fewer_than_three_tabs()
    {
        if (RunPanel(Setup + Cases) is not { } r) return;
        foreach (var name in new[] { "fresh", "pooled", "ran", "tracked" })
        {
            var c = r.GetProperty(name);
            Assert.Equal(["task", "progress", "diff"], Strings(c.GetProperty("tabs")));
            foreach (var from in new[] { "tasks", "pipeline" })
            {
                foreach (var tab in new[] { "first", "task", "progress", "diff" })
                {
                    Assert.Equal(3, c.GetProperty($"{from}-{tab}").GetProperty("tabs").GetArrayLength());
                }
            }
        }
    }

    [Fact]
    public void A_task_with_no_run_job_or_triage_shows_three_tabs_and_the_empty_ones_say_why()
    {
        if (RunPanel(Setup + Cases) is not { } r) return;
        var c = r.GetProperty("fresh");
        AssertThreeTabs(c, ["progress", "diff"], "task");
        foreach (var from in new[] { "tasks", "pipeline" })
        {
            AssertOnlySentence(c.GetProperty($"{from}-progress"), "pipeline-empty", NoRunSentence);
            AssertOnlySentence(c.GetProperty($"{from}-diff"), "diff-empty", NoChangeSentence);
            Assert.Equal(["", "No run yet", "No run yet"], Strings(c.GetProperty($"{from}-task").GetProperty("titles")));
        }
    }

    [Fact]
    public void A_task_in_the_pool_with_no_run_has_the_steps_and_an_empty_System_diff_tab()
    {
        if (RunPanel(Setup + Cases) is not { } r) return;
        var c = r.GetProperty("pooled");
        AssertThreeTabs(c, ["diff"], "progress");
        foreach (var from in new[] { "tasks", "pipeline" })
        {
            var progress = c.GetProperty($"{from}-progress");
            Assert.Equal(1, progress.GetProperty("stepper").GetInt32());
            Assert.Empty(progress.GetProperty("sentences").EnumerateArray());
            Assert.Equal([NoRunSentence], Strings(progress.GetProperty("line")));
            AssertOnlySentence(c.GetProperty($"{from}-diff"), "diff-empty", NoChangeSentence);
        }
    }

    [Fact]
    public void A_task_with_a_run_shows_three_full_tabs_and_keeps_its_first_tab()
    {
        if (RunPanel(Setup + Cases) is not { } r) return;
        var c = r.GetProperty("ran");
        AssertThreeTabs(c, [], "progress");
        foreach (var from in new[] { "tasks", "pipeline" })
        {
            Assert.Equal(1, c.GetProperty($"{from}-progress").GetProperty("stepper").GetInt32());
            Assert.Empty(c.GetProperty($"{from}-progress").GetProperty("line").EnumerateArray());
            Assert.Equal(1, c.GetProperty($"{from}-diff").GetProperty("rawDiff").GetInt32());
            Assert.Empty(c.GetProperty($"{from}-diff").GetProperty("sentences").EnumerateArray());
            Assert.Equal(["", "", ""], Strings(c.GetProperty($"{from}-diff").GetProperty("titles")));
        }
    }

    [Fact]
    public void A_tracker_work_item_never_triaged_or_run_says_so_on_both_empty_tabs()
    {
        if (RunPanel(Setup + Cases) is not { } r) return;
        var c = r.GetProperty("tracked");
        AssertThreeTabs(c, ["progress", "diff"], "task");
        foreach (var from in new[] { "tasks", "pipeline" })
        {
            AssertOnlySentence(c.GetProperty($"{from}-progress"), "pipeline-empty", TrackerSentence);
            AssertOnlySentence(c.GetProperty($"{from}-diff"), "diff-empty", TrackerSentence);
            Assert.Equal(["", "Not triaged or run here yet", "Not triaged or run here yet"], Strings(c.GetProperty($"{from}-task").GetProperty("titles")));
        }
    }

    [Fact]
    public void A_tracker_work_item_in_the_pool_with_no_run_gets_the_local_System_diff_sentence()
    {
        var r = RunPanel(Setup + """
            const p = detailPanel('k', { id: 12, title: 'Twelve', lastRun: null }, card(), { tab: 'diff' }, () => {}, [], async () => {}, null, null, { from: 'tasks', tracker: true });
            console.log(JSON.stringify({ sentences: find(p, e => has(e, 'tab-empty')).map(text) }));
            """);
        if (r is not { } v) return;
        Assert.Equal([NoChangeSentence], Strings(v.GetProperty("sentences")));
    }

    [Fact]
    public void The_empty_tab_styles_use_tokens_and_the_phone_bar_scrolls_instead_of_wrapping()
    {
        var css = CssSheet.Load();
        Assert.Equal("var(--faint)", css.Value(".rp .ptabs .ptab.empty", "color"));
        Assert.Equal("var(--muted)", css.Value(".rp .ptabs .ptab.empty.active", "color"));
        Assert.Equal("var(--text)", css.Value(".rp .ptabs .ptab.empty:hover", "color"));
        Assert.Empty(css.Where(sel => sel.Contains(".ptab.empty::after", StringComparison.Ordinal))); // no ring under the label (#402)
        Assert.Equal("var(--h-tab)", css.Value(".rp .ptabs .ptab", "min-height"));
        Assert.Equal("2px solid var(--blue)", css.Value(".rp .ptabs .ptab:focus-visible", "outline"));
        Assert.Equal("1px dashed var(--line)", css.Value(".pdetail-empty.tab-empty", "border"));
        Assert.Equal("var(--radius-panel)", css.Value(".pdetail-empty.tab-empty", "border-radius"));
        var bar = css.Where(s => s == ".rp .ptabs").SelectMany(x => x.Declarations).ToList(); // the phone rules are in a media block
        Assert.Contains(bar, d => d.Property == "overflow-x" && d.Value == "auto");
        Assert.Contains(bar, d => d.Property == "flex-wrap" && d.Value == "nowrap");
    }

    [Fact]
    public void An_empty_tab_is_clickable_and_a_running_step_clears_the_Pipeline_mark()
    {
        var r = RunPanel(Setup + """
            const item = { id: 8, title: 'Eight', lastRun: null };
            const c = card({ outsideAutopilot: true });
            const state = { tab: null };
            let repaints = 0;
            const p = detailPanel('k', item, c, state, () => repaints++, [], async () => {}, null, null, { from: 'tasks', hash: null });
            find(p, e => e.attrs['data-tab'] === 'diff')[0].listeners.click();
            const running = detailPanel('k', item, c, { tab: null }, () => {}, [], async () => {}, { live: true, cost: { rows: [] } }, null, { from: 'pipeline' });
            console.log(JSON.stringify({ chosen: state.tab, repaints,
              empty: find(running, e => e.attrs['data-tab'] && has(e, 'empty')).map(e => e.attrs['data-tab']),
              selected: find(running, e => e.attrs['aria-selected'] === 'true').map(e => e.attrs['data-tab']),
              requested: resolveTab(item, c, 'diff', 'pipeline'),
              rest: [tabFromRest(['8', 'task']), tabFromRest(['8', 'diff']), tabFromRest(['8'])],
              hashes: [taskHash('k', 8, 'task'), taskHash('k', 8, 'progress'), taskHash('k', 8, 'diff')] }));
            """);
        if (r is not { } v) return;
        Assert.Equal("diff", v.GetProperty("chosen").GetString());
        Assert.Equal(1, v.GetProperty("repaints").GetInt32());
        // A running step makes it a pipeline task even before the card knows.
        Assert.Equal(["diff"], Strings(v.GetProperty("empty")));
        Assert.Equal(["progress"], Strings(v.GetProperty("selected")));
        Assert.Equal("diff", v.GetProperty("requested").GetString());
        Assert.Equal("task", v.GetProperty("rest")[0].GetString());
        Assert.Equal("diff", v.GetProperty("rest")[1].GetString());
        Assert.Equal(JsonValueKind.Null, v.GetProperty("rest")[2].ValueKind);
        Assert.Equal(["#/p/k/pipeline/8/task", "#/p/k/pipeline/8", "#/p/k/pipeline/8/diff"], v.GetProperty("hashes").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public async Task The_task_card_and_the_pool_status_show_the_auto_merge_decision_on_or_off_with_its_reason()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "Merged by itself", body = "Do it." });
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "Needs a person", body = "Do it." });
        var store = new Autopilot.Core.PullRequests.AutoMergeStore(ui.Workspace.ProjectFolder("demo"));
        store.Set("1", new Autopilot.Core.PullRequests.AutoMergeDecision(true, "auto-merge on: checks decide"));
        store.Set("2", new Autopilot.Core.PullRequests.AutoMergeDecision(false, "not auto-merged: the change touches a risk path (src/Security/a.cs)"));
        var ratings = new Autopilot.Core.PullRequests.ChangeRatingStore(ui.Workspace.ProjectFolder("demo"));
        ratings.Set("1", new Autopilot.Core.ChangeRatings(new Autopilot.Core.ChangeRating("medium", "Rare path."), new Autopilot.Core.ChangeRating("low", "Tiny diff.")));
        ratings.Set("2", new Autopilot.Core.ChangeRatings(new Autopilot.Core.ChangeRating("high", "Hot path."), new Autopilot.Core.ChangeRating("high", "Touches data.")));

        // ADR 0247: a required second opinion that did not run is on the card of that task only.
        var folder = Autopilot.Core.Local.ProjectPaths.RunFolder(ui.RepoFolder, "2", ui.Workspace.ProjectFolder("demo"));
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "second-opinion.json"), "{\"notRun\":true,\"model\":\"m\",\"reason\":\"model unavailable\"}");

        var (_, on) = await ui.GetAsync("/api/projects/demo/tasks/1/card");
        var (_, off) = await ui.GetAsync("/api/projects/demo/tasks/2/card");
        Assert.Equal("model unavailable", off.GetProperty("secondOpinionNotRun").GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, on.GetProperty("secondOpinionNotRun").ValueKind);
        var (_, status) = await ui.GetAsync("/api/projects/demo/pool/status");

        Assert.True(on.GetProperty("autoMerge").GetProperty("on").GetBoolean());
        Assert.Equal("auto-merge on: checks decide", on.GetProperty("autoMerge").GetProperty("reason").GetString());
        Assert.False(off.GetProperty("autoMerge").GetProperty("on").GetBoolean());
        Assert.Contains("src/Security/a.cs", off.GetProperty("autoMerge").GetProperty("reason").GetString(), StringComparison.Ordinal);
        var listed = status.GetProperty("autoMerge").EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!);
        Assert.True(listed["1"].GetProperty("on").GetBoolean());
        Assert.False(listed["2"].GetProperty("on").GetBoolean());
        Assert.Contains("risk path", listed["2"].GetProperty("reason").GetString(), StringComparison.Ordinal);
        Assert.Equal("Tiny diff.", on.GetProperty("ratings").GetProperty("shippingRisk").GetProperty("reason").GetString());
        Assert.Equal("high", off.GetProperty("ratings").GetProperty("win").GetProperty("level").GetString());
        // The Pool page lists waiting pull requests with high win first, whatever the risk.
        Assert.Equal(["2", "1"], status.GetProperty("ratings").EnumerateArray().Select(e => e.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task The_card_read_gives_one_task_and_its_card_for_a_task_outside_the_loaded_page()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "Panel task", body = "Do it." });

        var (_, body) = await ui.GetAsync("/api/projects/demo/tasks/1/card");

        Assert.Equal("Panel task", body.GetProperty("item").GetProperty("title").GetString());
        Assert.True(body.GetProperty("card").GetProperty("outsideAutopilot").GetBoolean());
        Assert.Equal(7, body.GetProperty("card").GetProperty("dots").GetArrayLength());
    }

    [Fact]
    public void A_task_opened_by_address_beyond_the_loaded_list_still_gets_its_title_and_Pipeline_tab()
    {
        if (TasksHarness.Run("panel-missing") is not { } r) return;
        Assert.Equal(["task", "progress", "diff"], r.GetProperty("tabs").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("Task nine", r.GetProperty("title").GetString());
        Assert.Contains("GET /tasks/9/card", r.GetProperty("calls").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(1, r.GetProperty("lists").GetInt32());
    }

    // Task 1421: the title alone in the head, one line of main facts under it, the Details window closed in the panel.
    [Fact]
    public void The_head_line_has_the_main_facts_and_Details_holds_the_rest_on_every_tab()
    {
        var r = RunPanel(Setup + """
            const { detailSlots } = await import('./taskdetails.js');
            const item = { id: 7, title: 'Seven', lastRun: { id: 'r1' }, labels: ['depends-on:4'], triage: { label: 'agent-ready', risk: 'low', triagedAt: '2026-11-29T08:30:00Z' } };
            const one = tab => {
              const container = taskBody();
              const s = detailSlots(container);
              s.group.hidden = false; s.group.append(document.createTextNode('group #3'));
              s.updated.append(document.createTextNode('updated now'));
              const fact = document.createElement('dl'); fact.setAttribute('class', 'tfacts'); s.body.append(fact);
              const c = card(); c.detail.meta = [{ text: 'Budget 2 runs' }];
              const p = detailPanel('k', item, c, { tab }, () => {}, [], async () => {}, null, null, { from: 'tasks', taskTab: container });
              const kids = p.kids.filter(k => k && k.tag);
              const line = find(p, e => e.attrs['data-part'] === 'head-line')[0];
              const dialog = find(p, e => e.tag === 'dialog')[0];
              const link = find(p, e => e.attrs['data-part'] === 'open-details')[0];
              return {
                order: kids.map(k => [...k.set][0] || k.tag),
                headTitle: text(find(p, e => has(e, 'rp-head'))[0]),
                line: text(line),
                lineLinks: find(line, e => e.tag === 'a').map(text),
                inHead: find(find(p, e => has(e, 'rp-head'))[0], e => e.attrs['data-part'] === 'open-details').length,
                inDialog: find(dialog, e => has(e, 'tfacts')).length,
                dialogText: text(dialog),
                linkText: text(link),
              };
            };
            console.log(JSON.stringify({ task: one('task'), progress: one('progress'), diff: one('diff') }));
            """);
        if (r is not { } v) return;
        foreach (var tab in new[] { "task", "progress", "diff" })
        {
            var t = v.GetProperty(tab);
            var order = Strings(t.GetProperty("order"));
            Assert.Equal(["tabs", "rp-head", "pdetail-line"], order.Take(3));
            Assert.Equal("Seven✎", t.GetProperty("headTitle").GetString()); // the title and the edit button, no id
            var line = t.GetProperty("line").GetString()!;
            Assert.StartsWith("#7", line, StringComparison.Ordinal);
            Assert.True(line.IndexOf("Agent-ready", StringComparison.Ordinal) < line.IndexOf("low risk", StringComparison.Ordinal));
            Assert.True(line.IndexOf("low risk", StringComparison.Ordinal) < line.IndexOf("group #3", StringComparison.Ordinal));
            Assert.True(line.IndexOf("group #3", StringComparison.Ordinal) < line.IndexOf("after #4", StringComparison.Ordinal));
            Assert.True(line.IndexOf("after #4", StringComparison.Ordinal) < line.IndexOf("updated now", StringComparison.Ordinal));
            Assert.EndsWith("Details", line, StringComparison.Ordinal);
            Assert.Equal(["#7", "#4", "Details"], Strings(t.GetProperty("lineLinks")));
            Assert.Equal(0, t.GetProperty("inHead").GetInt32());
            Assert.Equal(1, t.GetProperty("inDialog").GetInt32());
            Assert.Contains("Budget 2 runs", t.GetProperty("dialogText").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Details_closes_on_Escape_the_cross_and_a_click_outside_and_the_focus_goes_back_to_the_link()
    {
        var r = RunPanel(Setup + """
            const { detailsDialog, openDetails, detailsOpenFor } = await import('./taskdetails.js');
            document.body = document.createElement('body');
            const dialog = detailsDialog(7, { meta: [], body: null });
            dialog.showModal = () => { dialog.open = true; };
            dialog.close = () => { dialog.open = false; dialog.listeners.close(); }; // what the browser does on Escape, too
            const focused = [];
            const link = document.createElement('a');
            link.focus = () => focused.push('link');
            const steps = [];
            const round = (name, close) => {
              openDetails(7, dialog, link);
              steps.push({ name, open: dialog.open, tracked: detailsOpenFor(7) });
              close();
              steps.push({ name: name + '-closed', open: dialog.open, tracked: detailsOpenFor(7), focused: focused.length });
            };
            round('escape', () => dialog.close());
            round('cross', () => find(dialog, e => e.attrs['data-part'] === 'close-details')[0].listeners.click());
            round('outside', () => dialog.listeners.click({ target: dialog }));
            openDetails(7, dialog, link);
            dialog.listeners.click({ target: document.createElement('div') }); // a click inside keeps it open
            steps.push({ name: 'inside', open: dialog.open });
            console.log(JSON.stringify({ steps, focused }));
            """);
        if (r is not { } v) return;
        var steps = v.GetProperty("steps").EnumerateArray().ToDictionary(s => s.GetProperty("name").GetString()!);
        foreach (var name in new[] { "escape", "cross", "outside" })
        {
            Assert.True(steps[name].GetProperty("open").GetBoolean());
            Assert.True(steps[name].GetProperty("tracked").GetBoolean());
            Assert.False(steps[$"{name}-closed"].GetProperty("open").GetBoolean());
            Assert.False(steps[$"{name}-closed"].GetProperty("tracked").GetBoolean());
        }

        Assert.Equal(1, steps["escape-closed"].GetProperty("focused").GetInt32());
        Assert.Equal(2, steps["cross-closed"].GetProperty("focused").GetInt32());
        Assert.Equal(3, steps["outside-closed"].GetProperty("focused").GetInt32());
        Assert.True(steps["inside"].GetProperty("open").GetBoolean());
    }

    [Fact]
    public void The_Tasks_page_draws_its_detail_in_the_shared_panel_on_the_Task_tab()
    {
        if (TasksHarness.Run("panel") is not { } r) return;
        Assert.Equal(["task", "progress", "diff"], r.GetProperty("tabs").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("task", r.GetProperty("selected").GetString());
        Assert.True(r.GetProperty("hasEdit").GetBoolean());
        Assert.Equal(1, r.GetProperty("panels").GetInt32());
        Assert.Equal(["progress"], r.GetProperty("pipelineTabs").EnumerateArray().Select(x => x.GetString()));
    }
}
