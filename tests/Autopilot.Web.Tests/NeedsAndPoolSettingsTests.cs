using System.Net;
using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>The options of a question, Save and continue, the budget fields of the Pool page and its queue.</summary>
public sealed class NeedsAndPoolSettingsTests
{
    private const string Tasks = "/api/projects/demo/tasks";
    private const string Pool = "/api/projects/demo/pool";

    private static async Task<UiFixture> WithTasksAsync(int count = 1)
    {
        var ui = new UiFixture();
        await ui.CreateProjectAsync();
        for (var i = 1; i <= count; i++)
        {
            await ui.PostAsync(Tasks, new { title = "Task " + i, body = "Make it faster." });
        }

        return ui;
    }

    private static async Task SaveTriageAsync(UiFixture ui, int number, string reason, IReadOnlyList<string>? options = null, int? recommended = null, IReadOnlyList<string>? actions = null, IReadOnlyList<string>? projects = null)
    {
        var item = LocalTaskWorkItemSource.ToItem(new LocalTaskService(ui.Workspace, "demo").Get(number)!);
        var store = new TriageStore(ui.RepoFolder, ui.Workspace.ProjectFolder("demo"));
        await store.SaveAsync(item, new TriageResult(TriageLabel.NeedsHuman, reason, [], RiskLevel.Low, options, recommended, OptionActions: actions, OptionProjects: projects), CancellationToken.None);
    }

