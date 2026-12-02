using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>The Pipeline table of the GoOps look (#571, D-055): rows, the compact list, the mini stepper and its label, stats, filters and sorting.</summary>
public sealed class PipelineListTests
{
    private const string Fixture = """
        const pl = await import('./pipeline-list.js');
        const names = ['Start', 'Qualify', 'Implement', 'Merge', 'Verify dev', 'Verify prod', 'Done'];
        const dots = (...states) => names.map((step, i) => ({ step, state: states[i] || 'pending' }));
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
          527: card({ dots: dots('done', 'problem'), actionDue: true, actionLabel: 'Answer', cost: '$0.21' }),
          330: card({ dots: dots('done', 'done', 'done', 'current'), actionDue: true, actionLabel: 'Review draft', hasSystemDiff: true, cost: '$4.47', byPool: false }),
          12: card({ dots: dots('done', 'done', 'done', 'done', 'done', 'done', 'done'), byPool: false }),
          9: card({ dots: dots('current'), outsideAutopilot: true, byPool: false }),
        };
        const running = new Map([['338', { stage: 'gate', slot: 'slot 2', since: '2026-11-29T11:59:00Z' }]]);
        const cls = e => [...(e.set || [])].join(' ');

        """;

    private static JsonElement? Run(string body) => PipelineLiveStepsTests.RunNode(Fixture + body);

    [Fact]
    public void The_label_under_the_dots_names_the_stage_and_what_happens_there()
    {
        var r = Run("""
            console.log(JSON.stringify(items.map(i => pl.stepLabel(cards[i.id], running.get(String(i.id))))));
            """);
        if (r is not { } v) return;
        Assert.Equal(["Implement · Gate|now", "Qualify · Answer the question|wait", "Merge · Review the draft|wait", "Done|done", "Not started|idle"],
            v.EnumerateArray().Select(x => $"{x.GetProperty("text").GetString()}|{x.GetProperty("cls").GetString()}"));
    }

    [Fact]
    public void Each_step_circle_has_a_tooltip_with_the_step_name_and_the_legend_names_all_seven_steps()
    {
        var r = Run("""
            const titles = find(pl.miniSteps(cards[338].dots, null, cards[338]), e => has(e, 'dot')).map(e => e.attrs.title);
            const flat = e => (e.text !== undefined ? e.text : (e.kids || []).map(flat).join(''));
            console.log(JSON.stringify({ titles, legend: flat(pl.stepLegend()) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["Start", "Qualify", "Implement", "Merge", "Verify dev", "Verify prod", "Done"],
            v.GetProperty("titles").EnumerateArray().Select(x => x.GetString()));
        var legend = v.GetProperty("legend").GetString()!;
        foreach (var n in new[] { "Start", "Qualify", "Implement", "Merge", "Verify dev", "Verify prod", "Done" })
            Assert.Contains(n, legend);
    }

    [Fact]
    public void The_mini_stepper_has_seven_dots_joined_by_lines_and_only_running_work_pulses()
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
        Assert.Equal(["ok", "wait", "", "", "", "", ""], v.GetProperty("waits").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["ok", "ok", "ok", "wait", "", "", ""], v.GetProperty("draft").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["ok", "ok", "", "", "", ""], v.GetProperty("lines").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void A_table_row_has_the_five_columns_and_the_compact_item_the_list_parts()
    {
        var r = Run("""
            const row = pl.tableRow('k', items[2], cards[330], { now });
            const run = pl.tableRow('k', items[0], cards[338], { running: running.get('338'), now });
            const it = pl.listItem('k', items[1], cards[527], { selected: true, now });
            const cells = e => e.kids.filter(k => k && k.tag).map(k => cls(k));
            console.log(JSON.stringify({
              row: cells(row), rowText: text(row), rowCls: cls(row),
              diff: find(row, e => e.attrs['data-action'] === 'card-diff').map(e => e.attrs.href),
              next: find(row, e => e.tag === 'a' && has(e, 'outline')).map(text),
              runNext: text(find(run, e => has(e, 'next'))[0]), runCls: cls(run),
              it: cells(it), itCls: cls(it), itCurrent: it.attrs['aria-current'],
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["wi", "next", "steps", "num has", "num"], v.GetProperty("row").EnumerateArray().Select(x => x.GetString()));
        var text = v.GetProperty("rowText").GetString()!;
        Assert.Contains("#330", text);
        Assert.Contains("The add-project flow ignores the rules", text);
        Assert.Contains("Ana", text);
        Assert.Contains("autopilot/330", text);
        Assert.Contains("$4.47", text);
        Assert.Contains("1h 26m", text);
        Assert.Equal(["#/p/k/pipeline/330/diff"], v.GetProperty("diff").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["Review draft"], v.GetProperty("next").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("Slot 2", v.GetProperty("runNext").GetString());
        Assert.Contains("is-running", v.GetProperty("runCls").GetString());
        // The compact item is the shared one-line tree row: gap, #id, title, ring (no step dots, no label line).
        Assert.Equal(["tt-twist-gap", "tt-id", "tt-ttl", "dot ring wait"], v.GetProperty("it").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("cur", v.GetProperty("itCls").GetString());
        Assert.Equal("true", v.GetProperty("itCurrent").GetString());
    }

    [Fact]
    public void The_Pipeline_list_renders_the_shared_one_line_row_with_the_ring()
    {
        var r = Run("""
            const tr = await import('./task-row.js');
            const shared = tr.treeTaskRow({ id: 527, title: items[1].title, ring: tr.ringOf(cards[527], undefined) });
            const it = pl.listItem('k', items[1], cards[527], { now });
            const run = pl.listItem('k', items[0], cards[338], { running: running.get('338'), now });
            const shape = e => [e.tag, ...e.kids.filter(k => k && k.tag).map(k => cls(k))].join('|');
            const ring = e => find(e, x => has(x, 'ring'))[0];
            console.log(JSON.stringify({
              same: shape(it) === shape(shared), itCls: cls(it),
              dots: find(it, e => has(e, 'ap')).length + find(it, e => has(e, 'stg')).length + find(it, e => has(e, 'top')).length,
              dotCount: find(it, e => has(e, 'dot')).length,
              ring: [ring(it).attrs['data-state'], ring(it).attrs.title], runRing: [ring(run).attrs['data-state'], ring(run).attrs.title],
              text: text(it),
            }));
            """);
        if (r is not { } v) return;
        Assert.True(v.GetProperty("same").GetBoolean());
        Assert.Contains("tree-row", v.GetProperty("itCls").GetString());
        Assert.Equal(0, v.GetProperty("dots").GetInt32());
        Assert.Equal(1, v.GetProperty("dotCount").GetInt32());
        Assert.Equal(["wait", "Step 2 of 7: Qualify · failed"], v.GetProperty("ring").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("now", v.GetProperty("runRing")[0].GetString());
        Assert.Contains("#527", v.GetProperty("text").GetString());
    }

    [Fact]
    public void The_stats_count_the_list_and_Needs_you_counts_the_rows_with_an_action_due()
    {
        var r = Run("""
            console.log(JSON.stringify(pl.statsOf(items, cards, running).map(s => `${s.label}=${s.n}${s.hot ? '!' : ''}`)));
            """);
        if (r is not { } v) return;
        // #626: Needs you is the rows with actionDue (527 and 330), not the Inbox count.
        Assert.Equal(["Work items=5", "Running=1", "Needs you=2!", "Drafts to review=1", "Not started=1", "Stale triage=1"],
            v.EnumerateArray().Select(x => x.GetString()));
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
              qualify: ids({ ...none, step: ['Qualify'] }),
              ui: ids({ ...none, label: ['ui'] }),
              uiAna: ids({ ...none, label: ['ui'], owner: ['Ana'] }),
              running: ids({ ...none, running: true }),
              search: [ids({ ...none, q: '527' }), ids({ ...none, q: 'GATE size' })],
            }));
            """);
        if (r is not { } v) return;
        string[] S(string name) => v.GetProperty(name).EnumerateArray().Select(x => x.GetString()!).ToArray();
        int[] I(JsonElement e) => e.EnumerateArray().Select(x => x.GetInt32()).ToArray();
        Assert.Equal(["Start:1", "Qualify:1", "Implement:1", "Merge:1", "Verify dev:0", "Verify prod:0", "Done:1"], S("step"));
        Assert.Equal(["Running:1", "Answer:1", "Review draft:1", "None:2"], S("next"));
        Assert.Equal(["Ihor:2", "Ana:1", "Nobody:2"], S("owner"));
        Assert.Equal([338, 527, 330, 12, 9], I(v.GetProperty("all")));
        Assert.Equal([527], I(v.GetProperty("qualify")));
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
        Assert.Equal([9, 527, 338, 330, 12], I("steps"));
        Assert.Equal([338, 527, 330, 12, 9], I("next"));
        Assert.Equal(["1h 1m", "3h 2m", "1h 26m", "5d 1h", ""], v.GetProperty("ages").EnumerateArray().Select(x => x.GetString()));
    }
}
