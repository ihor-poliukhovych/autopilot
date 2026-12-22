using Autopilot.Core;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>The Inbox list: needs-human questions and parked tasks together, oldest first.</summary>
public sealed class InboxApiTests
{
    private const string Inbox = "/api/projects/demo/inbox";

    [Fact]
    public async Task An_empty_project_returns_an_empty_list()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var (_, items) = await ui.GetAsync(Inbox);

        Assert.Empty(items.EnumerateArray());
    }

    [Fact]
    public async Task A_pause_the_pool_set_itself_is_one_item_with_the_reason_and_the_reset_time()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var retryAt = DateTimeOffset.UtcNow.AddHours(2);
        new PoolStateStore(ui.Workspace, "demo").Pause(Autopilot.Core.Evals.UsageLimit.Reason, retryAt, DateTimeOffset.UtcNow);

        var (_, items) = await ui.GetAsync(Inbox);

        var item = Assert.Single(items.EnumerateArray());
        Assert.Equal("paused", item.GetProperty("kind").GetString());
        Assert.Equal("pool", item.GetProperty("id").GetString());
        Assert.Equal(Autopilot.Core.Evals.UsageLimit.Reason, item.GetProperty("parkReason").GetString());
        Assert.True(item.GetProperty("pause").GetProperty("accountProblem").GetBoolean());
    }

    [Fact]
    public async Task A_failure_file_of_a_scheduled_job_is_one_item_naming_job_time_version_and_reason_until_it_is_cleared()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var at = new DateTimeOffset(2026, 12, 1, 4, 0, 0, TimeSpan.Zero);
        Autopilot.Core.Scheduling.ScheduleFailureMarkers.Write(ui.Workspace.Root, "demo", Autopilot.Core.Scheduling.ScheduleFailureMarkers.PoolJob,
            new Autopilot.Core.Scheduling.ScheduleFailure(at, "1.0.0", "older than the workspace database"));

        var (_, items) = await ui.GetAsync(Inbox);

        var item = Assert.Single(items.EnumerateArray());
        Assert.Equal("schedule", item.GetProperty("kind").GetString());
        Assert.Contains("night pool run", item.GetProperty("title").GetString());
        var detail = item.GetProperty("parkReason").GetString()!;
        Assert.Contains("1.0.0", detail);
        Assert.Contains("older than the workspace database", detail);
        Assert.Contains(at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture), detail);

        Autopilot.Core.Scheduling.ScheduleFailureMarkers.Clear(ui.Workspace.Root, "demo", Autopilot.Core.Scheduling.ScheduleFailureMarkers.PoolJob);
        var (_, cleared) = await ui.GetAsync(Inbox);
        Assert.Empty(cleared.EnumerateArray());
    }

    [Fact]
    public async Task A_pause_a_person_set_is_not_in_the_inbox()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        new PoolStateStore(ui.Workspace, "demo").Pause(PoolStateStore.PersonPauseReason, null, DateTimeOffset.UtcNow);

        var (_, items) = await ui.GetAsync(Inbox);

        Assert.Empty(items.EnumerateArray());
    }

    [Fact]
    public async Task An_answered_question_leaves_the_inbox_in_or_outside_the_pool()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.Add("in the pool");      // 1
        tasks.Add("not in the pool");  // 2
        tasks.Add("not answered");     // 3
        var triage = new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        foreach (var n in new[] { 1, 2, 3 })
        {
            await triage.SaveAsync(LocalTaskWorkItemSource.ToItem(tasks.Get(n)!),
                new TriageResult(TriageLabel.NeedsHuman, "Which order? (A) by name, (B) by date.", [], RiskLevel.Low, ["by name", "by date"], 0), CancellationToken.None);
        }

        new PoolService(ui.Workspace, "demo").Add("1");
        await ui.PostAsync("/api/projects/demo/tasks/1/answer", new { text = "Option A: by name" });
        await ui.PostAsync("/api/projects/demo/tasks/2/answer", new { text = "Option B: by date" });

        var (_, items) = await ui.GetAsync(Inbox);

        Assert.Equal(["3"], items.EnumerateArray().Select(e => e.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task A_parked_task_whose_question_was_answered_leaves_the_inbox()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.Add("answered");      // 1
        tasks.Add("not answered");  // 2
        var triage = new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        foreach (var n in new[] { 1, 2 })
        {
            await triage.SaveAsync(LocalTaskWorkItemSource.ToItem(tasks.Get(n)!),
                new TriageResult(TriageLabel.NeedsHuman, "Split it? (A) yes, (B) no.", [], RiskLevel.Low, ["yes", "no"], 0), CancellationToken.None);
        }

        var state = new PoolStateStore(ui.Workspace, "demo");
        state.Park("1", "other", "Still not ready after the master's answer.", DateTimeOffset.UtcNow);
        state.Park("2", "other", "Still not ready after the master's answer.", DateTimeOffset.UtcNow);
        await ui.PostAsync("/api/projects/demo/tasks/1/answer", new { text = "Option B: no" });

        var (_, items) = await ui.GetAsync(Inbox);

        Assert.Equal(["2"], items.EnumerateArray().Select(e => e.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task A_question_of_a_task_that_waits_for_an_open_task_is_not_shown()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.Add("base");                               // 1
        tasks.Add("waits", labels: ["depends-on:1"]);    // 2
        tasks.Add("waited", labels: ["depends-on:99"]);  // 3, its dependency is not open
        var triage = new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        foreach (var n in new[] { 1, 2, 3 })
        {
            await triage.SaveAsync(LocalTaskWorkItemSource.ToItem(tasks.Get(n)!),
                new TriageResult(TriageLabel.NeedsHuman, "The code it builds on does not exist yet. Wait?", [], RiskLevel.Low, ["wait", "build"], 0), CancellationToken.None);
        }

        var (_, items) = await ui.GetAsync(Inbox);

        Assert.Equal(["1", "3"], items.EnumerateArray().Select(e => e.GetProperty("id").GetString()).Order());
    }

    [Fact]
    public async Task A_needs_human_task_in_the_pool_is_shown_when_its_dependency_is_merged_but_still_open()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.Add("base");                               // 1, merged by the pool, still open
        tasks.Add("waits", labels: ["depends-on:1"]);    // 2
        var triage = new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        await triage.SaveAsync(LocalTaskWorkItemSource.ToItem(tasks.Get(2)!),
            new TriageResult(TriageLabel.NeedsHuman, "Which order? (A) by name, (B) by date.", [], RiskLevel.Low, ["by name", "by date"], 0), CancellationToken.None);
        new PoolService(ui.Workspace, "demo").Add("2");
        new PoolRunEventStore(ui.Workspace, "demo").Append("run1", PoolRunEvent.TaskMerged, DateTimeOffset.UtcNow, "1");

        var (_, items) = await ui.GetAsync(Inbox);

        var item = Assert.Single(items.EnumerateArray());
        Assert.Equal(("2", "question"), (item.GetProperty("id").GetString(), item.GetProperty("kind").GetString()));
    }

    [Fact]
    public async Task A_rejected_task_left_for_a_person_is_listed_with_its_reason()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        new LocalTaskService(ui.Workspace, "demo").Add("rejected");  // 1
        new PoolStateStore(ui.Workspace, "demo").Park("1", null, "The reviewer's finding is still open, so a person decides.", DateTimeOffset.UtcNow, ParkCode.Rejected);
        new Autopilot.Core.PullRequests.ChangeRatingStore(ui.Workspace.ProjectFolder("demo")).Set("1",
            new Autopilot.Core.ChangeRatings(new Autopilot.Core.ChangeRating("high", "Hot path."), new Autopilot.Core.ChangeRating("medium", "Touches data.")));

        var (_, items) = await ui.GetAsync(Inbox);

        var item = Assert.Single(items.EnumerateArray());
        Assert.Equal(("1", "parked"), (item.GetProperty("id").GetString(), item.GetProperty("kind").GetString()));
        Assert.Equal("The reviewer's finding is still open, so a person decides.", item.GetProperty("parkReason").GetString());
        var ratings = item.GetProperty("ratings");
        Assert.Equal(("high", "Hot path."), (ratings.GetProperty("win").GetProperty("level").GetString(), ratings.GetProperty("win").GetProperty("reason").GetString()));
        Assert.Equal(("medium", "Touches data."), (ratings.GetProperty("shippingRisk").GetProperty("level").GetString(), ratings.GetProperty("shippingRisk").GetProperty("reason").GetString()));
    }

    [Fact]
    public async Task A_closed_task_drops_its_parked_entry_and_question_but_an_open_one_stays()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        for (var i = 1; i <= 3; i++)
        {
            await ui.PostAsync("/api/projects/demo/tasks", new { title = "Task " + i, body = "Do it." });
        }

        var triage = new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        await triage.SaveAsync(LocalTaskWorkItemSource.ToItem(tasks.Get(1)!),
            new TriageResult(TriageLabel.NeedsHuman, "Which order? (A) by name, (B) by date.", [], RiskLevel.Low, ["by name", "by date"], 0), CancellationToken.None);
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.Park("1", "other", "Gave up.", DateTimeOffset.UtcNow);
        state.Park("2", "other", "Gave up.", DateTimeOffset.UtcNow);
        state.Park("3", "other", "Gave up.", DateTimeOffset.UtcNow);
        state.Park("99", "other", "Task was removed.", DateTimeOffset.UtcNow);
        tasks.Close(1);
        tasks.Close(2);

        var (_, items) = await ui.GetAsync(Inbox);

        Assert.Equal(["3"], items.EnumerateArray().Select(e => e.GetProperty("id").GetString()));
        Assert.Equal(["3"], state.Parked().Select(p => p.WorkItemId));
    }

    [Fact]
    public async Task A_parked_id_missing_from_the_kept_list_is_still_counted_for_the_person()
    {
        // /counts reads the list without waiting (the kept-list path): nothing is pruned there, so the id stays and counts.
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.Park("99", "other", "Gave up.", DateTimeOffset.UtcNow);

        var (_, counts) = await ui.GetAsync("/api/projects/demo/counts");

        Assert.Equal(1, counts.GetProperty("inbox").GetInt32());
        Assert.Equal(["99"], state.Parked().Select(p => p.WorkItemId));
    }

    [Fact]
    public async Task A_task_with_a_question_and_a_parked_entry_shows_one_question_row_with_the_park_reason()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        for (var i = 1; i <= 3; i++)
        {
            await ui.PostAsync("/api/projects/demo/tasks", new { title = "Task " + i, body = "Do it." });
        }

        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var triage = new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        foreach (var n in new[] { 1, 2 })
        {
            await triage.SaveAsync(LocalTaskWorkItemSource.ToItem(tasks.Get(n)!),
                new TriageResult(TriageLabel.NeedsHuman, "Which order?", [], RiskLevel.Low, ["a", "b"], 0), CancellationToken.None);
        }
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.Park("1", "other", "Gave up after two tries.", DateTimeOffset.UtcNow);
        state.Park("3", "other", "Needs a decision.", DateTimeOffset.UtcNow);

        var (_, items) = await ui.GetAsync(Inbox);

        var list = items.EnumerateArray().ToArray();
        var ids = list.Select(e => e.GetProperty("id").GetString()).ToArray();
        Assert.Equal(ids.Distinct(), ids);
        Assert.Equal(["1", "2", "3"], ids.Order());
        var byId = list.ToDictionary(e => e.GetProperty("id").GetString()!);
        Assert.Equal("question", byId["1"].GetProperty("kind").GetString());
        Assert.Equal("Gave up after two tries.", byId["1"].GetProperty("parkReason").GetString());
        Assert.Equal("question", byId["2"].GetProperty("kind").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, byId["2"].GetProperty("parkReason").ValueKind);
        Assert.Equal("parked", byId["3"].GetProperty("kind").GetString());
        var times = list.Select(e => e.GetProperty("createdAt").GetDateTimeOffset()).ToArray();
        Assert.Equal(times.Order(), times);
    }

    [Fact]
    public async Task An_item_the_master_answered_says_how_often_its_last_answer_why_it_stays_and_what_a_person_does()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        for (var i = 1; i <= 2; i++)
        {
            await ui.PostAsync("/api/projects/demo/tasks", new { title = "Task " + i, body = "Do it." });
        }

        var tasks = new LocalTaskService(ui.Workspace, "demo");
        var triage = new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        await triage.SaveAsync(LocalTaskWorkItemSource.ToItem(tasks.Get(1)!),
            new TriageResult(TriageLabel.NeedsHuman, "A person already decided. Should it stay parked?", [], RiskLevel.Low, ["yes", "no"], 0), CancellationToken.None);
        var state = new PoolStateStore(ui.Workspace, "demo");
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        state.AddDecision("1", DecisionKinds.Answer, "Should it stay parked?", "Keep it parked.", "A person decided.", "other", at);
        state.AddDecision("1", DecisionKinds.Answer, "Should it stay parked?", "Yes, keep it parked.", "Same.", "other", at.AddHours(1));
        state.Park("1", "other", ParkTexts.MasterStopped(2, "needs-human", "A person already decided. Should it stay parked?"), DateTimeOffset.UtcNow);
        state.Park("2", "other", "Gave up after two tries.", DateTimeOffset.UtcNow);

        var (_, items) = await ui.GetAsync(Inbox);

        var byId = items.EnumerateArray().ToDictionary(e => e.GetProperty("id").GetString()!);
        var master = byId["1"].GetProperty("master");
        Assert.Equal(2, master.GetProperty("answers").GetInt32());
        Assert.True(master.GetProperty("stopped").GetBoolean());
        Assert.Equal("Yes, keep it parked.", master.GetProperty("lastAnswer").GetString());
        Assert.Contains("still says needs-human: A person already decided.", master.GetProperty("why").GetString(), StringComparison.Ordinal);
        Assert.StartsWith("Decide: Should it stay parked?", master.GetProperty("personMust").GetString(), StringComparison.Ordinal);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, byId["2"].GetProperty("master").ValueKind);
    }

    [Fact]
    public async Task Questions_and_parked_tasks_come_in_one_list_oldest_first()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        for (var i = 1; i <= 3; i++)
        {
            await ui.PostAsync("/api/projects/demo/tasks", new { title = "Task " + i, body = "Do it." });
        }

        var item = LocalTaskWorkItemSource.ToItem(new LocalTaskService(ui.Workspace, "demo").Get(1)!);
        await new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"))
            .SaveAsync(item, new TriageResult(TriageLabel.NeedsHuman, "Which order? (A) by name, (B) by date.", [], RiskLevel.Low, ["by name", "by date"], 0), CancellationToken.None);
        var state = new PoolStateStore(ui.Workspace, "demo");
        state.Park("3", "paid", "It costs money.", DateTimeOffset.UtcNow.AddHours(1));
        state.Park("2", "other", "Gave up after two tries.", DateTimeOffset.UtcNow.AddHours(-1));

        var (_, items) = await ui.GetAsync(Inbox);

        var list = items.EnumerateArray().ToArray();
        Assert.Equal(["parked", "question", "parked"], list.Select(e => e.GetProperty("kind").GetString()));
        Assert.Equal(["2", "1", "3"], list.Select(e => e.GetProperty("id").GetString()));
        Assert.Equal("Task 2", list[0].GetProperty("title").GetString());
        Assert.Equal("Gave up after two tries.", list[0].GetProperty("parkReason").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, list[1].GetProperty("parkReason").ValueKind);
        Assert.Equal(["by name", "by date"], list[1].GetProperty("question").GetProperty("options").EnumerateArray().Select(o => o.GetString()));
        Assert.All(list, e => Assert.NotEqual(default, e.GetProperty("createdAt").GetDateTimeOffset()));
        Assert.True(list[0].GetProperty("createdAt").GetDateTimeOffset() < list[1].GetProperty("createdAt").GetDateTimeOffset());
        Assert.True(list[1].GetProperty("createdAt").GetDateTimeOffset() < list[2].GetProperty("createdAt").GetDateTimeOffset());
    }
}
