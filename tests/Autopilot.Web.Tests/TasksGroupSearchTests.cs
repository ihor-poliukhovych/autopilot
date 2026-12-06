namespace Autopilot.Web.Tests;

/// <summary>
/// The Tasks search finds a group by its number or title (D-083): the group row shows with all its tasks, and a task
/// found inside a group still shows only under that group.
/// </summary>
public sealed class TasksGroupSearchTests
{
    [Fact]
    public void A_group_found_by_itself_shows_with_all_its_tasks_and_a_task_match_keeps_only_its_branch()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { pruneTree } = await import('./tasks-filter.js');
            const leaf = id => ({ id, title: `Task ${id}`, children: [] });
            const tree = [
              { id: 713, title: 'Research', counts: { open: 2 }, children: [leaf(714), leaf(715)] },
              { id: 720, title: 'Other', counts: { open: 1 }, children: [leaf(721)] },
              leaf(730),
            ];
            const ids = nodes => nodes.map(n => [n.id, n.children.map(c => c.id)]);
            console.log(JSON.stringify({
              group: ids(pruneTree(tree, new Set(['713']))),
              task: ids(pruneTree(tree, new Set(['715']))),
              none: ids(pruneTree(tree, new Set(['999']))),
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal("[[713,[714,715]]]", v.GetProperty("group").GetRawText());
        Assert.Equal("[[713,[715]]]", v.GetProperty("task").GetRawText());
        Assert.Equal("[]", v.GetProperty("none").GetRawText());
    }

    [Fact]
    public void The_open_state_chip_hides_the_closed_tasks_of_an_open_group_and_only_the_search_shows_a_whole_group()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { taskEntries, keptIds, pruneTree, defaultFilter } = await import('./tasks-filter.js');
            const leaf = (id, closed = false) => ({ id, title: `Task ${id}`, closed, children: [] });
            const tree = [{ id: 388, title: 'UI redesign', counts: { open: 1 }, children: [leaf(194, true), leaf(198)] }];
            const items = [{ id: '388', title: 'UI redesign' }, { id: '198', title: 'Task 198' }];
            const entries = taskEntries(tree, items);
            const show = f => pruneTree(tree, keptIds(entries, f, {}, {})).map(n => [n.id, n.children.map(c => c.id)]);
            console.log(JSON.stringify({
              open: show(defaultFilter()),
              search: show({ ...defaultFilter(), q: '#388' }),
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal("[[388,[198]]]", v.GetProperty("open").GetRawText());
        Assert.Equal("[[388,[194,198]]]", v.GetProperty("search").GetRawText());
    }
}
