using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>Task 836: the "Ungrouped" row of the Tasks page, drawn by the real tasks-table.js in Node.</summary>
public sealed class TaskUngroupedRowTests
{
    private static JsonElement? Run(string body) => PipelineLiveStepsTests.RunNode(body);

    private const string Setup = """
        const { renderTable, treeRows } = await import('./tasks-table.js');
        const { sortNodes, taskEntries, pruneTree } = await import('./tasks-filter.js');
        const { canMoveTo, expandedStore } = await import('./tree.js');
        const counts = { done: 0, inProgress: 0, needsYou: 0, notStarted: 1 };
        const leaf = id => ({ id, title: 'Task ' + id, counts: null, status: 'not started', children: [] });
        const tree = [
          { id: 5, title: 'gate', counts, status: 'not started', children: [leaf(6)] },
          { id: 0, title: 'Ungrouped', kind: 'ungrouped', counts, status: 'not started', children: [leaf(1), leaf(2)] }];
        const stored = new Map();
        const storage = { getItem: k => stored.get(k) ?? null, setItem: (k, v) => stored.set(k, v) };

        """;

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public void The_Ungrouped_row_draws_last_and_only_folds(string narrow)
    {
        var r = Run(Setup + $"const narrow = {narrow};" + """

            const expanded = expandedStore('k', storage);
            const selected = [], checked = [], moves = [];
            let repaints = 0;
            const draw = () => { const box = document.createElement('div');
              const sorted = sortNodes(tree, { key: 'task', dir: 'asc' }, {}, {}, {});
              renderTable(box, treeRows(sorted, {}, expanded), { narrow, selectMode: true, expanded, nodes: tree,
                check: n => { checked.push(n.id); return document.createElement('input'); },
                onSelect: id => selected.push(id), onMove: (id, p) => moves.push([id, p]), onRepaint: () => { repaints++; } });
              return box; };
            const box = draw();
            const rows = find(box, e => has(e, 'tt-item'));
            const row = find(box, e => e.attrs['data-part'] === 'ungrouped')[0];
            const label = find(row, e => has(e, 'tt-twist'))[0].attrs['aria-label'];
            row.listeners.drop({ preventDefault() {}, dataTransfer: { getData: () => '6' } });
            row.listeners.drop({ preventDefault() {}, dataTransfer: { getData: () => '5' } });
            row.listeners.click({});
            const afterClick = stored.get('k');
            const folded = find(draw(), e => has(e, 'tt-item')).length;
            console.log(JSON.stringify({
              order: rows.map(e => e.attrs['data-id'] ?? e.attrs['data-part']),
              id: row.attrs['data-id'] ?? null, expanded: row.attrs['aria-expanded'], tab: row.attrs.tabindex, title: row.attrs.title,
              label, words: text(row), selected, checked, moves, afterClick, folded, repaints,
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["5", "6", "ungrouped", "1", "2"], v.GetProperty("order").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(JsonValueKind.Null, v.GetProperty("id").ValueKind);
        Assert.Equal("true", v.GetProperty("expanded").GetString());
        Assert.Equal("0", v.GetProperty("tab").GetString());
        Assert.Equal("Tasks without a group. Drag one onto a group to move it.", v.GetProperty("title").GetString());
        Assert.Equal("Collapse Ungrouped", v.GetProperty("label").GetString());
        Assert.Contains("2 tasks", v.GetProperty("words").GetString());
        Assert.DoesNotContain("#", v.GetProperty("words").GetString());
        Assert.Empty(v.GetProperty("selected").EnumerateArray());
        Assert.DoesNotContain(0, v.GetProperty("checked").EnumerateArray().Select(x => x.GetInt32()));
        // Task 6 dropped on it leaves its group; the group 5 dropped on it stays.
        Assert.Equal("""[["6",null]]""", v.GetProperty("moves").GetRawText());
        Assert.Equal("""["ungrouped"]""", v.GetProperty("afterClick").GetString());
        Assert.Equal(3, v.GetProperty("folded").GetInt32());
        Assert.Equal(1, v.GetProperty("repaints").GetInt32());
    }

    [Fact]
    public void The_filters_and_the_move_rule_do_not_count_it_as_a_task_or_a_group()
    {
        var r = Run(Setup + """
            const entries = taskEntries(tree, []);
            console.log(JSON.stringify({
              entries: entries.map(e => e.id + ':' + e.parent),
              pruned: pruneTree(tree, new Set(['6'])).map(n => n.id),
              group: canMoveTo(tree, 5, 0), task: canMoveTo(tree, 6, 0),
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["6:5", "1:none", "2:none"], v.GetProperty("entries").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal([5], v.GetProperty("pruned").EnumerateArray().Select(x => x.GetInt32()));
        Assert.False(v.GetProperty("group").GetBoolean());
        Assert.True(v.GetProperty("task").GetBoolean());
    }
}
