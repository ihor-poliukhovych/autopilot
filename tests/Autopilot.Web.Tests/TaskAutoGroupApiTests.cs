using System.Net;
using System.Text.Json;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>Task 836: a new task goes to the group of its title scope, and the loose ones show under "Ungrouped".</summary>
public sealed class TaskAutoGroupApiTests
{
    private const string Tasks = "/api/projects/demo/tasks";

    private static async Task<UiFixture> ProjectAsync(bool autoGroup = true)
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync(autoGroup: autoGroup);
        return ui;
    }

    private static int[] Ids(JsonElement nodes) => [.. nodes.EnumerateArray().Select(n => n.GetProperty("id").GetInt32())];

    [Fact]
    public async Task The_root_of_the_tree_has_only_groups_and_one_Ungrouped_node_for_the_loose_tasks()
    {
        await using var ui = await ProjectAsync();
        await ui.PostAsync(Tasks, new { title = "Loose first" });   // 1
        await ui.PostAsync(Tasks, new { title = "fix(gate): x" });  // 2, group 3
        await ui.PostAsync(Tasks, new { title = "Loose second" });  // 4
        new LocalTaskService(ui.Workspace, "demo").Close(4);

        var (_, tree) = await ui.GetAsync(Tasks + "/tree");

        Assert.Equal([3, 0], Ids(tree));
        Assert.Equal([2], Ids(tree[0].GetProperty("children")));
        var ungrouped = tree[1];
        Assert.Equal("Ungrouped", ungrouped.GetProperty("title").GetString());
        Assert.Equal("ungrouped", ungrouped.GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, ungrouped.GetProperty("parentId").ValueKind);
        Assert.Equal([1, 4], Ids(ungrouped.GetProperty("children")));
        Assert.All(ungrouped.GetProperty("children").EnumerateArray(), c => Assert.Equal(JsonValueKind.Null, c.GetProperty("parentId").ValueKind));
        var counts = ungrouped.GetProperty("counts");
        Assert.Equal(1, counts.GetProperty("done").GetInt32());
        Assert.Equal(1, counts.GetProperty("notStarted").GetInt32());
        Assert.Equal(1, counts.GetProperty("open").GetInt32());
        Assert.Equal(3, new LocalTaskService(ui.Workspace, "demo").List(includeClosed: true).Count(t => t.Title != "gate")); // no row for the node
        Assert.Equal(4, new LocalTaskService(ui.Workspace, "demo").List(includeClosed: true).Count);
    }

    [Fact]
    public async Task Without_a_loose_task_there_is_no_Ungrouped_node()
    {
        await using var ui = await ProjectAsync();
        await ui.PostAsync(Tasks, new { title = "fix(gate): x" });

        var (_, tree) = await ui.GetAsync(Tasks + "/tree");

        Assert.Equal([2], Ids(tree));
    }

    [Fact]
    public async Task With_auto_group_off_a_new_task_stays_at_the_root_and_appears_under_Ungrouped()
    {
        await using var ui = await ProjectAsync(autoGroup: false);

        await ui.PostAsync(Tasks, new { title = "fix(gate): x" });
        var (_, tree) = await ui.GetAsync(Tasks + "/tree");

        Assert.Null(new LocalTaskService(ui.Workspace, "demo").Get(1)!.ParentNumber);
        Assert.Equal([0], Ids(tree));
        Assert.Equal([1], Ids(tree[0].GetProperty("children")));
    }

    [Fact]
    public async Task Zero_is_never_a_parent_and_has_no_group_run()
    {
        await using var ui = await ProjectAsync();
        await ui.PostAsync(Tasks, new { title = "Loose" });

        var (move, _) = await ui.PostAsync(Tasks + "/1/parent", new { parentId = 0 });
        var (summary, _) = await ui.GetAsync("/api/projects/demo/pool/group/0/summary");
        var (run, _) = await ui.PostAsync("/api/projects/demo/pool/group/0/run", new { });

        Assert.InRange((int)move, 400, 499);
        Assert.InRange((int)summary, 400, 499);
        Assert.InRange((int)run, 400, 499);
        Assert.Null(new LocalTaskService(ui.Workspace, "demo").Get(1)!.ParentNumber);
    }

    [Fact]
    public async Task Moving_a_new_task_into_another_group_leaves_no_empty_scope_group_behind()
    {
        await using var ui = await ProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        await ui.PostAsync(Tasks, new { title = "My group" });      // 1
        await ui.PostAsync(Tasks, new { title = "fix(gate): x" });  // 2, group 3

        var (status, _) = await ui.PostAsync(Tasks + "/2/parent", new { parentId = 1 });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1, tasks.Get(2)!.ParentNumber);
        Assert.Null(tasks.Get(3));
    }

    [Fact]
    public async Task A_scope_group_a_person_used_is_kept_when_its_last_task_leaves()
    {
        await using var ui = await ProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        await ui.PostAsync(Tasks, new { title = "fix(gate): x" });  // 1, group 2
        tasks.Comment(2, "Keep this one.");

        await ui.PostAsync(Tasks + "/1/parent", new { parentId = (int?)null });

        Assert.NotNull(tasks.Get(2));
    }
}
