using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>
/// The compact Tasks page (task 436): one table with the columns Task, Triage, Autopilot steps, Labels and Last, groups as rows
/// with their tasks indented, the stats strip as the triage filter, and the shared panel only once a task is opened.
/// </summary>
public sealed class CompactTasksPageTests
{
    private static JsonElement? Run(string body) => PipelineLiveStepsTests.RunNode(body);

    private const string Setup = """
        const { renderTable, treeRows, stepsOf, triagePill, lastOf, COLUMNS } = await import('./tasks-table.js');
        const dots = (...states) => ['Intake', 'Triage', 'Spec', 'Build', 'Review', 'Approve', 'Merge', 'Verify', 'Done'].map((step, i) => ({ step, id: step.toLowerCase(), state: states[i] || 'pending' }));

        """;

    [Fact]
    public void The_steps_line_names_the_current_step_and_what_waits_there()
    {
        var r = Run(Setup + """
            const due = stepsOf({ dots: dots('done', 'done', 'done', 'done', 'done', 'done', 'current'), actionDue: true, actionLabel: 'Review draft' }, null);
            const running = stepsOf({ dots: dots('done', 'done', 'done', 'current') }, { step: 'Gate' });
            const failed = stepsOf({ dots: dots('done', 'done', 'done', 'problem') }, null);
            const fresh = stepsOf({ dots: dots('current') }, null);
            const none = stepsOf(undefined, null);
            console.log(JSON.stringify({ due, running, failed, fresh, none }));
            """);
        if (r is not { } v) return;
        Assert.Equal("Merge · Review draft", v.GetProperty("due").GetProperty("stage").GetString());
        Assert.Equal("wait", v.GetProperty("due").GetProperty("tone").GetString());
        Assert.Equal(["ok", "ok", "ok", "ok", "ok", "ok", "wait", "", ""], v.GetProperty("due").GetProperty("dots").EnumerateArray().Select(d => d.GetProperty("cls").GetString()));
        Assert.Equal("Build · Gate", v.GetProperty("running").GetProperty("stage").GetString());
        Assert.Equal("now", v.GetProperty("running").GetProperty("tone").GetString());
        Assert.Equal("bad", v.GetProperty("failed").GetProperty("tone").GetString());
        Assert.Equal("Not started", v.GetProperty("fresh").GetProperty("stage").GetString());
        Assert.Equal("Not started", v.GetProperty("none").GetProperty("stage").GetString());
        Assert.Equal(0, v.GetProperty("none").GetProperty("dots").GetArrayLength());
    }

