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
    public void The_wide_list_shows_step_dots_joined_by_a_line_with_no_numbers_and_the_step_name_as_a_tooltip()
    {
        var r = Run(Setup + """
            const box = draw({ dots: dots('done', 'done', 'done', 'current'), actionDue: true, actionLabel: 'Review draft',
              status: { text: 'Draft waits for you', tone: 'wait', pill: 'Review draft' } }, false);
            const sd = find(box, e => has(e, 'sd'))[0];
            console.log(JSON.stringify({
              dots: find(sd, e => has(e, 'sd-d')).map(e => e.attrs.title + '|' + e.attrs['data-state']),
              lines: find(sd, e => has(e, 'sd-l')).map(e => [...e.set].join(' ')),
              text: text(sd), oldStrip: find(box, e => has(e, 'tt-strip') || has(e, 'circs') || has(e, 'tt-legend')).length,
            }));
            """);
        if (r is not { } v) return;
        var dots = v.GetProperty("dots").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(7, dots.Length);
        Assert.Equal("Start · done|done", dots[0]);
        Assert.Equal("Merge · waits for you|wait", dots[3]);
        Assert.Equal("Verify dev · not reached|none", dots[4]);
        Assert.Equal(["sd-l done", "sd-l done", "sd-l done", "sd-l", "sd-l", "sd-l"], v.GetProperty("lines").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("", v.GetProperty("text").GetString());
        Assert.Equal(0, v.GetProperty("oldStrip").GetInt32());
    }

    [Fact]
    public void The_step_names_come_from_the_cards_own_dots_so_a_new_step_shows_up_in_the_dots()
    {
        var r = Run(Setup + """
            const eight = ['Start', 'Spec', 'Qualify', 'Implement', 'Merge', 'Verify dev', 'Verify prod', 'Done'].map((step, i) => ({ step, state: i < 2 ? 'done' : i === 2 ? 'current' : 'pending' }));
            const box = draw({ dots: eight }, false);
            console.log(JSON.stringify(find(box, e => has(e, 'sd-d')).map(e => e.attrs['data-step'])));
            """);
        if (r is not { } v) return;
        Assert.Equal(["Start", "Spec", "Qualify", "Implement", "Merge", "Verify dev", "Verify prod", "Done"], v.EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void A_group_row_shows_its_bar_and_n_of_m_and_never_not_started()
    {
        var r = Run("""
            const { renderTable, treeRows } = await import('./tasks-table.js');
            const tree = [{ id: 1, title: 'Group', kind: 'group', counts: { done: 26, inProgress: 0, needsYou: 0, notStarted: 3 }, status: 'not started',
              children: [{ id: 2, title: 'Child', counts: null, status: 'not started', children: [] }] }];
            const open = { get: () => true, set() {} };
            const box = document.createElement('div');
            renderTable(box, treeRows(tree, {}, open), { narrow: false, expanded: open, onSelect() {}, nodes: tree });
            const row = find(box, e => has(e, 'tt-group'))[0];
            console.log(JSON.stringify({ text: text(row), sum: text(find(row, e => has(e, 'tt-gsum'))[0]), bar: find(row, e => has(e, 'tt-prog')).length }));
            """);
        if (r is not { } v) return;
        Assert.Equal("26 of 29", v.GetProperty("sum").GetString());
        Assert.Equal(1, v.GetProperty("bar").GetInt32());
        Assert.DoesNotContain("not started", v.GetProperty("text").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_next_action_pill_says_running_what_a_person_does_or_why_the_task_waits()
    {
        var r = Run(Setup + """
            const pill = (card, running, item, waits) => { const p = tr.nextPill(card, running, item, waits); return p ? p.text + '|' + p.tone : null; };
            console.log(JSON.stringify({
              running: pill({ dots: dots('done', 'done', 'current') }, { id: 1 }),
              draft: pill({ dots: dots('done', 'done', 'done', 'current'), actionDue: true, actionLabel: 'Review draft' }),
              failed: pill({ dots: dots('done', 'problem'), actionDue: true, actionLabel: 'Answer' }),
              parked: pill({ dots: dots('done', 'done', 'current'), status: { text: 'Parked: waits for #568' } }),
              queue: pill({ dots: dots('done', 'done') }, null, { inPool: true }),
              none: pill({ dots: dots('done', 'done') }),
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal("Running|mu", v.GetProperty("running").GetString());
        Assert.Equal("Review the draft|", v.GetProperty("draft").GetString());
        Assert.Equal("Answer the question|rd", v.GetProperty("failed").GetString());
        Assert.Equal("Parked: waits for #568|am", v.GetProperty("parked").GetString());
        Assert.Equal("In the queue|mu", v.GetProperty("queue").GetString());
        Assert.Equal(JsonValueKind.Null, v.GetProperty("none").ValueKind);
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
