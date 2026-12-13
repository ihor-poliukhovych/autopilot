using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>The Pipeline table of the GoOps look (#571, D-055): rows, the compact list, the mini stepper and its label, stats, filters and sorting.</summary>
public sealed class PipelineListTests
{
    private const string Body = """
        const pl = await import('./pipeline-list.js');
        const { stepRegistry } = await import('./stepnames.js');
        const dots = (...states) => stepRegistry().steps.map((s, i) => ({ step: s.name, id: s.id, state: states[i] || 'pending' }));
        const card = (extra = {}) => ({ dots: dots('done', 'done', 'current'), outsideAutopilot: false, actionDue: false, actionLabel: null, labels: [], cost: null, byPool: true, ...extra });
        const now = new Date('2026-11-29T12:00:00Z');
        const items = [
          { id: 338, title: 'Task source step is confusing', state: 'open', assignedTo: 'Ihor', labels: ['P2', 'ui'], inPool: true, lastRun: null, triage: { label: 'agent-ready', triagedAt: '2026-11-29T10:59:00Z' } },
          { id: 527, title: 'Make gate size limits configurable', state: 'open', assignedTo: 'Ihor', labels: ['gate'], inPool: false, lastRun: null, triage: { label: 'needs-human', triagedAt: '2026-11-29T08:58:00Z', stale: true } },
          { id: 330, title: 'The add-project flow ignores the rules', state: 'open', assignedTo: 'Ana', labels: ['P1', 'ui'], inPool: false, lastRun: { id: 'r9', branch: 'autopilot/330', finishedAt: '2026-11-29T10:34:00Z' }, triage: { label: 'agent-ready', triagedAt: '2026-11-28T10:00:00Z' } },
          { id: 12, title: 'Done one', state: 'closed', assignedTo: null, labels: [], inPool: false, lastRun: { id: 'r2', finishedAt: '2026-11-24T11:00:00Z' }, triage: null },
          { id: 9, title: 'Never started', state: 'open', assignedTo: null, labels: [], inPool: false, lastRun: null, triage: null },
        ];
        const cards = {
          338: card({ cost: '$3.84' }),
          527: card({ dots: dots('problem'), actionDue: true, actionLabel: 'Answer', cost: '$0.21' }),
          330: card({ dots: dots('done', 'done', 'done', 'done', 'current'), actionDue: true, actionLabel: 'Review draft', hasSystemDiff: true, cost: '$4.47', byPool: false }),
          12: card({ dots: dots('done', 'done', 'done', 'done', 'done', 'done', 'done', 'done', 'done'), byPool: false }),
          9: card({ dots: dots('current'), outsideAutopilot: true, byPool: false }),
        };
        const running = new Map([['338', { stage: 'approve', slot: 'slot 2', since: '2026-11-29T11:59:00Z' }]]);
        const cls = e => [...(e.set || [])].join(' ');

        """;

    private static JsonElement? Run(string body) => PipelineLiveStepsTests.RunNode(
        $"const {{ setStepRegistry }} = await import('./stepnames.js');\nsetStepRegistry({WwwrootFiles.StepRegistryJson});\n" + Body + body);

    [Fact]
    public void The_label_under_the_dots_names_the_stage_and_what_happens_there()
    {
        var r = Run("""
            console.log(JSON.stringify(items.map(i => pl.stepLabel(cards[i.id], running.get(String(i.id))))));
            """);
        if (r is not { } v) return;
        Assert.Equal(["Gate · Gate|now", "Triage · Answer the question|hold", "Merge · Review the draft|hold", "Done|done", "Not started|idle"],
            v.EnumerateArray().Select(x => $"{x.GetProperty("text").GetString()}|{x.GetProperty("cls").GetString()}"));
    }

    [Fact]
    public void The_mini_stepper_has_a_dot_per_step_joined_by_lines_and_only_running_work_pulses()
    {
        var r = Run("""
            const states = el => find(el, e => has(e, 'dot')).map(e => e.dataset.state);
            const lines = el => find(el, e => e.tag === 'b').map(e => cls(e));
            console.log(JSON.stringify({
              running: states(pl.miniSteps(cards[338].dots, running.get('338'), cards[338])),
              rerun: states(pl.miniSteps(dots('done', 'problem'), running.get('338'), cards[338])),
              queued: states(pl.miniSteps(cards[338].dots, null, cards[338])),
              waits: states(pl.miniSteps(cards[527].dots, null, cards[527])),
              draft: states(pl.miniSteps(cards[330].dots, null, cards[330])),
              lines: lines(pl.miniSteps(cards[338].dots, null, cards[338])),
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["ok", "ok", "now", "", "", "", ""], v.GetProperty("running").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["ok", "now", "", "", "", "", ""], v.GetProperty("rerun").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["ok", "ok", "", "", "", "", ""], v.GetProperty("queued").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["wait", "", "", "", "", "", ""], v.GetProperty("waits").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["ok", "ok", "ok", "ok", "human", "", ""], v.GetProperty("draft").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["ok", "ok", "", "", "", ""], v.GetProperty("lines").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void A_closed_row_says_how_it_ended_draws_skipped_steps_and_only_the_visible_steps()
    {
        var r = Run("""
            const visibleSteps = ['intake', 'build', 'approve', 'merge', 'done'];
            const closed = (text, ...states) => card({ dots: dots(...states), status: { text, tone: 'idle' }, visibleSteps });
            const skip = closed('Closed', 'done', 'skipped', 'done', 'skipped', 'skipped', 'skipped', 'done');
            const merged = closed('Done · merged', 'done', 'done', 'done', 'done', 'done', 'done', 'done');
            const part = e => find(e, x => x.attrs && x.attrs['data-part'] === 'closed-status');
            const rowOf = (item, c) => pl.tableRow('k', item, c, { now });
            const closedRow = rowOf(items[3], skip);
            console.log(JSON.stringify({
              titles: find(closedRow, e => has(e, 'sd-d')).map(e => e.attrs.title),
              closed: part(closedRow).map(e => cls(e) + '|' + text(e)),
              merged: part(rowOf(items[3], merged)).map(e => cls(e) + '|' + text(e)),
              open: part(rowOf(items[2], closed('Closed', 'done'))).length,
              pill: text(find(pl.listItem('k', items[3], skip, { now }), e => has(e, 'cc-act'))[0]),
            }));
            """);
        if (r is not { } v) return;
        var titles = v.GetProperty("titles").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(5, titles.Length);
        Assert.DoesNotContain(titles, t => t.StartsWith("Verify", StringComparison.Ordinal) || t.StartsWith("Spec", StringComparison.Ordinal));
        Assert.DoesNotContain(titles, t => t.EndsWith("waiting", StringComparison.Ordinal));
        Assert.Contains("Gate · skipped", titles);
        Assert.Equal(["stg idle|Closed"], v.GetProperty("closed").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["stg done|Done · merged"], v.GetProperty("merged").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("open").GetInt32());
        Assert.Equal("Closed", v.GetProperty("pill").GetString());
    }

    [Fact]
    public void A_task_closed_without_a_merge_stands_at_Done_and_reads_Closed()
    {
        var r = Run("""
            const states = Array(9).fill('skipped');
            const c = card({ dots: dots(...states), status: { text: 'Closed', tone: 'idle' } });
            console.log(JSON.stringify({ stage: pl.stageIdOf(c), label: pl.stepLabel(c, null) }));
            """);
        if (r is not { } v) return;
        Assert.Equal("done", v.GetProperty("stage").GetString());
        Assert.Equal("Closed", v.GetProperty("label").GetProperty("text").GetString());
        Assert.Equal("idle", v.GetProperty("label").GetProperty("cls").GetString());
    }

    [Fact]
    public void A_wide_row_has_the_task_the_step_dots_and_the_time_and_the_compact_item_is_the_shared_card()
    {
        var r = Run("""
            const row = pl.tableRow('k', items[2], cards[330], { now });
            const run = pl.tableRow('k', items[0], cards[338], { running: running.get('338'), now });
            const it = pl.listItem('k', items[1], cards[527], { selected: true, now });
            const cells = e => e.kids.filter(k => k && k.tag).map(k => cls(k));
            console.log(JSON.stringify({
              row: cells(row), rowText: text(row), rowCls: cls(row),
              dots: find(row, e => has(e, 'sd-d')).length, lines: find(row, e => has(e, 'sd-l')).length,
              runText: text(find(run, e => has(e, 'num'))[0]), runCls: cls(run),
              it: cells(it), itCls: cls(it), itCurrent: it.attrs['aria-current'], itText: text(it),
            }));
            """);
        if (r is not { } v) return;
        // Task 646 (frame 8): Task, Autopilot steps, Updated; no Next and no Cost column.
        Assert.Equal(["wi", "steps", "num"], v.GetProperty("row").EnumerateArray().Select(x => x.GetString()));
        var text = v.GetProperty("rowText").GetString()!;
        Assert.Contains("#330", text);
        Assert.Contains("The add-project flow ignores the rules", text);
        Assert.DoesNotContain("$4.47", text);
        Assert.Equal(7, v.GetProperty("dots").GetInt32());
        Assert.Equal(6, v.GetProperty("lines").GetInt32());
        Assert.Equal("running", v.GetProperty("runText").GetString());
        Assert.Contains("is-running", v.GetProperty("runCls").GetString());
        // The compact item is the shared task card (task-row.js): #id and age, title, dots, next action.
        Assert.Equal(["cc-meta", "cc-when", "cc-title", "cc-steps", "cc-act am"], v.GetProperty("it").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("cc", v.GetProperty("itCls").GetString()!.Split(' '));
        Assert.Contains("cur", v.GetProperty("itCls").GetString()!.Split(' '));
        Assert.Equal("true", v.GetProperty("itCurrent").GetString());
        Assert.Contains("Answer the question", v.GetProperty("itText").GetString());
    }

    [Fact]
    public void The_Pipeline_compact_list_item_has_the_same_shape_as_the_card_of_the_Tasks_list()
    {
        var r = Run("""
            const tr = await import('./task-row.js');
            const shared = tr.taskCard({ id: 527, title: items[1].title, card: cards[527], running: undefined, item: items[1], age: pl.ageText(items[1], now) });
            const it = pl.listItem('k', items[1], cards[527], { now });
            const shape = e => [e.tag, ...e.kids.filter(k => k && k.tag).map(k => cls(k))].join('|');
            console.log(JSON.stringify({ same: shape(it) === shape(shared), itCls: cls(it), oldParts: find(it, e => has(e, 'ap') || has(e, 'stg') || has(e, 'ring') || has(e, 'circ')).length }));
            """);
        if (r is not { } v) return;
        Assert.True(v.GetProperty("same").GetBoolean());
        Assert.Contains("cc", v.GetProperty("itCls").GetString()!.Split(' '));
        Assert.Equal(0, v.GetProperty("oldParts").GetInt32());
    }

    [Fact]
    public void The_stats_count_the_list_and_take_Needs_you_from_the_Inbox()
    {
        var r = Run("""
            console.log(JSON.stringify(pl.statsOf(items, cards, running, 7).map(s => `${s.label}=${s.n}${s.hot ? '!' : ''}`)));
            """);
        if (r is not { } v) return;
        Assert.Equal(["Work items=5", "Running=1", "Needs you=7!", "Drafts to review=1", "Not started=1", "Stale triage=1"],
            v.EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void The_stats_say_PRs_to_review_when_publisher_draft_is_false()
    {
        var r = Run("""
            console.log(JSON.stringify([pl.statsOf(items, cards, running, 7, null, false), pl.statsOf(items, cards, running, 7, null, true)].map(l => l.map(s => s.label).filter(x => /review/.test(x)))));
            """);
        if (r is not { } v) return;
        Assert.Equal("""[["PRs to review"],["Drafts to review"]]""", v.GetRawText());
    }

    [Fact]
    public void Filters_offer_each_value_with_its_count_and_narrow_the_list_together()
    {
        var r = Run("""
            const o = pl.filterOptions(items, cards, running);
            const opt = list => list.map(x => `${x.text}:${x.count}`);
            const ids = f => items.filter(i => pl.matchesFilters(i, cards[i.id], f, running)).map(i => i.id);
            const none = { state: [], step: [], next: [], label: [], owner: [], running: false, q: '' };
            console.log(JSON.stringify({
              step: opt(o.step), next: opt(o.next), owner: opt(o.owner), label: opt(o.label).slice(0, 3),
              all: ids(none),
              triage: ids({ ...none, step: ['Triage'] }),
              ui: ids({ ...none, label: ['ui'] }),
              uiAna: ids({ ...none, label: ['ui'], owner: ['Ana'] }),
              running: ids({ ...none, running: true }),
              search: [ids({ ...none, q: '527' }), ids({ ...none, q: 'GATE size' })],
            }));
            """);
        if (r is not { } v) return;
        string[] S(string name) => v.GetProperty(name).EnumerateArray().Select(x => x.GetString()!).ToArray();
        int[] I(JsonElement e) => e.EnumerateArray().Select(x => x.GetInt32()).ToArray();
        Assert.Equal(["Triage:2", "Spec:0", "Build:1", "Gate:0", "Merge:1", "Verify:0", "Done:1"], S("step"));
        Assert.Equal(["Running:1", "Answer:1", "Review draft:1", "None:2"], S("next"));
        Assert.Equal(["Ihor:2", "Ana:1", "Nobody:2"], S("owner"));
        Assert.Equal([338, 527, 330, 12, 9], I(v.GetProperty("all")));
        // A filter saved as "Intake" or "Triage" reads as the Triage step, which also holds the task nobody started.
        Assert.Equal([527, 9], I(v.GetProperty("triage")));
        Assert.Equal([338, 330], I(v.GetProperty("ui")));
        Assert.Equal([330], I(v.GetProperty("uiAna")));
        Assert.Equal([338], I(v.GetProperty("running")));
        Assert.Equal([527], I(v.GetProperty("search")[0]));
        Assert.Equal([527], I(v.GetProperty("search")[1]));
    }

    [Fact]
    public void Column_headers_sort_by_item_next_steps_cost_and_last_both_ways()
    {
        var r = Run("""
            const by = (key, dir) => pl.sortRows(items, { key, dir }, cards, running).map(i => i.id);
            console.log(JSON.stringify({
              item: by('item', 'asc'), costDesc: by('cost', 'desc'), last: by('last', 'desc'), steps: by('steps', 'asc'), next: by('next', 'asc'),
              ages: items.map(i => pl.ageText(i, now)),
            }));
            """);
        if (r is not { } v) return;
        int[] I(string name) => v.GetProperty(name).EnumerateArray().Select(x => x.GetInt32()).ToArray();
        Assert.Equal([9, 12, 330, 338, 527], I("item"));
        Assert.Equal([330, 338, 527, 12, 9], I("costDesc"));
        Assert.Equal([338, 330, 527, 12, 9], I("last"));
        Assert.Equal([527, 9, 338, 330, 12], I("steps"));
        Assert.Equal([338, 527, 330, 12, 9], I("next"));
        Assert.Equal(["1h 1m", "3h 2m", "1h 26m", "5d 1h", ""], v.GetProperty("ages").EnumerateArray().Select(x => x.GetString()));
    }
}