    [Fact]
    public void The_triage_pill_and_the_last_time_come_from_the_list_item()
    {
        var r = Run(Setup + """
            console.log(JSON.stringify({
              none: triagePill({ triage: null }),
              ready: triagePill({ triage: { label: 'agent-ready' } }),
              human: triagePill({ triage: { label: 'needs-human' } }),
              run: lastOf({ lastRun: { finishedAt: 'R' }, triage: { triagedAt: 'T' } }),
              tri: lastOf({ lastRun: null, triage: { triagedAt: 'T' } }),
              columns: COLUMNS,
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal("Not triaged", v.GetProperty("none").GetProperty("text").GetString());
        Assert.Equal("Agent-ready", v.GetProperty("ready").GetProperty("text").GetString());
        Assert.Equal("Needs a person", v.GetProperty("human").GetProperty("text").GetString());
        Assert.Equal("R", v.GetProperty("run").GetString());
        Assert.Equal("T", v.GetProperty("tri").GetString());
        Assert.Equal(["Task", "Triage", "Autopilot steps", "Labels", "Updated"], v.GetProperty("columns").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void Groups_are_rows_with_a_count_and_progress_and_their_tasks_are_indented_under_them_until_collapsed()
    {
        var r = Run(Setup + """
            const tree = [
              { id: 10, title: 'Group', counts: { done: 1, inProgress: 0, needsYou: 0, notStarted: 1 }, status: 'not started', children: [
                { id: 11, title: 'Open task', counts: null, status: 'not started', dependsOn: [12], children: [] },
                { id: 12, title: 'Closed task', counts: null, status: 'done', closed: true, children: [] } ] },
              { id: 13, title: 'Loose task', counts: null, status: 'not started', children: [] } ];
            const byId = { 11: { id: '11', title: 'Open task', triage: { label: 'agent-ready', stale: true }, labels: ['P1', 'ui'], inPool: true, poolPosition: 3, lastRun: null },
                           13: { id: '13', title: 'Loose task', triage: null, labels: [], lastRun: null } };
            const open = { get: () => true, set() {} };
            const closed = { get: () => false, set() {} };
            const box = document.createElement('div');
            renderTable(box, treeRows(tree, byId, open), { cards: { 11: { dots: dots('done', 'current'), actionDue: true, actionLabel: 'Answer' } }, expanded: open, onSelect() {}, nodes: tree });
            const rows = find(box, e => has(e, 'tt-item'));
            const chip = row => text(find(row, e => has(e, 'tt-tri'))[0] || { kids: [] });
            console.log(JSON.stringify({
              ids: rows.map(e => e.attrs['data-id']),
              kids: rows.map(e => has(e, 'tt-kid')),
              head: find(box, e => e.attrs.role === 'columnheader').map(text),
              groupSum: text(find(rows[0], e => has(e, 'tt-gsum'))[0]),
              groupCount: text(find(rows[0], e => has(e, 'tt-count'))[0]),
              progress: find(rows[0], e => e.attrs.role === 'progressbar').map(e => e.attrs['aria-valuenow'] + '/' + e.attrs['aria-valuemax']),
              openTip: find(rows[1], e => has(e, 'tt-ttl'))[0].attrs.title,
              openTriage: chip(rows[1]),
              openRefresh: find(rows[1], e => e.attrs['data-action'] === 'triage-again' || e.attrs['data-action'] === 'more' || has(e, 'tt-refresh')).length,
              openStage: find(rows[1], e => e.attrs['data-step']).map(e => e.attrs['data-step'] + ':' + e.attrs['data-state']).slice(0, 2).join(),
              labelsShown: find(rows[1], e => has(e, 'tt-label')).length,
              closedStage: text(find(rows[2], e => e.attrs['data-part'] === 'stage')[0]),
              closedRow: has(rows[2], 'tt-closed'),
              looseTriage: chip(rows[3]),
              collapsed: treeRows(tree, byId, closed).map(x => String(x.node.id)),
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["10", "11", "12", "13"], v.GetProperty("ids").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal([false, true, true, false], v.GetProperty("kids").EnumerateArray().Select(x => x.GetBoolean()));
        Assert.Equal(["Task", "Triage", "Autopilot steps", "Updated"], v.GetProperty("head").EnumerateArray().Select(x => x.GetString()).Where(x => x != ""));
        Assert.Equal("", v.GetProperty("groupSum").GetString()); // task 838: "1 of 2 done" is the bar's tooltip, not text
        Assert.Equal("· 2 tasks", v.GetProperty("groupCount").GetString());
        Assert.Equal(["1/2"], v.GetProperty("progress").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("queue #3 \u00b7 depends on #12", v.GetProperty("openTip").GetString());
        Assert.Equal("Ready", v.GetProperty("openTriage").GetString());
        Assert.Equal(0, v.GetProperty("openRefresh").GetInt32()); // a stale verdict keeps its chip; the row has no button (#860)
        Assert.Equal("Intake:done,Triage:wait", v.GetProperty("openStage").GetString());
        Assert.Equal(0, v.GetProperty("labelsShown").GetInt32()); // Labels are off until the View menu turns them on
        Assert.Equal("Done \u00b7 closed", v.GetProperty("closedStage").GetString());
        Assert.True(v.GetProperty("closedRow").GetBoolean());
        Assert.Equal("Not triaged", v.GetProperty("looseTriage").GetString());
        Assert.Equal(["10", "13"], v.GetProperty("collapsed").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void The_page_opens_on_the_whole_table_a_row_opens_the_panel_and_Close_brings_the_table_back()
    {
        if (TasksHarness.Run("table") is not { } r) return;
        Assert.False(r.GetProperty("openDetail").GetBoolean());
        Assert.Equal(0, r.GetProperty("openPanels").GetInt32());
        Assert.Equal(2, r.GetProperty("rows").GetInt32());
        Assert.True(r.GetProperty("clickedDetail").GetBoolean());
        Assert.Equal(1, r.GetProperty("clickedPanels").GetInt32());
        Assert.Equal("1", r.GetProperty("selected").GetString());
        Assert.False(r.GetProperty("closedDetail").GetBoolean());
        Assert.Equal(0, r.GetProperty("closedPanels").GetInt32());
        Assert.Equal(0, r.GetProperty("closeLinks").GetInt32());
        Assert.Equal(1, r.GetProperty("lists").GetInt32());
    }

    [Fact]
    public void Up_to_900px_an_open_task_is_its_own_history_entry_and_All_tasks_and_back_show_the_list_with_its_filters()
    {
        if (TasksHarness.Run("phone") is not { } r) return;
        var filtered = r.GetProperty("filtered").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.NotEmpty(filtered);
        var open = r.GetProperty("open");
        Assert.True(open.GetProperty("detail").GetBoolean());
        Assert.True(open.GetProperty("topHidden").GetBoolean(), "the counts and filters are hidden by CSS while a task is open");
        Assert.Equal(1, open.GetProperty("links").GetInt32());
        Assert.Equal(2, open.GetProperty("entries").GetInt32());
        Assert.StartsWith("#/p/k/tasks/", open.GetProperty("hash").GetString());
        var back = r.GetProperty("back");
        Assert.False(back.GetProperty("detail").GetBoolean());
        Assert.Equal(1, back.GetProperty("entries").GetInt32());
        Assert.Equal(0, back.GetProperty("routed").GetInt32());
        Assert.Equal(500, back.GetProperty("scrolls")[0].GetInt32());
        Assert.Equal(filtered, back.GetProperty("ids").EnumerateArray().Select(x => x.GetString()).ToArray());
        var button = r.GetProperty("button");
        Assert.False(button.GetProperty("detail").GetBoolean());
        Assert.Equal(filtered, button.GetProperty("ids").EnumerateArray().Select(x => x.GetString()).ToArray());
        Assert.Equal(2, button.GetProperty("scrolls").GetArrayLength());
        var closed = r.GetProperty("closed");
        Assert.False(closed.GetProperty("detail").GetBoolean());
        Assert.Equal(1, closed.GetProperty("entries").GetInt32());
        Assert.Equal(1, closed.GetProperty("backs").GetInt32());
        Assert.True(closed.GetProperty("focusOpen").GetBoolean(), "the All tasks link has the focus while the row is hidden");
        Assert.True(closed.GetProperty("focusRow").GetBoolean(), "the row of the closed task has the focus again");
        Assert.Equal(0, r.GetProperty("handlersAfterStop").GetInt32());
    }

    [Fact]
    public void The_stats_strip_is_the_triage_filter_and_replaces_the_page_title_and_the_open_count()
    {
        var js = WwwrootFiles.Read("js/tasks.js");
        Assert.Contains("class: 'tb-stats', 'data-part': 'task-filters'", js);
        Assert.Contains("'aria-pressed': String(on), onclick: () => pickTriage(value)", js);
        Assert.Contains("h('span', { class: 'bt-c tb-stat-count' }, String(data.counts[count]))", js);
        foreach (var label in new[] { "'All'", "'Needs you'", "'Ready'", "'Not triaged'" }) Assert.Contains(label, js);
        Assert.DoesNotContain("h('h1', {}, 'Tasks')", js);
        Assert.DoesNotContain("`${data.counts.all} open`", js);
        Assert.Contains("'+ New task'", js); // the aria-label of the primary button
    }

    [Fact]
    public void A_row_dropped_on_a_group_moves_into_it_and_dropped_on_the_header_leaves_its_group()
    {
        var table = WwwrootFiles.Read("js/tasks-table.js");
        Assert.Contains("if (moved && moved !== id && canMoveTo(nodes, moved, node.id)) onMove(moved, node.id);", table);
        Assert.Contains("if (moved) onMove(moved, null);", table);
        Assert.Contains("onMove: tree && data.localTasks ? (id, parentId) => moveTo([id], parentId) : null", WwwrootFiles.Read("js/tasks.js"));
    }

    [Fact]
    public void Css_fits_the_table_to_the_page_width_uses_32px_rows_and_keeps_44px_targets_on_a_phone()
    {
        var css = WwwrootFiles.Read("app.css");
        string Rule(string selector) => Regex.Match(css, "^" + Regex.Escape(selector) + @" \{([^}]*)\}", RegexOptions.Multiline).Groups[1].Value;
        // The table fills the centred page width (1400 px), like the header (D-048).
        Assert.Contains("max-width: 100%", Rule(".tasks-layout:not(.has-detail):not(.split)"));
        Assert.Contains("display: none", Rule(".tasks-layout:not(.has-detail):not(.split) > .app-right"));
        Assert.Contains("min-height: var(--h-control)", Rule(".tt-row"));
        Assert.Contains("min-height: 28px", Rule(".bt")); // one button system: 28px, 44px on touch (task 646)
        Assert.Contains(":root .bt { height: var(--h-touch); min-height: var(--h-touch); }", css);
        var phone = Regex.Match(css, @"@media \(max-width: 640px\) \{\s*\.tasks-toolbar \{.*?\n\}", RegexOptions.Singleline).Value;
        Assert.Contains("min-height: var(--h-touch); row-gap: 0;", phone);
        Assert.Contains(".tt-hit { min-width: var(--h-touch); min-height: var(--h-touch); }", phone);
        Assert.Contains(".tt-twist { width: var(--h-touch); height: var(--h-touch); }", phone);
        // Tokens only: no colour literal in the new rules.
        var block = css[css.IndexOf("/* Tasks page head (task 436)", StringComparison.Ordinal)..css.IndexOf("/* Task edit History / Comments tabs", StringComparison.Ordinal)];
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b|rgba?\(", block);
    }
}
