using System.Net;
using System.Text.Json;
using Autopilot.Core.Local;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>Task 269, slice 1: the read-only summary of a pool run for a task group, and the panel button that opens it.</summary>
public sealed class GroupRunSummaryTests
{
    private const string Tasks = "/api/projects/demo/tasks";
    private const string Summary = "/api/projects/demo/pool/group/{0}/summary";

    private static async Task<UiFixture> NestedAsync()
    {
        // 1 (group) -> 2 (group) -> 4, 5, 6 ; 1 -> 3 ; 7 is a loose task outside the group
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        for (var i = 1; i <= 7; i++)
        {
            await ui.PostAsync(Tasks, new { title = "Task " + i });
        }

        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.SetParent(2, 1);
        tasks.SetParent(3, 1);
        tasks.SetParent(4, 2);
        tasks.SetParent(5, 2);
        tasks.SetParent(6, 2);
        tasks.Close(4);
        return ui;
    }

    [Fact]
    public async Task The_summary_of_a_nested_group_counts_descendant_leaf_tasks_and_names_the_branch_and_settings()
    {
        await using var ui = await NestedAsync();

        var (status, body) = await ui.GetAsync(string.Format(Summary, 1));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1, body.GetProperty("groupId").GetInt32());
        Assert.Equal(4, body.GetProperty("taskCount").GetInt32());   // 3, 4, 5, 6: the groups themselves do not count
        Assert.Equal(3, body.GetProperty("openCount").GetInt32());
        Assert.Equal(1, body.GetProperty("doneCount").GetInt32());
        Assert.Equal(3, body.GetProperty("toAddCount").GetInt32());
        Assert.Equal(3 * 2, body.GetProperty("estimatedAgentRuns").GetInt32());
        Assert.Matches(@"^integration/\d{8}-group-1$", body.GetProperty("integrationBranch").GetString());
        var settings = body.GetProperty("settings");
        Assert.Equal(1, settings.GetProperty("concurrency").GetInt32());
        Assert.Equal(80, settings.GetProperty("stopAtUsagePercent").GetInt32());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("message").ValueKind);

        var (_, inner) = await ui.GetAsync(string.Format(Summary, 2));
        Assert.Equal(3, inner.GetProperty("taskCount").GetInt32());
        Assert.Matches(@"-group-2$", inner.GetProperty("integrationBranch").GetString());
    }

    [Fact]
    public async Task The_summary_changes_nothing_and_a_fully_done_group_says_so()
    {
        await using var ui = await NestedAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var before = tasks.Get(5)!.Closed;

        await ui.GetAsync(string.Format(Summary, 1));
        var (_, pool) = await ui.GetAsync("/api/projects/demo/pool");

        Assert.Empty(pool.EnumerateArray());                 // nothing was added to the pool
        Assert.Equal(before, tasks.Get(5)!.Closed);

        tasks.Close(5);
        tasks.Close(6);
        var (_, inner) = await ui.GetAsync(string.Format(Summary, 2));
        Assert.Equal(0, inner.GetProperty("openCount").GetInt32());
        Assert.Contains("done", inner.GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_task_that_is_not_a_group_is_refused()
    {
        await using var ui = await NestedAsync();

        var (status, _) = await ui.GetAsync(string.Format(Summary, 7));

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public void The_group_panel_button_opens_a_read_only_summary_with_cancel_only()
    {
        if (TasksHarness.Run("group-run-summary") is not { } r) return;

        Assert.Equal("Run pool for this group", r.GetProperty("label").GetString());
        Assert.Equal(0, r.GetProperty("before").GetInt32());                       // closed until the click
        Assert.Equal(["Cancel"], r.GetProperty("buttons").EnumerateArray().Select(b => b.GetString()));
        var text = r.GetProperty("text").GetString()!;
        Assert.Contains("integration/20261201-group-10", text);
        Assert.Contains("Estimated agent runs", text);
        Assert.Empty(r.GetProperty("writes").EnumerateArray());                     // nothing added or started
        Assert.Equal(1, r.GetProperty("summaryCalls").GetArrayLength());
        Assert.Equal(0, r.GetProperty("afterCancel").GetInt32());
    }
}
