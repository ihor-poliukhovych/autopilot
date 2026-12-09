using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>The workspace copies of a tracker project follow each read of the tracker's list (ADR 0080).</summary>
public sealed class TrackerFollowTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private Ws Workspace => new(Path.Combine(_temp, "ws"));

    private LocalTaskService TrackerProject()
    {
        var repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        new ProjectRegistry(Workspace).Add(new NewProject("shop", repo, TaskSource: ProjectRegistry.AzureDevOpsSource));
        return new LocalTaskService(Workspace, "shop");
    }

    private static WorkItem Item(string id, string title = "Title", string state = "Active") => new(id, title, "Body", [], $"https://tracker.example/{id}", state);

    [Fact]
    public void Listed_items_get_a_copy_and_a_second_read_changes_nothing()
    {
        var tasks = TrackerProject();
        var follow = new TrackerImportService(tasks);

        var first = follow.Follow([Item("701"), Item("702")], Now);
        var second = follow.Follow([Item("701"), Item("702")], Now.AddMinutes(1));

        Assert.Equal(new TrackerFollowReport(2, 0, 0), first);
        Assert.Equal(new TrackerFollowReport(0, 0, 0), second);
        Assert.Equal("Title", tasks.FindByExternalId("702")!.Title);
        Assert.Equal(Now.AddMinutes(1), tasks.LastSyncedAt());
    }

    [Fact]
    public void A_changed_item_updates_its_copy()
    {
        var tasks = TrackerProject();
        var follow = new TrackerImportService(tasks);
        follow.Follow([Item("701")], Now);

        var report = follow.Follow([Item("701", "New title")], Now);

        Assert.Equal(new TrackerFollowReport(0, 1, 0), report);
        Assert.Equal("New title", tasks.FindByExternalId("701")!.Title);
    }

    [Fact]
    public void An_item_that_left_the_list_is_closed_and_reopens_when_it_comes_back()
    {
        var tasks = TrackerProject();
        var follow = new TrackerImportService(tasks);
        follow.Follow([Item("701"), Item("702")], Now);

        var left = follow.Follow([Item("701")], Now);
        var gone = tasks.FindByExternalId("702")!;
        var history = tasks.Show(gone.Number)!.History;
        var again = follow.Follow([Item("701")], Now);
        var back = follow.Follow([Item("701"), Item("702")], Now);

        Assert.Equal(new TrackerFollowReport(0, 0, 1), left);
        Assert.True(gone.Closed);
        Assert.Contains(history, h => h.Summary == "Closed: the tracker's query no longer returns 702.");
        Assert.Equal(new TrackerFollowReport(0, 0, 0), again);
        Assert.Equal(new TrackerFollowReport(0, 1, 0), back);
        Assert.False(tasks.FindByExternalId("702")!.Closed);
        Assert.False(tasks.FindByExternalId("701")!.Closed);
    }

    [Fact]
    public void Closing_a_copy_leaves_the_pool_and_tasks_without_an_external_id_alone()
    {
        var tasks = TrackerProject();
        var follow = new TrackerImportService(tasks);
        follow.Follow([Item("701"), Item("702")], Now);
        var note = tasks.Add("A note kept in the workspace");
        var pool = new PoolService(Workspace, "shop");
        // The pool knows tracker items by tracker id. "2" is a tracker id here; it is also the number of the copy of 702.
        pool.Add("2");
        pool.Add("702");

        follow.Follow([Item("701")], Now);

        Assert.True(tasks.FindByExternalId("702")!.Closed);
        Assert.False(tasks.Get(note.Number)!.Closed);
        Assert.Equal(["2", "702"], pool.List().Select(e => e.WorkItemId));
    }

    [Fact]
    public void An_empty_list_keeps_the_open_copies_with_a_warning_and_the_next_read_closes_the_ones_that_left()
    {
        var tasks = TrackerProject();
        var follow = new TrackerImportService(tasks);
        follow.Follow([Item("701"), Item("702")], Now);

        var report = follow.Follow([], Now);

        Assert.Equal(0, report.Closed);
        Assert.Contains("empty list", report.Warning);
        Assert.Contains("kept", report.Warning);
        Assert.False(tasks.FindByExternalId("701")!.Closed);
        Assert.False(tasks.FindByExternalId("702")!.Closed);
        Assert.DoesNotContain(tasks.Show(tasks.FindByExternalId("702")!.Number)!.History, h => h.Summary.StartsWith("Closed", StringComparison.Ordinal));

        var next = follow.Follow([Item("701")], Now);

        Assert.Equal(1, next.Closed);
        Assert.Null(next.Warning);
        Assert.True(tasks.FindByExternalId("702")!.Closed);
    }

    [Fact]
    public void An_empty_list_with_no_open_copies_changes_nothing_and_does_not_warn()
    {
        var tasks = TrackerProject();
        var follow = new TrackerImportService(tasks);

        var report = follow.Follow([], Now);

        Assert.Equal(new TrackerFollowReport(0, 0, 0), report);
    }

    [Fact]
    public void The_iteration_of_a_listed_item_is_kept_and_dropped_when_it_has_none()
    {
        var tasks = TrackerProject();
        var follow = new TrackerImportService(tasks);

        follow.Follow([Item("701") with { Iteration = "P/2027/8.1" }, Item("702")], Now);
        Assert.Equal("P/2027/8.1", tasks.Iterations()["701"]);
        Assert.False(tasks.Iterations().ContainsKey("702"));

        follow.Follow([Item("701") with { Iteration = "P/2027/8.2" }, Item("702")], Now);
        Assert.Equal("P/2027/8.2", tasks.Iterations()["701"]);
    }
}
