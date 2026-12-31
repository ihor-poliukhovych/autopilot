using System.Net;
using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>
/// One data set for a tracker project (ADR 0080): the list is read from the tracker, and the copies the task panel
/// reads follow every such read, without a manual import.
/// </summary>
public sealed class TrackerCopiesFollowTests
{
    private sealed class Tracker : IWorkItemSource, IWorkItemSourceFactory
    {
        public List<WorkItem> Open { get; } = [];

        public int Reads { get; private set; }

        public int Writes { get; private set; }

        public IWorkItemSource Create(string repositoryFolder, AutopilotConfig config, string dataFolder, LocalTaskService? tasks) => this;

        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct)
        {
            Reads++;
            return Task.FromResult<IReadOnlyList<WorkItem>>([.. Open]);
        }

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult(Open.FirstOrDefault(i => i.Id == id));

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct)
        {
            Writes++;
            return Task.CompletedTask;
        }
    }

    private static WorkItem Item(string id, string title) => new(id, title, "Body of " + id, [], $"https://tracker.example/{id}", "Active");

    private static async Task<UiFixture> ProjectAsync(Tracker tracker, TimeSpan? cacheTtl = null)
    {
        var ui = new UiFixture(sources: tracker, cacheTtl: cacheTtl ?? TimeSpan.Zero);
        var (created, body) = await ui.PostAsync("/api/projects", ui.Draft("shop", "azure-devops"));
        Assert.True(created == HttpStatusCode.Created, body.ToString());
        return ui;
    }

    [Fact]
    public async Task Reading_the_list_gives_every_item_a_copy_the_panel_can_open()
    {
        var tracker = new Tracker { Open = { Item("701", "First"), Item("702", "Second") } };
        await using var ui = await ProjectAsync(tracker);

        var (listed, _) = await ui.GetAsync("/api/projects/shop/tasks");
        var tasks = new LocalTaskService(ui.Workspace, "shop");
        var copy = tasks.FindByExternalId("702");
        var (opened, detail) = await ui.GetAsync($"/api/projects/shop/tasks/{copy?.Number}");

        Assert.Equal(HttpStatusCode.OK, listed);
        Assert.NotNull(copy);
        Assert.Equal(HttpStatusCode.OK, opened);
        Assert.Equal("Body of 702", detail.GetProperty("task").GetProperty("body").GetString());
        Assert.NotEqual(JsonValueKind.Null, detail.GetProperty("lastSyncedAt").ValueKind);
        Assert.Equal(0, tracker.Writes);
    }

    [Fact]
    public async Task A_copy_follows_its_item_and_is_closed_when_the_item_leaves_the_list()
    {
        var tracker = new Tracker { Open = { Item("701", "First"), Item("702", "Second") } };
        await using var ui = await ProjectAsync(tracker);
        await ui.GetAsync("/api/projects/shop/tasks");
        var tasks = new LocalTaskService(ui.Workspace, "shop");

        tracker.Open[0] = Item("701", "First, renamed");
        tracker.Open.RemoveAt(1);
        await ui.GetAsync("/api/projects/shop/tasks");

        Assert.Equal("First, renamed", tasks.FindByExternalId("701")!.Title);
        Assert.False(tasks.FindByExternalId("701")!.Closed);
        Assert.True(tasks.FindByExternalId("702")!.Closed);
    }

    [Fact]
    public async Task A_list_served_from_the_short_keep_does_not_touch_the_copies_again()
    {
        var tracker = new Tracker { Open = { Item("701", "First") } };
        await using var ui = await ProjectAsync(tracker, TimeSpan.FromHours(1));

        await ui.GetAsync("/api/projects/shop/tasks");
        var tasks = new LocalTaskService(ui.Workspace, "shop");
        var history = tasks.Show(tasks.FindByExternalId("701")!.Number)!.History.Count;
        var synced = tasks.LastSyncedAt();
        tracker.Open[0] = Item("701", "Changed in the tracker");
        await ui.GetAsync("/api/projects/shop/tasks");

        Assert.Equal(1, tracker.Reads);
        Assert.Equal("First", tasks.FindByExternalId("701")!.Title);
        Assert.Equal(history, tasks.Show(tasks.FindByExternalId("701")!.Number)!.History.Count);
        Assert.Equal(synced, tasks.LastSyncedAt());
    }

    [Fact]
    public async Task An_item_the_copies_cannot_take_does_not_lose_the_list()
    {
        // A work item without a title cannot be stored as a task; the list still shows what the tracker returned.
        var tracker = new Tracker { Open = { Item("701", "First"), Item("702", " ") } };
        await using var ui = await ProjectAsync(tracker);

        var (status, list) = await ui.GetAsync("/api/projects/shop/tasks");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(2, list.GetProperty("items").GetArrayLength());
        var tasks = new LocalTaskService(ui.Workspace, "shop");
        Assert.NotNull(tasks.FindByExternalId("701"));
        Assert.Null(tasks.FindByExternalId("702"));
    }

    [Fact]
    public async Task A_tracker_copy_parked_for_assertion_changes_after_an_answered_question_is_in_the_inbox()
    {
        var tracker = new Tracker { Open = { Item("701", "First") } };
        await using var ui = await ProjectAsync(tracker);
        await ui.GetAsync("/api/projects/shop/tasks");
        var tasks = new LocalTaskService(ui.Workspace, "shop");
        var number = tasks.FindByExternalId("701")!.Number;
        await new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("shop")).SaveAsync(Item("701", "First"),
            new TriageResult(TriageLabel.NeedsHuman, "Which order? (A) by name, (B) by date.", [], RiskLevel.Low, ["by name", "by date"], 0), CancellationToken.None);
        TriageAnswer.Record(tasks, number, "Option A: by name", "me", trackerCopy: true);
        var change = new Autopilot.Core.Gate.AssertionChange("tests/OldTests.cs", "Assert.Equal(3, X.Count);", "Assert.Equal(4, X.Count);");
        new Autopilot.Core.Gate.AssertionApprovalStore(ui.Workspace.ProjectFolder("shop")).Hold("701", "abc123", [change], DateTimeOffset.UtcNow);
        var state = new Autopilot.Core.Pool.PoolStateStore(ui.Workspace, "shop");
        state.Park("701", "other", Autopilot.Core.Gate.AssertionApprovals.HoldReason([change]), DateTimeOffset.UtcNow.AddSeconds(1), Autopilot.Core.Pool.ParkCode.AssertionChanges);

        var (_, items) = await ui.GetAsync("/api/projects/shop/inbox");

        var card = items.EnumerateArray().First(e => e.GetProperty("id").GetString() == "701");
        Assert.Equal("parked", card.GetProperty("kind").GetString());
        Assert.Equal("Assert.Equal(4, X.Count);", card.GetProperty("assertionChanges").EnumerateArray().Single().GetProperty("new").GetString());

        // The person approves it in Autopilot: the tracker has no such step (#1152).
        var (missing, _) = await ui.PostAsync("/api/projects/shop/pool/parked/999/approve-assertions", new { });
        var (approved, _) = await ui.PostAsync("/api/projects/shop/pool/parked/701/approve-assertions", new { });

        Assert.Equal(HttpStatusCode.NotFound, missing);
        Assert.Equal(HttpStatusCode.OK, approved);
        Assert.Empty(state.Parked());
        Assert.Contains(new Autopilot.Core.Pool.PoolService(ui.Workspace, "shop").List(), e => e.WorkItemId == "701");
        var store = new Autopilot.Core.Gate.AssertionApprovalStore(ui.Workspace.ProjectFolder("shop"));
        Assert.Null(store.Pending("701"));
        Assert.Single(store.ApprovedChanges("701"));
        Assert.Contains(tasks.Show(number)!.Comments, c => c.Body.Contains("tests/OldTests.cs", StringComparison.Ordinal));
    }
}
