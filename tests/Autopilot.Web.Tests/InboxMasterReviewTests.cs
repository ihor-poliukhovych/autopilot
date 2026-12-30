using System.Net;
using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>#843: the pool master reviews the Inbox questions of tasks outside the pool, on a click, in the background.</summary>
public sealed class InboxMasterReviewTests
{
    private const string Inbox = "/api/projects/demo/inbox";

    private static readonly TriageResult Question = new(TriageLabel.NeedsHuman, "Which order? (A) by name, (B) by date.", [], RiskLevel.Low, ["by name", "by date"], 0);

    private static readonly DateTimeOffset T1 = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);

    private static async Task<LocalTask> AskAsync(UiFixture ui, LocalTaskService tasks, string title, DateTimeOffset at)
    {
        var task = tasks.Add(title, "Body of " + title);
        var store = new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        await store.SaveAsync(LocalTaskWorkItemSource.ToItem(task), Question, CancellationToken.None);
        var record = (await store.LoadRecordAsync(task.Id, CancellationToken.None))! with { TriagedAt = at };
        await File.WriteAllTextAsync(store.JsonPath(task.Id), JsonSerializer.Serialize(record, ConfigLoader.JsonOptions));
        return task;
    }

    private static JsonElement Item(JsonElement inbox, string id) => inbox.EnumerateArray().Single(i => i.GetProperty("id").GetString() == id);

    [Fact]
    public async Task The_inbox_marks_the_questions_the_master_may_review_and_shows_the_note_of_a_review()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var outside = await AskAsync(ui, tasks, "Outside", T1);
        var inPool = await AskAsync(ui, tasks, "In the pool", T1.AddMinutes(1));
        var noted = await AskAsync(ui, tasks, "Noted", T1.AddMinutes(2));
        var stale = await AskAsync(ui, tasks, "Stale note", T1.AddMinutes(3));
        new PoolService(ui.Workspace, "demo").Add(inPool.Id);
        var review = new PoolStateStore(ui.Workspace, "demo").Review();
        review.SetNote(noted.Id, MasterReviewOutcomes.LeftToYou, "The question is about paid work.", T1.AddHours(1));
        review.SetNote(stale.Id, MasterReviewOutcomes.Held, "old", T1.AddMinutes(-5));

        var (_, body) = await ui.GetAsync(Inbox);

        Assert.True(Item(body, outside.Id).GetProperty("masterReviewEligible").GetBoolean());
        Assert.False(Item(body, inPool.Id).GetProperty("masterReviewEligible").GetBoolean());
        var note = Item(body, noted.Id).GetProperty("masterReview");
        Assert.Equal("left-to-you", note.GetProperty("outcome").GetString());
        Assert.Equal("The question is about paid work.", note.GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, Item(body, stale.Id).GetProperty("masterReview").ValueKind);
        Assert.Equal(JsonValueKind.Null, Item(body, outside.Id).GetProperty("masterReview").ValueKind);

        var (_, progress) = await ui.GetAsync($"{Inbox}/master-review");
        Assert.False(progress.GetProperty("running").GetBoolean());
        Assert.True(progress.GetProperty("masterOn").GetBoolean());
    }

    [Fact]
    public async Task The_Inbox_says_that_the_master_stopped_and_what_the_person_must_do()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var task = await AskAsync(ui, tasks, "Fonts", T1);
        new PoolStateStore(ui.Workspace, "demo").Review().SetNote(task.Id, MasterReviewOutcomes.LeftToYou, MasterArrival.StopText(1, false), T1.AddHours(1));

        var (_, body) = await ui.GetAsync(Inbox);

        var note = Item(body, task.Id).GetProperty("masterReview");
        Assert.Equal("left-to-you", note.GetProperty("outcome").GetString());
        var reason = note.GetProperty("reason").GetString();
        Assert.Contains("stopped", reason, StringComparison.Ordinal);
        Assert.Contains("You: answer the question in a comment", reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Starting_a_review_launches_the_command_returns_the_total_and_a_second_start_is_a_409()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        await AskAsync(ui, tasks, "One", T1);
        await AskAsync(ui, tasks, "Two", T1.AddMinutes(1));
        ui.AliveProcesses.Add(ui.Launcher.NextPid);

        var (status, body) = await ui.PostAsync($"{Inbox}/master-review");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(2, body.GetProperty("total").GetInt32());
        var launched = Assert.Single(ui.Launcher.Launched).Arguments;
        Assert.Equal(["pool", "master-review"], launched.SkipWhile(a => a != "pool").Take(2));
        Assert.Contains("--claim", launched);
        var (_, progress) = await ui.GetAsync($"{Inbox}/master-review");
        Assert.True(progress.GetProperty("running").GetBoolean());
        Assert.Equal(2, progress.GetProperty("total").GetInt32());

        var (again, error) = await ui.PostAsync($"{Inbox}/master-review");
        Assert.Equal(HttpStatusCode.Conflict, again);
        Assert.Contains("already runs", error.ToString(), StringComparison.Ordinal);
        Assert.Single(ui.Launcher.Launched);
    }

    [Fact]
    public async Task A_review_of_one_question_launches_with_its_id_and_a_question_that_may_not_be_reviewed_is_a_400()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var one = await AskAsync(ui, tasks, "One", T1);
        var inPool = await AskAsync(ui, tasks, "In the pool", T1.AddMinutes(1));
        new PoolService(ui.Workspace, "demo").Add(inPool.Id);

        var (refused, reason) = await ui.PostAsync($"{Inbox}/master-review", new { id = inPool.Id });
        Assert.Equal(HttpStatusCode.BadRequest, refused);
        Assert.Contains("in the pool", reason.ToString(), StringComparison.Ordinal);
        Assert.Empty(ui.Launcher.Launched);

        var (ok, _) = await ui.PostAsync($"{Inbox}/master-review", new { id = one.Id });
        Assert.Equal(HttpStatusCode.OK, ok);
        var args = Assert.Single(ui.Launcher.Launched).Arguments;
        Assert.Equal(one.Id, args[Array.IndexOf(args, "--id") + 1]);
    }

    [Fact]
    public async Task In_autopilot_mode_a_new_question_starts_a_review_without_a_click_and_with_the_mode_off_none()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        await AskAsync(ui, tasks, "One", T1);
        var scopes = new ProjectScopes(ui.Options);
        var watcher = new MasterArrivalWatcher(ui.Options, scopes, new TaskOperations(ui.Options));

        Assert.Empty(await watcher.CheckAsync(CancellationToken.None));
        Assert.Empty(ui.Launcher.Launched);

        new Autopilot.Core.Workspace.WorkspaceSettings(ui.Workspace).SetAutopilotMode(true);
        ui.AliveProcesses.Add(ui.Launcher.NextPid);
        Assert.Equal(["demo"], await watcher.CheckAsync(CancellationToken.None));
        Assert.Contains("--arrivals", Assert.Single(ui.Launcher.Launched).Arguments);
        Assert.Empty(await watcher.CheckAsync(CancellationToken.None));

        var (status, weeks) = await ui.GetAsync($"{Inbox}/master-weekly");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(0, weeks.GetArrayLength());
    }

    [Fact]
    public async Task With_the_master_off_a_review_is_a_400_with_the_reason_and_the_progress_says_so()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        await AskAsync(ui, tasks, "One", T1);
        new PoolStateStore(ui.Workspace, "demo").SetOverride(new PoolOverride(null, null, false, null, null));

        var (status, body) = await ui.PostAsync($"{Inbox}/master-review");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("pool master is off", body.ToString(), StringComparison.Ordinal);
        Assert.Empty(ui.Launcher.Launched);
        Assert.False((await ui.GetAsync($"{Inbox}/master-review")).Body.GetProperty("masterOn").GetBoolean());
    }

    [Fact]
    public async Task Undo_of_an_answer_outside_the_pool_brings_the_question_back_and_adds_nothing_to_the_pool()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var task = await AskAsync(ui, tasks, "Answered", T1);
        var store = new PoolStateStore(ui.Workspace, "demo");
        var triage = new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        var saved = await File.ReadAllTextAsync(triage.JsonPath(task.Id));
        var decision = store.AddDecision(task.Id, DecisionKinds.Answer, "Which order?", "option 1", "Easy to undo.", PoolCategories.Other, DateTimeOffset.UtcNow, outsidePool: true);
        store.Review().SaveTriage(decision.Id, saved);
        tasks.Update(int.Parse(task.Id), null, "Body of Answered\n\nAnswer: option 1 (pool master)\nReason: Easy to undo.", "pool master");
        // The triage that ran after the answer found it agent-ready.
        await triage.SaveAsync(LocalTaskWorkItemSource.ToItem(tasks.Get(int.Parse(task.Id))!), new TriageResult(TriageLabel.AgentReady, "Clear.", [], RiskLevel.Low), CancellationToken.None);

        var answeredNow = await ui.GetAsync($"{Inbox}/answered");
        Assert.True(answeredNow.Body.ValueKind == JsonValueKind.Array, answeredNow.Body.ToString());
        Assert.True(answeredNow.Body.EnumerateArray().Single().GetProperty("outsidePool").GetBoolean());
        var (_, reverted) = await ui.PostAsync($"/api/projects/demo/pool/decisions/{decision.Id}/revert");

        Assert.True(reverted.GetProperty("reverted").GetBoolean());
        Assert.Empty(new PoolService(ui.Workspace, "demo").List());
        Assert.Empty(store.Parked());
        Assert.Empty((await ui.GetAsync($"{Inbox}/answered")).Body.EnumerateArray());
        var (_, inbox) = await ui.GetAsync(Inbox);
        Assert.Equal("question", Item(inbox, task.Id).GetProperty("kind").GetString());
        Assert.DoesNotContain("pool master", tasks.Get(int.Parse(task.Id))!.Body, StringComparison.Ordinal);
    }
}