    [Fact]
    public async Task An_answer_with_a_close_option_closes_the_task_leaves_the_pool_and_the_inbox_and_starts_no_triage()
    {
        await using var ui = await WithTasksAsync();
        await ui.PostAsync(Pool, new { id = "1" });
        await SaveTriageAsync(ui, 1, "Close 1 as implemented?", ["Close as implemented", "Keep working"], 1, ["close", "keep"]);

        var (status, result) = await ui.PostAsync(Tasks + "/1/answer-and-continue", new { text = "Option A: Close as implemented", option = 1 });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(result.GetProperty("inPool").GetBoolean());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("triageJob").ValueKind);
        Assert.True(new LocalTaskService(ui.Workspace, "demo").Get(1)!.Closed);
        Assert.Empty(ui.Launcher.Launched);
        var (_, pool) = await ui.GetAsync(Pool);
        Assert.Empty(pool.EnumerateArray());
        var (_, inbox) = await ui.GetAsync("/api/projects/demo/inbox");
        Assert.Empty(inbox.EnumerateArray());
    }

    [Fact]
    public async Task An_answer_with_a_close_and_follow_up_option_creates_a_person_task_with_the_text_of_the_option()
    {
        await using var ui = await WithTasksAsync();
        await SaveTriageAsync(ui, 1, "What now?", ["Close it", "Close it and let a person take the screenshots"], 2, ["close", "close-and-follow-up"]);

        await ui.PostAsync(Tasks + "/1/answer-and-continue", new { text = "Option B: x", option = 2 });

        var tasks = new LocalTaskService(ui.Workspace, "demo");
        Assert.True(tasks.Get(1)!.Closed);
        var followUp = Assert.Single(tasks.List(), t => t.Number != 1);
        Assert.Contains("person", followUp.Labels);
        Assert.Contains("Close it and let a person take the screenshots", followUp.Title + followUp.Body, StringComparison.Ordinal);
        Assert.Empty(ui.Launcher.Launched);
    }

    [Fact]
    public async Task A_follow_up_option_that_names_a_related_project_creates_the_task_there_and_not_a_person_task_here()
    {
        await using var ui = await WithTasksAsync();
        await ui.CreateProjectAsync("backend");
        var data = ui.Workspace.ProjectFolder("demo");
        ConfigLoader.Save(ConfigLoader.Load(ui.RepoFolder, data) with { Related = [new RelatedProjectConfig { Project = "backend", Why = "its API" }] }, ui.RepoFolder, data);
        await SaveTriageAsync(ui, 1, "What now?", ["Add the field to OrderDto in backend", "Hide it"], 1, ["close-and-follow-up", "keep"], ["backend", ""]);

        await ui.PostAsync(Tasks + "/1/answer-and-continue", new { text = "Option A: x", option = 1 });

        Assert.True(new LocalTaskService(ui.Workspace, "demo").Get(1)!.Closed);
        Assert.DoesNotContain(new LocalTaskService(ui.Workspace, "demo").List(), t => t.Number != 1);
        var created = Assert.Single(new LocalTaskService(ui.Workspace, "backend").List());
        Assert.Contains("Add the field to OrderDto in backend", created.Title, StringComparison.Ordinal);
        Assert.Contains("task #1 of project demo", created.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("person", created.Labels);
    }

    [Theory]
    [InlineData("", "demo")]
    [InlineData("backend", "backend")]
    public async Task A_follow_up_of_a_labelled_task_has_the_label(string related, string createdIn)
    {
        await using var ui = await WithTasksAsync();
        await ui.CreateProjectAsync("backend");
        var data = ui.Workspace.ProjectFolder("demo");
        ConfigLoader.Save(ConfigLoader.Load(ui.RepoFolder, data) with { Related = [new RelatedProjectConfig { Project = "backend", Why = "its API" }] }, ui.RepoFolder, data);
        new LocalTaskService(ui.Workspace, "demo").ChangeLabels(1, ["security"], null);
        await SaveTriageAsync(ui, 1, "What now?", ["Add the field", "Hide it"], 1, ["close-and-follow-up", "keep"], [related, ""]);

        await ui.PostAsync(Tasks + "/1/answer-and-continue", new { text = "Option A: x", option = 1 });

        var created = Assert.Single(new LocalTaskService(ui.Workspace, createdIn).List(includeClosed: true), t => t.Title.StartsWith("Add the field", StringComparison.Ordinal));
        Assert.Contains("security", created.Labels);
    }

    [Fact]
    public async Task A_long_follow_up_option_gets_a_short_title_and_keeps_its_full_text_in_the_body()
    {
        var first = "Let a person take the screenshots of every page because the agent cannot see them";
        var longText = first + ". " + string.Join(' ', Enumerable.Repeat("More detail about the work that follows.", 12));
        Assert.True(longText.Length > 300);
        await using var ui = await WithTasksAsync();
        await ui.CreateProjectAsync("backend");
        var data = ui.Workspace.ProjectFolder("demo");
        ConfigLoader.Save(ConfigLoader.Load(ui.RepoFolder, data) with { Related = [new RelatedProjectConfig { Project = "backend", Why = "its API" }] }, ui.RepoFolder, data);
        await SaveTriageAsync(ui, 1, "What now?", [longText, "Hide it"], 1, ["close-and-follow-up", "keep"]);

        await ui.PostAsync(Tasks + "/1/answer-and-continue", new { text = "Option A: x", option = 1 });

        var tasks = new LocalTaskService(ui.Workspace, "demo");
        Assert.True(tasks.Get(1)!.Closed);
        var followUp = Assert.Single(tasks.List(), t => t.Number != 1);
        Assert.Contains("person", followUp.Labels);
        Assert.Equal(first + ".", followUp.Title);
        Assert.Contains($"Follow-up of task #1: {longText}", followUp.Body, StringComparison.Ordinal);

        // One long sentence is cut at a word with an ellipsis; the related project gets the same short title.
        var oneSentence = string.Join(' ', Enumerable.Repeat("endless", 60));
        await SaveTriageAsync(ui, 1, "What now?", [oneSentence, "Hide it"], 1, ["close-and-follow-up", "keep"], ["backend", ""]);
        tasks.Reopen(1, "test");
        await ui.PostAsync(Tasks + "/1/answer-and-continue", new { text = "Option A: y", option = 1 });

        var created = Assert.Single(new LocalTaskService(ui.Workspace, "backend").List());
        Assert.True(created.Title.Length <= 100);
        Assert.EndsWith("…", created.Title, StringComparison.Ordinal);
        Assert.StartsWith("endless endless", created.Title, StringComparison.Ordinal);
        Assert.Contains(oneSentence, created.Body, StringComparison.Ordinal);
        Assert.True(tasks.Get(1)!.Closed);
    }

    [Fact]
    public async Task A_follow_up_option_that_names_a_project_that_is_not_related_stays_a_person_task_here()
    {
        await using var ui = await WithTasksAsync();
        await ui.CreateProjectAsync("backend");
        await SaveTriageAsync(ui, 1, "What now?", ["Change backend", "Hide it"], 1, ["close-and-follow-up", "keep"], ["backend", ""]);

        await ui.PostAsync(Tasks + "/1/answer-and-continue", new { text = "Option A: x", option = 1 });

        Assert.Empty(new LocalTaskService(ui.Workspace, "backend").List());
        var followUp = Assert.Single(new LocalTaskService(ui.Workspace, "demo").List(), t => t.Number != 1);
        Assert.Contains("person", followUp.Labels);
    }

    [Fact]
    public async Task An_answer_with_a_keep_option_still_starts_triage()
    {
        await using var ui = await WithTasksAsync();
        await SaveTriageAsync(ui, 1, "Which?", ["One", "Two"], 1, ["close", "keep"]);

        var (_, result) = await ui.PostAsync(Tasks + "/1/answer-and-continue", new { text = "Option B: Two", option = 2 });

        Assert.True(result.GetProperty("inPool").GetBoolean());
        Assert.Equal("triage", result.GetProperty("triageJob").GetProperty("kind").GetString());
        Assert.False(new LocalTaskService(ui.Workspace, "demo").Get(1)!.Closed);
    }

    private static string[] Strings(JsonElement list) => [.. list.EnumerateArray().Select(e => e.GetString()!)];

    [Fact]
    public async Task A_question_with_three_options_is_returned_with_the_options_and_the_recommended_one()
    {
        await using var ui = await WithTasksAsync();
        await SaveTriageAsync(ui, 1, "Which search? (A) products, (B) orders, (C) both. I recommend B.", ["products", "orders", "both"], 2);

        var (_, items) = await ui.GetAsync("/api/projects/demo/needs-human");

        var item = Assert.Single(items.EnumerateArray());
        Assert.Equal(["products", "orders", "both"], Strings(item.GetProperty("options")));
        Assert.Equal(1, item.GetProperty("recommended").GetInt32());
        Assert.Equal("Which search?", item.GetProperty("question").GetString());
        Assert.Contains("I recommend B", item.GetProperty("reason").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_old_result_with_options_only_in_the_prose_is_parsed()
    {
        await using var ui = await WithTasksAsync();
        await SaveTriageAsync(ui, 1, "Which search? (A) products, (B) orders, (C) both. I recommend C because it is the least surprising.");

        var (_, items) = await ui.GetAsync("/api/projects/demo/needs-human");

        var item = items[0];
        Assert.Equal(["products", "orders", "both"], Strings(item.GetProperty("options")));
        Assert.Equal(2, item.GetProperty("recommended").GetInt32());
    }

    [Fact]
    public async Task A_question_without_options_has_none_and_stays_whole()
    {
        await using var ui = await WithTasksAsync();
        await SaveTriageAsync(ui, 1, "Who should own this?");

        var (_, items) = await ui.GetAsync("/api/projects/demo/needs-human");

        Assert.Empty(items[0].GetProperty("options").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, items[0].GetProperty("recommended").ValueKind);
        Assert.Equal("Who should own this?", items[0].GetProperty("question").GetString());
    }

    [Fact]
    public async Task Save_and_continue_stores_the_answer_queues_the_task_and_starts_a_triage()
    {
        await using var ui = await WithTasksAsync();
        await SaveTriageAsync(ui, 1, "Which? (A) one (B) two.");

        var (status, result) = await ui.PostAsync(Tasks + "/1/answer-and-continue", new { text = "Option B: two" });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(result.GetProperty("inPool").GetBoolean());
        Assert.Equal("triage", result.GetProperty("triageJob").GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("note").ValueKind);
        Assert.Contains("Option B: two", result.GetProperty("task").GetProperty("task").GetProperty("body").GetString(), StringComparison.Ordinal);
        var launched = Assert.Single(ui.Launcher.Launched);
        Assert.Equal("triage", launched.Arguments[0]);
        var (_, pool) = await ui.GetAsync(Pool);
        Assert.Equal("1", Assert.Single(pool.EnumerateArray()).GetProperty("id").GetString());
        var (_, needs) = await ui.GetAsync("/api/projects/demo/needs-human");
        Assert.True(needs[0].GetProperty("inPool").GetBoolean());
        Assert.True(needs[0].GetProperty("stale").GetBoolean());
    }

    [Fact]
    public async Task Save_and_continue_keeps_the_answer_and_the_pool_entry_when_another_triage_is_running()
    {
        await using var ui = await WithTasksAsync(2);
        await ui.PostAsync(Tasks + "/1/triage");

        var (status, result) = await ui.PostAsync(Tasks + "/2/answer-and-continue", new { text = "Go ahead." });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(result.GetProperty("inPool").GetBoolean());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("triageJob").ValueKind);
        Assert.Contains("being triaged", result.GetProperty("note").GetString(), StringComparison.Ordinal);
        var (_, pool) = await ui.GetAsync(Pool);
        Assert.Equal("2", Assert.Single(pool.EnumerateArray()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task Save_and_continue_starts_no_triage_when_the_triage_lock_of_the_task_is_held_but_still_saves_and_queues()
    {
        await using var ui = await WithTasksAsync();
        ui.AliveProcesses.Add(4242);
        using var held = new Autopilot.Core.Pool.TaskRunLock(ui.Workspace, _ => true, () => 4242).AcquireTriage("demo", "1", "triage");

        var (status, result) = await ui.PostAsync(Tasks + "/1/answer-and-continue", new { text = "Go ahead." });

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(result.GetProperty("inPool").GetBoolean());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("triageJob").ValueKind);
        Assert.StartsWith("Triage of #1 is already running (process 4242)", result.GetProperty("note").GetString(), StringComparison.Ordinal);
        Assert.Empty(ui.Launcher.Launched);
        var (_, pool) = await ui.GetAsync(Pool);
        Assert.Equal("1", Assert.Single(pool.EnumerateArray()).GetProperty("id").GetString());
    }

    [Fact]
    public async Task Save_and_continue_refuses_an_empty_answer_and_changes_nothing()
    {
        await using var ui = await WithTasksAsync();

        var (status, error) = await ui.PostAsync(Tasks + "/1/answer-and-continue", new { text = "  " });

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("answer", error.GetProperty("error").GetString(), StringComparison.OrdinalIgnoreCase);
        var (_, pool) = await ui.GetAsync(Pool);
        Assert.Empty(pool.EnumerateArray());
        Assert.Empty(ui.Launcher.Launched);
    }

    [Fact]
    public async Task The_budget_fields_are_saved_and_zero_clears_the_run_limit()
    {
        await using var ui = await WithTasksAsync(0);

        var (saved, view) = await ui.SendAsync(HttpMethod.Put, Pool + "/settings", new { maxAgentRuns = 12, stopAtUsagePercent = 65 });
        Assert.Equal(HttpStatusCode.OK, saved);
        Assert.Equal(12, view.GetProperty("maxAgentRuns").GetInt32());
        Assert.Equal(65, view.GetProperty("stopAtUsagePercent").GetInt32());
        var (_, status) = await ui.GetAsync(Pool + "/status");
        Assert.Equal(12, status.GetProperty("settings").GetProperty("maxAgentRuns").GetInt32());

        var (cleared, none) = await ui.SendAsync(HttpMethod.Put, Pool + "/settings", new { maxAgentRuns = 0 });
        Assert.Equal(HttpStatusCode.OK, cleared);
        Assert.Equal(JsonValueKind.Null, none.GetProperty("maxAgentRuns").ValueKind);
        Assert.Equal(65, none.GetProperty("stopAtUsagePercent").GetInt32());
    }

    [Theory]
    [InlineData("{\"stopAtUsagePercent\":0}")]
    [InlineData("{\"stopAtUsagePercent\":101}")]
    [InlineData("{\"maxAgentRuns\":-3}")]
    public async Task A_budget_value_out_of_range_is_refused(string json)
    {
        await using var ui = await WithTasksAsync(0);

        var (status, _) = await ui.SendAsync(HttpMethod.Put, Pool + "/settings", JsonSerializer.Deserialize<JsonElement>(json));

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Fact]
    public async Task The_queue_shows_tasks_added_after_the_page_first_asked()
    {
        await using var ui = await WithTasksAsync(3);
        var (_, empty) = await ui.GetAsync(Pool);
        Assert.Empty(empty.EnumerateArray());

        await ui.PostAsync(Pool, new { id = "1" });
        await ui.PostAsync(Pool, new { id = "3" });

        var (_, queue) = await ui.GetAsync(Pool + "?fresh=true");
        Assert.Equal(["1", "3"], queue.EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray());
    }
}
