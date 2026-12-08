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
    public async Task The_open_count_of_the_tree_equals_the_tasks_the_group_pool_run_adds()
    {
        await using var ui = await NestedAsync();
        var (_, tree) = await ui.GetAsync("/api/projects/demo/tasks/tree");
        var group = tree.EnumerateArray().Single(n => n.GetProperty("id").GetInt32() == 1);
        var counts = group.GetProperty("counts");

        await ui.PostAsync(string.Format(Run, 1), new { });

        var added = await PoolIdsAsync(ui);
        Assert.Equal(3, counts.GetProperty("open").GetInt32());
        Assert.Equal(added.Count, counts.GetProperty("open").GetInt32());
        Assert.Equal(1, counts.GetProperty("done").GetInt32());
        Assert.Equal(0, counts.GetProperty("ready").GetInt32());   // nothing is triaged in this sample
        var (_, summary) = await ui.GetAsync(string.Format(Summary, 1));
        Assert.Equal(summary.GetProperty("openCount").GetInt32(), counts.GetProperty("open").GetInt32());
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

    private const string Run = "/api/projects/demo/pool/group/{0}/run";

    private static async Task<List<string>> PoolIdsAsync(UiFixture ui)
    {
        var (_, pool) = await ui.GetAsync("/api/projects/demo/pool");
        return [.. pool.EnumerateArray().Select(e => e.GetProperty("id").GetString()!)];
    }

    [Fact]
    public async Task Confirm_adds_only_open_descendants_not_already_in_the_pool_and_starts_the_run()
    {
        await using var ui = await NestedAsync();
        await ui.PostAsync("/api/projects/demo/pool", new { id = "5" });   // already in the pool

        var (status, body) = await ui.PostAsync(string.Format(Run, 1), new { });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("pid").GetInt32() > 0);
        // 3, 5, 6 are open leaves; 4 is done, 1 and 2 are groups, 7 is outside the group. 5 stays once.
        Assert.Equal(["3", "5", "6"], (await PoolIdsAsync(ui)).Order(StringComparer.Ordinal));
        Assert.Contains("pool", Assert.Single(ui.Launcher.Launched).Arguments);
    }

    [Fact]
    public async Task The_summary_and_the_started_run_show_the_same_integration_branch_name()
    {
        await using var ui = await NestedAsync();
        var (_, summary) = await ui.GetAsync(string.Format(Summary, 1));
        var shown = summary.GetProperty("integrationBranch").GetString();

        await ui.PostAsync(string.Format(Run, 1), new { });

        var args = Assert.Single(ui.Launcher.Launched).Arguments.ToList();
        Assert.Matches(@"-group-1$", shown);
        Assert.Equal(shown, args[args.IndexOf("--integration-branch") + 1]);
    }

    [Fact]
    public async Task A_whole_pool_run_passes_no_branch_name()
    {
        await using var ui = await NestedAsync();
        await ui.PostAsync("/api/projects/demo/pool", new { id = "5" });

        await ui.PostAsync("/api/projects/demo/pool/run", new { });

        Assert.DoesNotContain("--integration-branch", Assert.Single(ui.Launcher.Launched).Arguments);
    }

    [Fact]
    public async Task Confirm_on_an_empty_or_fully_done_group_is_a_conflict_and_starts_nothing()
    {
        await using var ui = await NestedAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.Close(5);
        tasks.Close(6);

        var (done, doneBody) = await ui.PostAsync(string.Format(Run, 2), new { });
        Assert.Equal(HttpStatusCode.Conflict, done);
        Assert.Contains("done", doneBody.GetProperty("error").GetString());

        // a task that is not a group is refused as a bad request, not started
        var (notGroup, _) = await ui.PostAsync(string.Format(Run, 7), new { });
        Assert.Equal(HttpStatusCode.BadRequest, notGroup);

        Assert.Empty(await PoolIdsAsync(ui));
        Assert.Empty(ui.Launcher.Launched);
    }

    [Fact]
    public async Task Confirm_on_a_busy_project_is_a_conflict_and_leaves_the_pool_alone()
    {
        await using var ui = await NestedAsync();
        ui.AliveProcesses.Add(777);
        new Autopilot.Core.Pool.ProjectRunLock(ui.Workspace, pid => pid == 777, () => 777).Acquire("demo", "pool run");

        var (status, _) = await ui.PostAsync(string.Format(Run, 1), new { });

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Empty(await PoolIdsAsync(ui));
        Assert.Empty(ui.Launcher.Launched);
    }

    [Fact]
    public async Task Confirm_during_a_pause_is_a_conflict_and_leaves_the_pool_alone()
    {
        await using var ui = await NestedAsync();
        new Autopilot.Core.Pool.PoolStateStore(ui.Workspace, "demo").PauseByPerson(DateTimeOffset.UtcNow);

        var (status, body) = await ui.PostAsync(string.Format(Run, 1), new { });

        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Contains("paused", body.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await PoolIdsAsync(ui));
        Assert.Empty(ui.Launcher.Launched);
    }

    [Fact]
    public void Nothing_is_sent_before_the_confirm_click_and_confirm_posts_to_the_group_run_endpoint()
    {
        if (TasksHarness.Run("group-run-confirm") is not { } r) return;

        Assert.Empty(r.GetProperty("writesBefore").EnumerateArray());
        var after = r.GetProperty("writesAfter").EnumerateArray().Select(w => w.GetString()).ToList();
        Assert.Equal(["POST /pool/group/10/run"], after);
        Assert.Equal(0, r.GetProperty("afterConfirm").GetInt32());
    }

    [Fact]
    public void The_group_panel_button_opens_a_read_only_summary_with_confirm_and_cancel()
    {
        if (TasksHarness.Run("group-run-summary") is not { } r) return;

        Assert.Equal("Run pool for this group…", r.GetProperty("label").GetString()); // an item of the group's ⋯ (#860)
        Assert.Equal(0, r.GetProperty("before").GetInt32());                       // closed until the click
        Assert.Equal(["Propose links", "Confirm", "Cancel"], r.GetProperty("buttons").EnumerateArray().Select(b => b.GetString()));
        var text = r.GetProperty("text").GetString()!;
        Assert.Contains("integration/20261201-group-10", text);
        Assert.Contains("Estimated agent runs", text);
        Assert.Empty(r.GetProperty("writes").EnumerateArray());                     // nothing added or started
        Assert.Equal(1, r.GetProperty("summaryCalls").GetArrayLength());
        Assert.Equal(0, r.GetProperty("afterCancel").GetInt32());
    }
}
