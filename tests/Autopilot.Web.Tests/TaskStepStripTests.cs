using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>Tasks 623, 626, 632: the step strip with names in the wide list, numbered circles in the compact list, and the colour rule.</summary>
public sealed class TaskStepStripTests
{
    private static JsonElement? Run(string body) => PipelineLiveStepsTests.RunNode(body);

    private const string Setup = """
        const { renderTable, treeRows } = await import('./tasks-table.js');
        const tr = await import('./task-row.js');
        const names = ['Start', 'Qualify', 'Implement', 'Merge', 'Verify dev', 'Verify prod', 'Done'];
        const dots = (...states) => names.map((step, i) => ({ step, state: states[i] || 'pending' }));
        const draw = (card, narrow) => {
          const tree = [{ id: 7, title: 'Task seven', counts: null, status: 'x', children: [] }];
          const byId = { 7: { id: '7', title: 'Task seven', labels: [], lastRun: null } };
          const box = document.createElement('div');
          renderTable(box, treeRows(tree, byId, null), { narrow, cards: { 7: card }, onSelect() {}, nodes: tree });
          return box;
        };

        """;

    [Fact]
    public void The_wide_list_shows_the_step_strip_with_step_names_and_no_ring()
    {
        var r = Run(Setup + """
            const box = draw({ dots: dots('done', 'done', 'done', 'current'), actionDue: true, actionLabel: 'Review draft',
              status: { text: 'Draft waits for you', tone: 'wait', pill: 'Review draft' } }, false);
            const pills = find(box, e => e.attrs['data-step'] && e.attrs.role === 'listitem' && has(e, 'st'));
            console.log(JSON.stringify({
              pills: pills.map(e => text(e) + ':' + e.attrs.class),
              note: find(box, e => e.attrs['data-part'] === 'status').map(e => text(e) + '|' + e.attrs.class),
              rings: find(box, e => has(e, 'ring')).length,
              legend: find(box, e => e.attrs['data-part'] === 'legend').length,
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["Start:st g", "Qualify:st g", "Implement:st g", "Review draft:st a"], v.GetProperty("pills").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["Draft waits for you|act wait"], v.GetProperty("note").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("rings").GetInt32());
        Assert.Equal(0, v.GetProperty("legend").GetInt32());
    }

    [Fact]
    public void The_compact_list_shows_numbered_circles_with_a_tooltip_each_and_one_legend()
    {
        var r = Run(Setup + """
            const box = draw({ dots: dots('done', 'done', 'done', 'current'), actionDue: true, actionLabel: 'Review draft',
              status: { text: 'Draft waits for you', tone: 'wait', pill: 'Review draft' } }, true);
            const circs = find(box, e => has(e, 'circ'));
            console.log(JSON.stringify({
              nums: circs.map(text), titles: circs.map(e => e.attrs.title),
              legend: find(box, e => e.attrs['data-part'] === 'legend').map(text),
              pills: find(box, e => has(e, 'st')).length,
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["1", "2", "3", "4", "5", "6", "7"], v.GetProperty("nums").EnumerateArray().Select(x => x.GetString()));
        var titles = v.GetProperty("titles").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Equal("1 Start · done", titles[0]);
        Assert.Equal("4 Review draft · current", titles[3]);
        Assert.Equal("5 Verify dev", titles[4]);
        Assert.Equal(["1 Start · 2 Qualify · 3 Implement · 4 Merge · 5 Verify dev · 6 Verify prod · 7 Done"], v.GetProperty("legend").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("pills").GetInt32());
    }

    [Fact]
    public void A_phone_row_carries_the_circles_in_the_same_cell_for_CSS_to_show()
    {
        var r = Run(Setup + """
            const box = draw({ dots: dots('done', 'done', 'current') }, false);
            console.log(JSON.stringify({ circles: find(box, e => e.attrs['data-part'] === 'phone-circles').length, circ: find(box, e => has(e, 'circ')).length }));
            """);
        if (r is not { } v) return;
        Assert.Equal(1, v.GetProperty("circles").GetInt32());
        Assert.Equal(7, v.GetProperty("circ").GetInt32());
    }

    [Fact]
    public void Colours_follow_the_status_red_failure_amber_waits_green_merged()
    {
        var r = Run(Setup + """
            const cls = card => tr.stripOf(card).pills.map(p => p.text + ':' + p.cls).join();
            console.log(JSON.stringify({
              merged: cls({ dots: dots('done', 'done', 'done', 'done'), status: { text: 'Merged into pool as 3f2a9c1', tone: 'ok', pill: 'Merged' } }),
              draft: cls({ dots: dots('done', 'done', 'done', 'current'), actionDue: true, status: { text: 'Draft waits for you', tone: 'wait', pill: 'Review draft' } }),
              gate: cls({ dots: dots('done', 'done', 'problem'), actionDue: true, status: { text: 'Rejected by the gate', tone: 'bad', pill: 'Gate failed' } }),
              parked: cls({ dots: dots('done', 'done'), status: { text: 'Parked: waits for #515', tone: 'idle' } }),
              none: cls({ dots: dots() }),
              parkedNote: tr.stripOf({ dots: dots('done', 'done'), status: { text: 'Parked: waits for #515', tone: 'idle' } }).note,
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal("Start:g,Qualify:g,Implement:g,Merged:g", v.GetProperty("merged").GetString());
        Assert.Equal("Start:g,Qualify:g,Implement:g,Review draft:a", v.GetProperty("draft").GetString());
        Assert.Equal("Start:g,Qualify:g,Gate failed:r", v.GetProperty("gate").GetString());
        Assert.Equal("Start:g,Qualify:g", v.GetProperty("parked").GetString());
        Assert.Equal("Parked: waits for #515", v.GetProperty("parkedNote").GetProperty("text").GetString());
    }

    [Fact]
    public void A_group_row_with_done_tasks_never_says_not_started_next_to_its_bar()
    {
        var r = Run(Setup + """
            const tree = [
              { id: 1, title: 'Group A', counts: { done: 28, inProgress: 0, needsYou: 0, notStarted: 2 }, status: 'not started', children: [] },
              { id: 2, title: 'Group B', counts: { done: 0, inProgress: 0, needsYou: 0, notStarted: 3 }, status: 'not started', children: [] }];
            const box = document.createElement('div');
            renderTable(box, treeRows(tree, {}, null), { narrow: false, cards: {}, onSelect() {}, nodes: tree });
            const rows = find(box, e => has(e, 'tt-item'));
            console.log(JSON.stringify({
              stage: rows.map(row => find(row, e => e.attrs['data-part'] === 'stage').map(text).join()),
              meta: rows.map(row => text(find(row, e => has(e, 'tt-meta'))[0])),
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["", "not started"], v.GetProperty("stage").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("28 of 30 done", v.GetProperty("meta")[0].GetString());
    }

    [Fact]
    public void A_group_of_29_with_26_done_or_with_a_child_run_never_says_not_started()
    {
        var r = Run(Setup + """
            const kids = n => Array.from({ length: n }, (_, i) => ({ id: 100 + i, title: 'k' + i, counts: null, status: 'x', children: [] }));
            const tree = [
              { id: 1, title: 'Done most', counts: { done: 26, inProgress: 0, needsYou: 0, notStarted: 3 }, status: 'not started', children: kids(29) },
              { id: 2, title: 'A child ran', counts: { done: 0, inProgress: 0, needsYou: 0, notStarted: 2 }, status: 'not started', children: [{ id: 200, title: 'a', counts: null, status: 'x', children: [] }, { id: 201, title: 'b', counts: null, status: 'x', children: [] }] },
              { id: 3, title: 'No run', counts: { done: 0, inProgress: 0, needsYou: 0, notStarted: 1 }, status: 'not started', children: [{ id: 300, title: 'c', counts: null, status: 'x', children: [] }] }];
            const cards = { 200: { dots: dots('done', 'done', 'problem') } };
            const box = document.createElement('div');
            renderTable(box, treeRows(tree, {}, null), { narrow: false, cards, onSelect() {}, nodes: tree });
            const rows = find(box, e => has(e, 'tt-group'));
            console.log(JSON.stringify(rows.map(row => find(row, e => e.attrs['data-part'] === 'stage').map(text).join())));
            """);
        if (r is not { } v) return;
        Assert.Equal(["", "", "not started"], v.EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void The_Tasks_toolbar_has_the_Close_merged_button_that_confirms_before_it_closes()
    {
        var button = WwwrootFiles.Read("js/closemerged.js");
        Assert.Contains("Close tasks that are already merged", button);
        Assert.Contains("ask({", button);
        Assert.True(button.IndexOf("ask({", StringComparison.Ordinal) < button.IndexOf("close-merged`", StringComparison.Ordinal), "the confirm comes before the POST");
        Assert.Contains("closeMergedButton(", WwwrootFiles.Read("js/tasks.js"));
    }
}
