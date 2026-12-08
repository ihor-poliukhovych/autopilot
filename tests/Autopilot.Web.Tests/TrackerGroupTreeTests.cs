using System.Net;
using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>The task tree of a tracker project: groups from the tracker's parents, read only (ADR 0094).</summary>
public sealed class TrackerGroupTreeTests
{
    private sealed class Tracker : IWorkItemSource, IWorkItemSourceFactory, IWorkItemGroups
    {
        public List<WorkItem> Open { get; } = [];

        public List<WorkItem> Parents { get; } = [];

        public int Writes { get; private set; }

        public IWorkItemSource Create(string repositoryFolder, AutopilotConfig config, string dataFolder, LocalTaskService? tasks) => this;

        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>([.. Open]);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult(Open.Concat(Parents).FirstOrDefault(i => i.Id == id));

        public Task<IReadOnlyList<WorkItem>> ListAncestorsAsync(IReadOnlyList<WorkItem> items, CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>([.. Parents]);

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct)
        {
            Writes++;
            return Task.CompletedTask;
        }
    }

    private static WorkItem Item(string id, string? parent, string type = "task") =>
        new(id, $"Item {id}", "Body of " + id, [], $"https://tracker.example/{id}", "Active") { ParentId = parent, ItemType = type };

    private static async Task<(UiFixture Ui, Tracker Tracker)> ProjectAsync()
    {
        var tracker = new Tracker { Open = { Item("3", "2"), Item("4", "2") }, Parents = { Item("2", "1", "feature"), Item("1", null, "epic") } };
        var ui = new UiFixture(sources: tracker, cacheTtl: TimeSpan.Zero);
        var (created, body) = await ui.PostAsync("/api/projects", ui.Draft("shop", "azure-devops"));
        Assert.True(created == HttpStatusCode.Created, body.ToString());
        return (ui, tracker);
    }

    private static string Shape(JsonElement nodes) =>
        string.Join(",", nodes.EnumerateArray().Select(n => n.GetProperty("id").GetInt32() + (n.GetProperty("children").GetArrayLength() > 0 ? "(" + Shape(n.GetProperty("children")) + ")" : string.Empty)));

    [Fact]
    public async Task The_tree_has_the_epic_and_the_feature_as_groups_with_progress_and_the_items_below_them()
    {
        var (ui, tracker) = await ProjectAsync();
        await using var _ = ui;

        var (status, tree) = await ui.GetAsync("/api/projects/shop/tasks/tree");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("1(2(3,4))", Shape(tree));
        var epic = tree[0];
        Assert.Equal(2, epic.GetProperty("counts").GetProperty("notStarted").GetInt32());
        Assert.Equal("epic", epic.GetProperty("kind").GetString());
        Assert.Equal(1, epic.GetProperty("children")[0].GetProperty("parentId").GetInt32());
        Assert.True(epic.GetProperty("readOnly").GetBoolean());
        Assert.Equal(0, tracker.Writes);
    }

    [Fact]
    public async Task A_moved_item_is_under_its_new_feature_after_the_next_read()
    {
        var (ui, tracker) = await ProjectAsync();
        await using var _ = ui;
        await ui.GetAsync("/api/projects/shop/tasks/tree");

        tracker.Parents.Insert(1, Item("5", "1", "feature"));
        tracker.Open[1] = Item("4", "5");
        await ui.GetAsync("/api/projects/shop/tasks");
        var (_, tree) = await ui.GetAsync("/api/projects/shop/tasks/tree");

        Assert.Equal("1(2(3),5(4))", Shape(tree));
        Assert.Equal(0, tracker.Writes);
    }

    [Fact]
    public async Task A_group_is_not_listed_as_a_task_to_run_and_its_parent_cannot_be_changed_here()
    {
        var (ui, _) = await ProjectAsync();
        await using var _ = ui;

        var (_, list) = await ui.GetAsync("/api/projects/shop/tasks");
        var (status, _) = await ui.PostAsync("/api/projects/shop/tasks/3/parent", new { parentId = (int?)null });

        Assert.Equal(["3", "4"], list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).Order());
        Assert.Equal(HttpStatusCode.Conflict, status);
    }

    [Fact]
    public async Task The_group_summary_counts_the_open_items_by_their_tracker_ids()
    {
        var (ui, _) = await ProjectAsync();
        await using var _ = ui;
        await ui.GetAsync("/api/projects/shop/tasks");

        var (status, summary) = await ui.GetAsync("/api/projects/shop/pool/group/1/summary");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1, summary.GetProperty("groupId").GetInt32());
        Assert.Equal(2, summary.GetProperty("openCount").GetInt32());
        Assert.Equal(2, summary.GetProperty("taskCount").GetInt32());
    }
}
