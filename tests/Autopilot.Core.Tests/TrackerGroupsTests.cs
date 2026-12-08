using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>The copies of a tracker project follow the tracker's epic and feature parents, read only (ADR 0094).</summary>
public sealed class TrackerGroupsTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private LocalTaskService TrackerProject()
    {
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        var repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        new ProjectRegistry(workspace).Add(new NewProject("shop", repo, TaskSource: ProjectRegistry.AzureDevOpsSource));
        return new LocalTaskService(workspace, "shop");
    }

    private static WorkItem Item(string id, string? parent, string type = "task") =>
        new(id, $"Item {id}", "Body", [], $"https://tracker.example/{id}", "Active") { ParentId = parent, ItemType = type };

    private static readonly WorkItem Epic = Item("1", null, "epic");
    private static readonly WorkItem Feature = Item("2", "1", "feature");

    private sealed class FakeTracker(List<WorkItem> query, List<WorkItem> parents) : IWorkItemSource, IWorkItemGroups
    {
        public int Writes { get; private set; }

        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>([.. query]);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult(query.Concat(parents).FirstOrDefault(i => i.Id == id));

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct)
        {
            Writes++;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<WorkItem>> ListAncestorsAsync(IReadOnlyList<WorkItem> items, CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>([.. parents]);
    }

    private static string Shape(IEnumerable<TaskNode> nodes, LocalTaskService tasks) =>
        string.Join(",", nodes.Select(n => n.Task.ExternalId + (n.IsGroup ? "(" + Shape(n.Children, tasks) + ")" : string.Empty)));

    [Fact]
    public void Parents_outside_the_query_become_groups_and_the_items_sit_below_them()
    {
        var tasks = TrackerProject();

        new TrackerImportService(tasks).Follow([Item("3", "2"), Item("4", "2")], Now, groups: [Feature, Epic]);

        Assert.Equal("1(2(3,4))", Shape(tasks.Tree(), tasks));
        Assert.Contains(TrackerImportService.GroupLabel, tasks.FindByExternalId("2")!.Labels);
        Assert.Contains("kind:epic", tasks.FindByExternalId("1")!.Labels);
        Assert.Contains("kind:feature", tasks.FindByExternalId("2")!.Labels);
        Assert.DoesNotContain(TrackerImportService.GroupLabel, tasks.FindByExternalId("3")!.Labels);
    }

    [Fact]
    public void An_item_moved_to_another_feature_moves_in_the_tree_on_the_next_read()
    {
        var tasks = TrackerProject();
        var follow = new TrackerImportService(tasks);
        var other = Item("5", "1", "feature");
        follow.Follow([Item("3", "2"), Item("4", "2")], Now, groups: [Feature, Epic]);

        follow.Follow([Item("3", "2"), Item("4", "5")], Now, groups: [Feature, other, Epic]);

        Assert.Equal("1(2(3),5(4))", Shape(tasks.Tree(), tasks));
    }

    [Fact]
    public void Group_rows_stay_open_while_the_query_does_not_return_them_and_an_orphan_stays_ungrouped()
    {
        var tasks = TrackerProject();
        var follow = new TrackerImportService(tasks);

        var report = follow.Follow([Item("3", "2"), Item("6", null)], Now, groups: [Feature, Epic]);
        follow.Follow([Item("3", "2"), Item("6", null)], Now, groups: null);

        Assert.Equal(0, report.Closed);
        Assert.False(tasks.FindByExternalId("1")!.Closed);
        Assert.False(tasks.FindByExternalId("2")!.Closed);
        Assert.Equal("6,1(2(3))", Shape(tasks.Tree(), tasks));
        Assert.Null(tasks.FindByExternalId("6")!.ParentNumber);
    }

    [Fact]
    public void A_parent_with_no_copy_leaves_the_item_where_it_was()
    {
        var tasks = TrackerProject();
        var follow = new TrackerImportService(tasks);
        follow.Follow([Item("3", "2")], Now, groups: [Feature, Epic]);

        follow.Follow([Item("3", "99")], Now, groups: []);

        Assert.Equal("1(2(3))", Shape(tasks.Tree(), tasks));
    }

    [Fact]
    public async Task Import_reads_the_ancestors_of_the_query_and_writes_nothing_to_the_tracker()
    {
        var tasks = TrackerProject();
        var tracker = new FakeTracker([Item("3", "2"), Item("4", "2")], [Feature, Epic]);

        var report = await new TrackerImportService(tasks).ImportAsync(tracker, null, dryRun: false, default);

        Assert.Equal(2, report.Created);
        Assert.Equal("1(2(3,4))", Shape(tasks.Tree(), tasks));
        Assert.Equal(0, tracker.Writes);
    }

    [Fact]
    public async Task A_dry_run_stores_no_group()
    {
        var tasks = TrackerProject();
        var tracker = new FakeTracker([Item("3", "2")], [Feature, Epic]);

        await new TrackerImportService(tasks).ImportAsync(tracker, null, dryRun: true, default);

        Assert.Empty(tasks.List(includeClosed: true));
    }
}
