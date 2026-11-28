using System.Net;
using System.Text.Json;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>Automatic grouping of tasks by title scope: preview, apply, hand-made groups and undo.</summary>
public sealed class TaskGroupingTests
{
    private const string Tasks = "/api/projects/demo/tasks";

    [Theory]
    [InlineData("feat(ui): x", "ui")]
    [InlineData("fix(Pool)!: y", "pool")]
    [InlineData("feat: no scope", null)]
    [InlineData("plain title", null)]
    [InlineData("feat(): empty", null)]
    public void Scope_is_taken_from_a_conventional_commit_title(string title, string? scope) =>
        Assert.Equal(scope, TaskGrouping.ScopeOf(title));

    private static async Task<UiFixture> WithTitlesAsync(params string[] titles)
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        foreach (var title in titles)
        {
            await ui.PostAsync(Tasks, new { title });
        }

        return ui;
    }

    private static int?[] Parents(UiFixture ui, int count)
    {
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        return Enumerable.Range(1, count).Select(n => tasks.Get(n)?.ParentNumber).ToArray();
    }

    private static object Choices(JsonElement preview, Func<string, string> rename) => new
    {
        groups = preview.GetProperty("groups").EnumerateArray()
            .Select(g => new { name = rename(g.GetProperty("name").GetString()!), taskIds = g.GetProperty("taskIds").EnumerateArray().Select(i => i.GetInt32()).ToArray() }).ToArray(),
    };

    [Fact]
    public async Task Preview_has_one_group_per_scope_Other_and_Done_and_changes_no_parent()
    {
        await using var ui = await WithTitlesAsync("feat(ui): a", "fix(ui): b", "feat(pool): c", "no scope", "feat(kb): done one");
        new LocalTaskService(ui.Workspace, "demo").Close(5);

        var (status, preview) = await ui.GetAsync(Tasks + "/grouping");

        Assert.Equal(HttpStatusCode.OK, status);
        var groups = preview.GetProperty("groups").EnumerateArray().ToList();
        Assert.Equal(["pool", "ui", "Other", "Done"], groups.Select(g => g.GetProperty("name").GetString()));
        Assert.Equal([1, 2, 1, 1], groups.Select(g => g.GetProperty("count").GetInt32()));
        Assert.Equal(["feat(ui): a", "fix(ui): b"], groups[1].GetProperty("titles").EnumerateArray().Select(t => t.GetString()));
        Assert.Equal(new int?[] { null, null, null, null, null }, Parents(ui, 5));
        Assert.Equal(5, new LocalTaskService(ui.Workspace, "demo").List(includeClosed: true).Count);
    }

    [Fact]
    public async Task Applying_uses_the_edited_names_and_moves_ungrouped_tasks()
    {
        await using var ui = await WithTitlesAsync("feat(ui): a", "feat(pool): b");
        var (_, preview) = await ui.GetAsync(Tasks + "/grouping");

        var (status, _) = await ui.PostAsync(Tasks + "/grouping", Choices(preview, n => n == "ui" ? "Interface" : n));

        Assert.Equal(HttpStatusCode.OK, status);
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var parent = tasks.Get(1)!.ParentNumber!.Value;
        Assert.Equal("Interface", tasks.Get(parent)!.Title);
        Assert.Equal("pool", tasks.Get(tasks.Get(2)!.ParentNumber!.Value)!.Title);
    }

    [Fact]
    public async Task A_task_the_user_grouped_by_hand_is_never_moved_and_rerunning_adds_only_new_tasks()
    {
        await using var ui = await WithTitlesAsync("hand group", "feat(ui): in my group", "feat(ui): free");
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.SetParent(2, 1);
        var (_, preview) = await ui.GetAsync(Tasks + "/grouping");
        Assert.DoesNotContain(preview.GetProperty("groups").EnumerateArray().SelectMany(g => g.GetProperty("taskIds").EnumerateArray()), i => i.GetInt32() is 1 or 2);

        // A stale request that still names task 2 must not move it either.
        await ui.PostAsync(Tasks + "/grouping", new { groups = new[] { new { name = "ui", taskIds = new[] { 2, 3 } } } });

        Assert.Equal(1, tasks.Get(2)!.ParentNumber);
        Assert.Equal("ui", tasks.Get(tasks.Get(3)!.ParentNumber!.Value)!.Title);

        await ui.PostAsync(Tasks, new { title = "fix(ui): later" });
        var (_, again) = await ui.GetAsync(Tasks + "/grouping");
        await ui.PostAsync(Tasks + "/grouping", Choices(again, n => n));
        Assert.Equal(tasks.Get(3)!.ParentNumber, tasks.Get(tasks.Get(5)!.Number)!.ParentNumber);
        Assert.Equal(1, tasks.Get(2)!.ParentNumber);
    }

    [Fact]
    public async Task Undo_restores_parents_and_removes_the_created_groups_with_one_level_only()
    {
        await using var ui = await WithTitlesAsync("feat(ui): a", "no scope");
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var (_, preview) = await ui.GetAsync(Tasks + "/grouping");
        await ui.PostAsync(Tasks + "/grouping", Choices(preview, n => n));
        Assert.Equal(4, tasks.List(includeClosed: true).Count);

        var (undo, _) = await ui.PostAsync(Tasks + "/grouping/undo");

        Assert.Equal(HttpStatusCode.OK, undo);
        Assert.Equal(new int?[] { null, null }, Parents(ui, 2));
        Assert.Equal(2, tasks.List(includeClosed: true).Count);
        var (again, _) = await ui.PostAsync(Tasks + "/grouping/undo");
        Assert.InRange((int)again, 400, 499);
    }
}
