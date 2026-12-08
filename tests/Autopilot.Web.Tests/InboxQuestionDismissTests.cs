using System.Net;
using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>
/// #826: a question of the Inbox can be dismissed (and the dismissal undone) in a tracker project and in a local-task
/// project. The dismissal hides the question of that triage only, is kept in the workspace database, and writes nothing to a tracker.
/// </summary>
public sealed class InboxQuestionDismissTests
{
    private const string Inbox = "/api/projects/demo/inbox";

    private static readonly TriageResult Question = new(TriageLabel.NeedsHuman, "Which order? (A) by name, (B) by date.", [], RiskLevel.Low, ["by name", "by date"], 0);

    /// <summary>A tracker's work items: a fixed list. Recording a triage is a write to the tracker, so it fails the test.</summary>
    private sealed class StubSources(params WorkItem[] items) : IWorkItemSourceFactory
    {
        public IWorkItemSource Create(string repositoryFolder, AutopilotConfig config, string dataFolder, LocalTaskService? tasks) => new Stub(items);

        private sealed class Stub(WorkItem[] items) : IWorkItemSource
        {
            public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>(items);

            public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult(items.FirstOrDefault(i => i.Id == id));

            public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => throw new InvalidOperationException("A dismissal must not write to the tracker.");
        }
    }

    /// <summary>Saves a triage with an explicit time, so two triages of one item always differ.</summary>
    private static async Task TriageAsync(UiFixture ui, WorkItem item, TriageResult result, DateTimeOffset at)
    {
        var store = new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        await store.SaveAsync(item, result, CancellationToken.None);
        var record = (await store.LoadRecordAsync(item.Id, CancellationToken.None))! with { TriagedAt = at };
        await File.WriteAllTextAsync(store.JsonPath(item.Id), JsonSerializer.Serialize(record, ConfigLoader.JsonOptions));
    }

    private static readonly DateTimeOffset T1 = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_local_question_can_be_dismissed_leaves_a_history_entry_and_comes_back_with_Undo()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var task = tasks.Add("Sort it", "Sort the list.");
        await TriageAsync(ui, LocalTaskWorkItemSource.ToItem(task), Question, T1);

        var item = Assert.Single((await ui.GetAsync(Inbox)).Body.EnumerateArray());
        Assert.True(item.GetProperty("question").GetProperty("canAnswer").GetBoolean());

        var (status, body) = await ui.PostAsync($"{Inbox}/question/{task.Number}/dismiss");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("dismissed").GetBoolean());
        Assert.Empty((await ui.GetAsync(Inbox)).Body.EnumerateArray());
        Assert.Equal(0, (await ui.GetAsync("/api/projects/demo/counts")).Body.GetProperty("inbox").GetInt32());

        var row = Assert.Single(new QuestionDismissals(ui.Workspace, "demo").List());
        Assert.Equal((task.Id, T1, LocalTaskService.DefaultAuthor()), (row.ItemId, row.TriageAt, row.By));
        var detail = tasks.Show(task.Number)!;
        Assert.Contains(detail.History, e => e.Summary == $"Question dismissed by {LocalTaskService.DefaultAuthor()}.");
        Assert.False(detail.Task.Closed);

        var (_, restored) = await ui.PostAsync($"{Inbox}/question/{task.Number}/restore");
        Assert.True(restored.GetProperty("restored").GetBoolean());
        Assert.Equal("question", Assert.Single((await ui.GetAsync(Inbox)).Body.EnumerateArray()).GetProperty("kind").GetString());
    }

    [Fact]
    public async Task A_tracker_question_can_be_dismissed_with_who_and_when_in_the_row_and_nothing_written_to_the_tracker()
    {
        var work = new WorkItem("9001", "Old work", "Body", []);
        await using var ui = new UiFixture(sources: new StubSources(work));
        var (created, _) = await ui.PostAsync("/api/projects", ui.Draft("demo", "azure-devops"));
        Assert.Equal(HttpStatusCode.Created, created);
        await TriageAsync(ui, work, Question, T1);

        var item = Assert.Single((await ui.GetAsync(Inbox)).Body.EnumerateArray());
        Assert.False(item.GetProperty("question").GetProperty("canAnswer").GetBoolean());

        Assert.Equal(HttpStatusCode.OK, (await ui.PostAsync($"{Inbox}/question/9001/dismiss")).Status);
        Assert.Empty((await ui.GetAsync(Inbox)).Body.EnumerateArray());
        var row = Assert.Single(new QuestionDismissals(ui.Workspace, "demo").List());
        Assert.Equal(("9001", T1, LocalTaskService.DefaultAuthor()), (row.ItemId, row.TriageAt, row.By));

        Assert.True((await ui.PostAsync($"{Inbox}/question/9001/restore")).Body.GetProperty("restored").GetBoolean());
        Assert.Single((await ui.GetAsync(Inbox)).Body.EnumerateArray());
    }

    [Fact]
    public async Task A_newer_triage_with_a_new_question_shows_again_and_an_agent_ready_one_leaves_the_inbox()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var task = tasks.Add("Sort it", "Sort the list.");
        var work = LocalTaskWorkItemSource.ToItem(task);
        await TriageAsync(ui, work, Question, T1);
        await ui.PostAsync($"{Inbox}/question/{task.Number}/dismiss");
        Assert.Empty((await ui.GetAsync(Inbox)).Body.EnumerateArray());

        // Re-triage starts the existing triage job for the item.
        var (status, _) = await ui.PostAsync($"/api/projects/demo/tasks/{task.Number}/triage");
        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal(["triage", task.Id], ui.Launcher.Launched.Last().Arguments.Take(2));

        // The fake triage asks a new question: it replaces the dismissed one.
        await TriageAsync(ui, work, Question with { Reason = "Which direction? (A) up, (B) down." }, T1.AddHours(1));
        var again = Assert.Single((await ui.GetAsync(Inbox)).Body.EnumerateArray());
        Assert.Contains("direction", again.GetProperty("question").GetProperty("question").GetString(), StringComparison.Ordinal);

        // A later triage that finds it agent-ready takes the item out of the Inbox.
        await TriageAsync(ui, work, new TriageResult(TriageLabel.AgentReady, "Clear.", [], RiskLevel.Low), T1.AddHours(2));
        Assert.Empty((await ui.GetAsync(Inbox)).Body.EnumerateArray());
    }

    [Fact]
    public async Task Dismissing_a_question_that_is_not_in_the_inbox_is_not_found()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await ui.PostAsync($"{Inbox}/question/99/dismiss")).Status);
        Assert.False((await ui.PostAsync($"{Inbox}/question/99/restore")).Body.GetProperty("restored").GetBoolean());
    }
}
