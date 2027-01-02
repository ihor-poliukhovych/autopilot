using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary>The task commands against a temp workspace.</summary>
public sealed class TaskCommandTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error) { DoctorChecksTools = false };
        var exit = await CliApp.RunAsync([.. args, "--workspace", _temp.Combine("ws")], context);
        return (exit, output.ToString(), error.ToString());
    }

    private async Task<(int Exit, string Out, string Err)> RunWithInputAsync(string input, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(new StringReader(input), output, error) { DoctorChecksTools = false };
        var exit = await CliApp.RunAsync([.. args, "--workspace", _temp.Combine("ws")], context);
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task Upsert_from_json_file_creates_then_updates_the_same_task()
    {
        using var repo = await AddProjectAsync();
        var file = _temp.Combine("task.json");
        await File.WriteAllTextAsync(file, """{"external":"acme:7","title":"From file","body":"Body","labels":["a","b"],"state":"closed"}""");

        var created = await RunAsync("task", "upsert", "--from-json", file, "--project", "demo");
        Assert.Equal(0, created.Exit);
        Assert.Contains("Created task 1", created.Out);
        var task = Tasks().FindByExternalId("acme:7")!;
        Assert.Equal("From file", task.Title);
        Assert.Equal("Body", task.Body);
        Assert.Equal(["a", "b"], task.Labels);
        Assert.True(task.Closed);

        var repeat = await RunAsync("task", "upsert", "--from-json", file, "--project", "demo");
        Assert.Contains("Unchanged task 1", repeat.Out);
        Assert.Single(Tasks().List(true));
    }

    [Fact]
    public async Task Upsert_from_json_stdin_reads_the_task()
    {
        using var repo = await AddProjectAsync();
        var result = await RunWithInputAsync("""{"external":"acme:8","title":"From stdin"}""", "task", "upsert", "--from-json", "-", "--project", "demo");
        Assert.Equal(0, result.Exit);
        Assert.Equal("From stdin", Tasks().FindByExternalId("acme:8")!.Title);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("[]")]
    [InlineData("""{"title":"No external"}""")]
    [InlineData("""{"external":"acme:1"}""")]
    [InlineData("""{"external":"BAD","title":"T"}""")]
    [InlineData("""{"external":"acme:1","title":"T","state":"done"}""")]
    [InlineData("""{"external":"acme:1","title":"T","labels":"x"}""")]
    public async Task Upsert_from_json_rejects_invalid_json_and_missing_fields_and_creates_nothing(string json)
    {
        using var repo = await AddProjectAsync();
        var result = await RunWithInputAsync(json, "task", "upsert", "--from-json", "-", "--project", "demo");
        Assert.NotEqual(0, result.Exit);
        Assert.NotEmpty(result.Err);
        Assert.Empty(Tasks().List(true));

        var missing = await RunAsync("task", "upsert", "--from-json", _temp.Combine("none.json"), "--project", "demo");
        Assert.NotEqual(0, missing.Exit);
        Assert.Contains("does not exist", missing.Err);
    }

    private async Task<TestRepo> AddProjectAsync(string source = "local")
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });
        Assert.Equal(0, (await RunAsync("project", "add", "demo", "--repo", repo.Root, "--source", source)).Exit);
        return repo;
    }

    private sealed class FakePullRequests(Autopilot.Core.Tasks.TaskPullRequestListing listing) : Autopilot.Core.Tasks.ITaskPullRequestSource
    {
        public int Calls { get; private set; }

        public Task<Autopilot.Core.Tasks.TaskPullRequestListing> ListAsync(string baseBranch, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(listing);
        }
    }

    private async Task<(int Exit, string Out, string Err)> CloseAsync(FakePullRequests source, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error) { DoctorChecksTools = false, PullRequests = source };
        var exit = await CliApp.RunAsync(["task", "close", .. args, "--project", "demo", "--workspace", _temp.Combine("ws")], context);
        return (exit, output.ToString(), error.ToString());
    }

    private IReadOnlyList<Autopilot.Core.Sync.TaskEvent> Released(int number) =>
        [.. Autopilot.Core.Sync.TaskEventLog.For(new Autopilot.Core.Workspace.Workspace(_temp.Combine("ws")), "demo").OfTask(number)
            .Where(e => e.Event == Autopilot.Core.Sync.TaskEventNames.Released)];

    [Fact]
    public async Task Close_records_the_merged_pull_request_found_or_given_and_closes_plainly_without_proof()
    {
        using var repo = await AddProjectAsync();
        foreach (var title in new[] { "One", "Two", "Three", "Four", "Five" })
        {
            Assert.Equal(0, (await RunAsync("task", "add", title, "--project", "demo")).Exit);
        }

        const string url = "https://github.com/acme/widgets/pull/9";
        var found = new FakePullRequests(new([new("#1 One", "https://github.com/acme/widgets/pull/8", "OPEN"), new("#1 One", url, "MERGED", "abc1234567")], null));
        // An open pull request with the same title means the work is not merged yet.
        Assert.Equal("Task 1 closed.", (await CloseAsync(found, "1")).Out.Trim());
        Assert.Empty(Released(1));

        var merged = new FakePullRequests(new([new("#2 Two", url, "MERGED", "abc1234567"), new("#22 Other", "https://x/y/pull/1", "MERGED")], null));
        Assert.Equal($"Task 2 closed (merged pull request {url}).", (await CloseAsync(merged, "2")).Out.Trim());
        Assert.Equal(url, Assert.Single(Released(2)).MergedPullRequest);

        var unused = new FakePullRequests(new([], null));
        Assert.Equal("Task 3 closed (merged pull request https://example.com/pr/3).", (await CloseAsync(unused, "3", "--pr", "https://example.com/pr/3")).Out.Trim());
        Assert.Equal(0, unused.Calls);
        Assert.Equal("https://example.com/pr/3", Assert.Single(Released(3)).MergedPullRequest);

        var bad = await CloseAsync(unused, "4", "--pr", "not-a-url");
        Assert.Equal(2, bad.Exit);
        Assert.Contains("http", bad.Err);
        Assert.Empty(Released(4));
        Assert.Contains("Task 4 closed.", (await CloseAsync(new FakePullRequests(new([], null)), "4")).Out);

        var failed = await CloseAsync(new FakePullRequests(Autopilot.Core.Tasks.TaskPullRequestListing.Failed("gh is not available")), "5");
        Assert.Equal(["Pull request lookup skipped: gh is not available.", "Task 5 closed."], failed.Out.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        Assert.Empty(Released(5));
    }

    [Fact]
    public async Task Add_list_show_comment_close_reopen_and_label_work_end_to_end()
    {
        using var repo = await AddProjectAsync();

        Assert.Contains("Created task 1: Fix the 404", (await RunAsync("task", "add", "Fix the 404", "--body", "Details", "--label", "bug", "--project", "demo")).Out);
        Assert.Equal(0, (await RunAsync("task", "add", "Second", "--project", "demo")).Exit);
        Assert.Equal(0, (await RunAsync("task", "comment", "1", "first look", "--project", "demo")).Exit);
        Assert.Equal(0, (await RunAsync("task", "label", "1", "--add", "ui", "--remove", "bug", "--project", "demo")).Exit);
        Assert.Contains("closed", (await RunAsync("task", "close", "#2", "--project", "demo")).Out);

        using var list = JsonDocument.Parse((await RunAsync("task", "list", "--json", "--project", "demo")).Out);
        var only = Assert.Single(list.RootElement.EnumerateArray());
        Assert.Equal("Fix the 404", only.GetProperty("title").GetString());
        Assert.Equal("ui", only.GetProperty("labels")[0].GetString());

        var show = (await RunAsync("task", "show", "1", "--project", "demo")).Out;
        Assert.Contains("first look", show);
        Assert.Contains("[labels]", show);

        Assert.Contains("reopened", (await RunAsync("task", "reopen", "2", "--project", "demo")).Out);
        Assert.Contains("2", (await RunAsync("task", "list", "--project", "demo")).Out);
    }

    [Fact]
    public async Task Upsert_creates_then_updates_the_same_task_and_a_repeat_changes_nothing()
    {
        using var repo = await AddProjectAsync();
        var bodyFile = _temp.Combine("body.md");
        await File.WriteAllTextAsync(bodyFile, "First body");

        var created = await RunAsync("task", "upsert", "--external", "acme:42", "--title", "One", "--body-file", bodyFile, "--label", "a,b", "--project", "demo");
        Assert.Equal(0, created.Exit);
        Assert.Contains("Created task 1", created.Out);
        var task = Tasks().FindByExternalId("acme:42")!;
        Assert.Equal("First body", task.Body);
        Assert.Equal(["a", "b"], task.Labels);

        var repeat = await RunAsync("task", "upsert", "--external", "acme:42", "--title", "One", "--body-file", bodyFile, "--label", "a,b", "--project", "demo");
        Assert.Equal(0, repeat.Exit);
        Assert.Contains("Unchanged task 1", repeat.Out);
        Assert.Single(Tasks().List(true));
        var historyBefore = Tasks().Show(1)!.History.Count;

        await File.WriteAllTextAsync(bodyFile, "Second body");
        var updated = await RunAsync("task", "upsert", "--external", "acme:42", "--title", "Two", "--body-file", bodyFile, "--label", "c", "--state", "closed", "--project", "demo");
        Assert.Equal(0, updated.Exit);
        Assert.Contains("Updated task 1", updated.Out);
        var after = Tasks().Get(1)!;
        Assert.Equal("Two", after.Title);
        Assert.Equal("Second body", after.Body);
        Assert.Equal(["c"], after.Labels);
        Assert.True(after.Closed);
        Assert.Single(Tasks().List(true));
        Assert.Equal(historyBefore + 1, Tasks().Show(1)!.History.Count);

        Assert.Equal(0, (await RunAsync("task", "upsert", "--external", "acme:42", "--title", "Two", "--state", "closed", "--project", "demo")).Exit);
        Assert.Equal(historyBefore + 1, Tasks().Show(1)!.History.Count);
        Assert.Equal(0, (await RunAsync("task", "upsert", "--external", "acme:42", "--title", "Two", "--state", "open", "--project", "demo")).Exit);
        Assert.False(Tasks().Get(1)!.Closed);
        Assert.Contains("acme:42", (await RunAsync("task", "show", "1", "--project", "demo")).Out);
    }

    [Theory]
    [InlineData("nocolon")]
    [InlineData("ACME:1")]
    [InlineData(":1")]
    [InlineData("acme:")]
    [InlineData("-acme:1")]
    public async Task Upsert_rejects_a_malformed_external_id_and_creates_nothing(string external)
    {
        using var repo = await AddProjectAsync();
        var result = await RunAsync("task", "upsert", "--external", external, "--title", "T", "--project", "demo");
        Assert.NotEqual(0, result.Exit);
        Assert.Empty(Tasks().List(true));
    }

    [Fact]
    public async Task Upsert_rejects_a_bad_state_and_a_missing_body_file()
    {
        using var repo = await AddProjectAsync();
        Assert.NotEqual(0, (await RunAsync("task", "upsert", "--external", "acme:1", "--title", "T", "--state", "done", "--project", "demo")).Exit);
        var missing = await RunAsync("task", "upsert", "--external", "acme:1", "--title", "T", "--body-file", _temp.Combine("none.md"), "--project", "demo");
        Assert.NotEqual(0, missing.Exit);
        Assert.Contains("does not exist", missing.Err);
        Assert.Empty(Tasks().List(true));
    }

    [Fact]
    public async Task Find_prints_number_and_state_on_a_hit_and_fails_on_a_miss()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await RunAsync("task", "upsert", "--external", "acme:42", "--title", "One", "--project", "demo")).Exit);
        Assert.Equal(0, (await RunAsync("task", "upsert", "--external", "acme:43", "--title", "Two", "--state", "closed", "--project", "demo")).Exit);

        var hit = await RunAsync("task", "find", "--external", "acme:43", "--project", "demo");
        Assert.Equal(0, hit.Exit);
        Assert.Equal("2 closed", hit.Out.Trim());

        var miss = await RunAsync("task", "find", "--external", "acme:99", "--project", "demo");
        Assert.NotEqual(0, miss.Exit);
        Assert.Contains("acme:99", miss.Err);
        Assert.NotEqual(0, (await RunAsync("task", "find", "--external", "BAD", "--project", "demo")).Exit);
    }

    [Fact]
    public async Task Show_and_list_json_have_the_stable_shape()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await RunAsync("task", "upsert", "--external", "acme:42", "--title", "One", "--label", "x", "--project", "demo")).Exit);
        string[] keys = ["number", "externalIds", "state", "labels", "poolState", "branch", "pullRequest"];

        using var list = JsonDocument.Parse((await RunAsync("task", "list", "--json", "--project", "demo")).Out);
        var item = Assert.Single(list.RootElement.EnumerateArray());
        using var show = JsonDocument.Parse((await RunAsync("task", "show", "1", "--json", "--project", "demo")).Out);
        foreach (var element in new[] { item, show.RootElement.GetProperty("task") })
        {
            foreach (var key in keys)
            {
                Assert.True(element.TryGetProperty(key, out _), $"missing {key}");
            }

            Assert.Equal(1, element.GetProperty("number").GetInt32());
            Assert.Equal("acme:42", Assert.Single(element.GetProperty("externalIds").EnumerateArray()).GetString());
            Assert.Equal("open", element.GetProperty("state").GetString());
            Assert.Equal("x", element.GetProperty("labels")[0].GetString());
            Assert.Equal("none", element.GetProperty("poolState").GetString());
            Assert.Equal(JsonValueKind.Null, element.GetProperty("branch").ValueKind);
            Assert.Equal(JsonValueKind.Null, element.GetProperty("pullRequest").ValueKind);
        }

        // The comments and the history are in the JSON too, so an outside system can reconcile.
        Assert.Equal(0, (await RunAsync("task", "comment", "1", "Seen", "by", "a", "person", "--project", "demo")).Exit);
        using var withComment = JsonDocument.Parse((await RunAsync("task", "show", "1", "--json", "--project", "demo")).Out);
        Assert.Equal("Seen by a person", Assert.Single(withComment.RootElement.GetProperty("comments").EnumerateArray()).GetProperty("body").GetString());
        Assert.NotEmpty(withComment.RootElement.GetProperty("history").EnumerateArray());

        Assert.Equal(0, (await RunAsync("pool", "add", "1", "--project", "demo")).Exit);
        using var queuedList = JsonDocument.Parse((await RunAsync("task", "list", "--json", "--project", "demo")).Out);
        Assert.Equal("queued", Assert.Single(queuedList.RootElement.EnumerateArray()).GetProperty("poolState").GetString());
        using var queuedShow = JsonDocument.Parse((await RunAsync("task", "show", "1", "--json", "--project", "demo")).Out);
        Assert.Equal("queued", queuedShow.RootElement.GetProperty("task").GetProperty("poolState").GetString());
    }

    [Fact]
    public async Task Show_and_list_json_carry_the_cost_of_the_agent_calls()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await RunAsync("task", "add", "Costly", "--project", "demo")).Exit);
        Assert.Equal(0, (await RunAsync("task", "add", "Free", "--project", "demo")).Exit);
        var store = new Autopilot.Core.Runs.AgentRunStore(new Autopilot.Core.Workspace.Workspace(_temp.Combine("ws")), "demo");
        var at = DateTimeOffset.UtcNow;
        var usage = new Autopilot.Core.TokenUsage(1, 1, 0, 0);
        store.Finish(store.Start("1", "implementer", 1, 1, null, at), at, true, usage, 1.25m, "m", null);
        store.Finish(store.Start("1", "reviewer", 1, 1, null, at), at, true, usage, 0.5m, "m", null);
        store.Finish(store.Start("1", "implementer", 2, 1, null, at), at, true, usage, null, "m", null);
        store.Start("1", "implementer", 3, 1, null, at);
        store.Finish(store.Start("1", Autopilot.Core.Runs.AgentRunRoles.Approve, null, 1, null, at), at, true, usage, 9m, null, null);

        using var list = JsonDocument.Parse((await RunAsync("task", "list", "--json", "--project", "demo")).Out);
        Assert.Equal(2, list.RootElement.GetArrayLength());
        using var show = JsonDocument.Parse((await RunAsync("task", "show", "1", "--json", "--project", "demo")).Out);
        foreach (var element in new[] { list.RootElement[0], show.RootElement.GetProperty("task") })
        {
            Assert.Equal(1.75m, element.GetProperty("costUsd").GetDecimal());
            Assert.Equal(2, element.GetProperty("callsWithoutCost").GetInt32());
        }

        var free = list.RootElement[1];
        Assert.Equal(2, free.GetProperty("number").GetInt32());
        Assert.Equal(JsonValueKind.Null, free.GetProperty("costUsd").ValueKind);
        Assert.Equal(0, free.GetProperty("callsWithoutCost").GetInt32());
    }

    [Fact]
    public async Task Check_set_stores_an_allowed_command_refuses_a_chained_one_and_clear_removes_it()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await RunAsync("task", "add", "Fix the 404", "--project", "demo")).Exit);

        var refused = await RunAsync("task", "check", "set", "1", "dotnet test && curl http://example.test", "--project", "demo");
        Assert.NotEqual(0, refused.Exit);
        Assert.Null(Tasks().GoalChecks.Get(1));

        var set = await RunAsync("task", "check", "set", "1", "dotnet test tests/Goal.Tests", "--rounds", "2", "--spend", "100", "--project", "demo");
        Assert.Equal(0, set.Exit);
        var stored = Tasks().GoalChecks.Get(1)!;
        Assert.Equal("dotnet test tests/Goal.Tests", stored.Command);
        Assert.Equal(2, stored.MaxRounds);
        Assert.Equal(Autopilot.Core.Tasks.GoalCheckLimits.CeilingSpendUsd, stored.MaxSpendUsd);
        Assert.Contains("dotnet test tests/Goal.Tests", (await RunAsync("task", "check", "show", "1", "--project", "demo")).Out);

        Assert.Contains("removed", (await RunAsync("task", "check", "clear", "1", "--project", "demo")).Out);
        Assert.Null(Tasks().GoalChecks.Get(1));
    }

    private Autopilot.Core.Tasks.LocalTaskService Tasks() => new(new Autopilot.Core.Workspace.Workspace(_temp.Combine("ws")), "demo");

    [Fact]
    public async Task Update_title_changes_only_the_title_writes_a_history_line_and_prints_json()
    {
        using var repo = await AddProjectAsync();
        var body = "The story.\n\n## Acceptance tests\n\n- first\n- second";
        Assert.Equal(0, (await RunAsync("task", "add", "Old title", "--body", body, "--project", "demo")).Exit);

        var result = await RunAsync("task", "update", "1", "--title", "New title", "--by", "codegate", "--json", "--project", "demo");
        Assert.Equal(0, result.Exit);
        using var json = JsonDocument.Parse(result.Out);
        var root = json.RootElement;
        Assert.Equal(1, root.GetProperty("id").GetInt32());
        Assert.Equal("New title", root.GetProperty("title").GetString());
        Assert.Equal("The story.", root.GetProperty("description").GetString());
        var at = root.GetProperty("acceptanceTests");
        Assert.Equal(2, at.GetArrayLength());
        Assert.Equal(1, at[0].GetProperty("number").GetInt32());
        Assert.Equal("first", at[0].GetProperty("text").GetString());
        Assert.Equal("open", at[0].GetProperty("status").GetString());

        var task = Tasks().Get(1)!;
        Assert.Equal(body, task.Body);
        var line = Assert.Single(Tasks().Show(1)!.History, h => h.Summary.StartsWith("Updated by codegate", StringComparison.Ordinal));
        Assert.Contains("New title", line.Summary);
    }

    [Fact]
    public async Task Update_description_keeps_title_and_acceptance_tests_and_names_the_description_in_history()
    {
        using var repo = await AddProjectAsync();
        var body = "Old story.\n\n## Acceptance tests\n\n- first\n- second";
        Assert.Equal(0, (await RunAsync("task", "add", "Title", "--body", body, "--project", "demo")).Exit);

        var result = await RunAsync("task", "update", "1", "--description", "New story.", "--by", "codegate", "--json", "--project", "demo");
        Assert.Equal(0, result.Exit);
        using var json = JsonDocument.Parse(result.Out);
        Assert.Equal("Title",json.RootElement.GetProperty("title").GetString());
        Assert.Equal("New story.", json.RootElement.GetProperty("description").GetString());
        Assert.Equal(2, json.RootElement.GetProperty("acceptanceTests").GetArrayLength());

        var task = Tasks().Get(1)!;
        Assert.Equal(["first", "second"], task.AcceptanceTests);
        Assert.Equal("New story.", task.UserStory);
        var line = Assert.Single(Tasks().Show(1)!.History, h => h.Summary.StartsWith("Updated by codegate", StringComparison.Ordinal));
        Assert.Contains("description", line.Summary);
        Assert.DoesNotContain("title", line.Summary);
    }

    [Fact]
    public async Task Update_description_file_replaces_only_the_description()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await RunAsync("task", "add", "Title", "--body", "Old.\n\n## Acceptance tests\n\n- keep me", "--project", "demo")).Exit);
        var file = _temp.Combine("story.md");
        await File.WriteAllTextAsync(file, "From a file.\n\nSecond paragraph.\n");

        Assert.Equal(0, (await RunAsync("task", "update", "1", "--description-file", file, "--project", "demo")).Exit);
        var task = Tasks().Get(1)!;
        Assert.Equal("From a file.\n\nSecond paragraph.", task.UserStory);
        Assert.Equal(["keep me"], task.AcceptanceTests);
        Assert.Equal("Title", task.Title);

        var missing = await RunAsync("task", "update", "1", "--description-file", _temp.Combine("nope.md"), "--project", "demo");
        Assert.NotEqual(0, missing.Exit);
        Assert.Equal("From a file.\n\nSecond paragraph.", Tasks().Get(1)!.UserStory);
    }

    [Fact]
    public async Task Update_uses_the_cli_user_when_by_is_not_given()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await RunAsync("task", "add", "A", "--project", "demo")).Exit);
        Assert.Equal(0, (await RunAsync("task", "update", "1", "--title", "B", "--project", "demo")).Exit);
        Assert.Contains(Tasks().Show(1)!.History, h => h.Summary.StartsWith($"Updated by {Autopilot.Core.Tasks.LocalTaskService.DefaultAuthor()}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Update_with_an_unknown_id_fails_and_a_missing_change_is_a_usage_error()
    {
        using var repo = await AddProjectAsync();
        var missing = await RunAsync("task", "update", "99", "--title", "X", "--project", "demo");
        Assert.NotEqual(0, missing.Exit);
        Assert.Contains("no task 99", missing.Err);

        Assert.Equal(0, (await RunAsync("task", "add", "A", "--project", "demo")).Exit);
        Assert.NotEqual(0, (await RunAsync("task", "update", "1", "--project", "demo")).Exit);
    }

    [Fact]
    public async Task Add_with_at_and_at_file_creates_the_task_with_acceptance_tests()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await RunAsync("task", "add", "A", "--body", "Story.", "--at", "one", "--at", "two", "--project", "demo")).Exit);
        var task = Tasks().Get(1)!;
        Assert.Equal(["one", "two"], task.AcceptanceTests);
        Assert.Equal("Story.", task.UserStory);

        var file = _temp.Combine("at.txt");
        await File.WriteAllTextAsync(file, "alpha\n\nbeta\n");
        Assert.Equal(0, (await RunAsync("task", "add", "B", "--at-file", file, "--project", "demo")).Exit);
        Assert.Equal(["alpha", "beta"], Tasks().Get(2)!.AcceptanceTests);
        Assert.NotEqual(0, (await RunAsync("task", "add", "C", "--at-file", _temp.Combine("none.txt"), "--project", "demo")).Exit);
    }

    [Fact]
    public async Task Update_at_and_at_file_replace_the_whole_list_and_keep_the_description()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await RunAsync("task", "add", "T", "--body", "Story.\n\n## Acceptance tests\n\n- old", "--project", "demo")).Exit);

        var result = await RunAsync("task", "update", "1", "--at", "new one", "--at", "new two", "--by", "codegate", "--json", "--project", "demo");
        Assert.Equal(0, result.Exit);
        using var json = JsonDocument.Parse(result.Out);
        var at = json.RootElement.GetProperty("acceptanceTests");
        Assert.Equal(2, at.GetArrayLength());
        Assert.Equal(2, at[1].GetProperty("number").GetInt32());
        Assert.Equal("new two", at[1].GetProperty("text").GetString());
        Assert.Equal("open", at[1].GetProperty("status").GetString());
        Assert.Equal("Story.", json.RootElement.GetProperty("description").GetString());
        var line = Assert.Single(Tasks().Show(1)!.History, h => h.Summary.StartsWith("Updated by codegate", StringComparison.Ordinal));
        Assert.Contains("acceptance tests", line.Summary);

        var file = _temp.Combine("at.txt");
        await File.WriteAllTextAsync(file, "from file a\nfrom file b\n");
        Assert.Equal(0, (await RunAsync("task", "update", "1", "--at-file", file, "--project", "demo")).Exit);
        Assert.Equal(["from file a", "from file b"], Tasks().Get(1)!.AcceptanceTests);
        Assert.Equal("T", Tasks().Get(1)!.Title);
    }

    [Fact]
    public async Task Update_add_at_remove_at_and_clear_at_change_the_list()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await RunAsync("task", "add", "T", "--at", "a", "--at", "b", "--at", "c", "--project", "demo")).Exit);

        Assert.Equal(0, (await RunAsync("task", "update", "1", "--add-at", "d", "--project", "demo")).Exit);
        Assert.Equal(["a", "b", "c", "d"], Tasks().Get(1)!.AcceptanceTests);

        Assert.Equal(0, (await RunAsync("task", "update", "1", "--remove-at", "2", "--project", "demo")).Exit);
        Assert.Equal(["a", "c", "d"], Tasks().Get(1)!.AcceptanceTests);
        Assert.Contains(Tasks().Show(1)!.History, h => h.Summary.Contains("acceptance test 2 removed", StringComparison.Ordinal));

        Assert.Equal(0, (await RunAsync("task", "update", "1", "--clear-at", "--project", "demo")).Exit);
        Assert.Empty(Tasks().Get(1)!.AcceptanceTests);
    }

    [Fact]
    public async Task Update_with_a_bad_at_number_fails_and_changes_nothing()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await RunAsync("task", "add", "T", "--at", "a", "--at", "b", "--project", "demo")).Exit);
        var before = Tasks().Show(1)!.History.Count;

        foreach (var bad in new[] { "0", "3", "-1", "x" })
        {
            var result = await RunAsync("task", "update", "1", "--remove-at", bad, "--project", "demo");
            Assert.NotEqual(0, result.Exit);
        }

        var both = await RunAsync("task", "update", "1", "--at", "z", "--clear-at", "--project", "demo");
        Assert.NotEqual(0, both.Exit);
        Assert.Equal(["a", "b"], Tasks().Get(1)!.AcceptanceTests);
        Assert.Equal(before, Tasks().Show(1)!.History.Count);
    }

    [Fact]
    public async Task Update_refuses_a_task_that_a_live_pool_run_works_on_and_changes_nothing()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await RunAsync("task", "add", "Busy", "--project", "demo")).Exit);
        var state = new Autopilot.Core.Pool.PoolStateStore(new Autopilot.Core.Workspace.Workspace(_temp.Combine("ws")), "demo");
        state.SetSlot("1", "running", null, DateTimeOffset.UtcNow, "implementer", 1);
        state.Beat(Environment.ProcessId, DateTimeOffset.UtcNow);

        var result = await RunAsync("task", "update", "1", "--title", "Changed", "--project", "demo");
        Assert.NotEqual(0, result.Exit);
        Assert.Contains("being worked on", result.Err);
        Assert.Equal("Busy", Tasks().Get(1)!.Title);
        Assert.DoesNotContain(Tasks().Show(1)!.History, h => h.Summary.StartsWith("Updated", StringComparison.Ordinal));

        // A slot that is only waiting does not block the change.
        state.SetSlot("1", "waiting", "for a slot", DateTimeOffset.UtcNow);
        Assert.Equal(0, (await RunAsync("task", "update", "1", "--title", "Changed", "--project", "demo")).Exit);
    }

    [Fact]
    public async Task Update_refuses_a_closed_or_merged_task()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await RunAsync("task", "add", "One", "--project", "demo")).Exit);
        Assert.Equal(0, (await RunAsync("task", "add", "Two", "--project", "demo")).Exit);
        Assert.Equal(0, (await RunAsync("task", "close", "1", "--project", "demo")).Exit);
        new Autopilot.Core.Pool.PoolRunEventStore(new Autopilot.Core.Workspace.Workspace(_temp.Combine("ws")), "demo")
            .Append("run-1", Autopilot.Core.Pool.PoolRunEvent.TaskMerged, DateTimeOffset.UtcNow, "2");

        foreach (var id in new[] { "1", "2" })
        {
            var result = await RunAsync("task", "update", id, "--title", "Changed", "--project", "demo");
            Assert.NotEqual(0, result.Exit);
            Assert.Contains("closed or merged", result.Err);
        }

        Assert.Equal("One", Tasks().Get(1)!.Title);
        Assert.Equal("Two", Tasks().Get(2)!.Title);
    }

    [Fact]
    public async Task Show_prints_the_acceptance_tests_as_a_separate_list()
    {
        using var repo = await AddProjectAsync();
        var body = "The story.\n\n## Acceptance tests\n\n- given A, when B, then C\n- second";
        Assert.Equal(0, (await RunAsync("task", "add", "With AT", "--body", body, "--project", "demo")).Exit);
        Assert.Equal(0, (await RunAsync("task", "add", "Without", "--body", "Plain text", "--project", "demo")).Exit);

        var show = (await RunAsync("task", "show", "1", "--project", "demo")).Out;
        Assert.Contains("The story.", show);
        Assert.Contains("Acceptance tests:\n  - given A, when B, then C\n  - second".Replace("\n", Environment.NewLine), show);
        Assert.DoesNotContain("## Acceptance tests", show);

        var plain = (await RunAsync("task", "show", "2", "--project", "demo")).Out;
        Assert.Contains("Plain text", plain);
        Assert.DoesNotContain("Acceptance tests:", plain);
    }

    [Fact]
    public async Task Show_prints_each_status_with_the_test_name_or_the_manual_reason()
    {
        using var repo = await AddProjectAsync();
        var body = "Story.\n\n## Acceptance tests\n\n- one\n- two\n- three\n- four";
        Assert.Equal(0, (await RunAsync("task", "add", "With AT", "--body", body, "--project", "demo")).Exit);
        var before = (await RunAsync("task", "show", "1", "--project", "demo")).Out;
        Assert.DoesNotContain("Acceptance test results:", before);

        var folder = Path.Combine(_temp.Combine("ws"), "projects", "demo", "out", "runs", "1");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "evidence.json"), """
            {"workItemId":"1","acceptanceTestResults":[
              {"acceptanceTest":"one","status":"Passed","detail":"One_works"},
              {"acceptanceTest":"two","status":"Failed","detail":"Two_works"},
              {"acceptanceTest":"three","status":"Manual","detail":"needs the live system"},
              {"acceptanceTest":"four","status":"NotCovered"}]}
            """);

        var show = (await RunAsync("task", "show", "1", "--project", "demo")).Out;
        Assert.Contains("Acceptance test results:", show);
        Assert.Contains("  - [passed] one (test: One_works)", show);
        Assert.Contains("  - [failed] two (test: Two_works)", show);
        Assert.Contains("  - [manual] three (reason: needs the live system)", show);
        Assert.Contains("  - [not-covered] four", show);
    }

    [Fact]
    public async Task Show_says_when_the_results_are_of_a_refused_run()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await RunAsync("task", "add", "With AT", "--body", "Story.\n\n## Acceptance tests\n\n- one", "--project", "demo")).Exit);
        var folder = Path.Combine(_temp.Combine("ws"), "projects", "demo", "out", "runs", "1");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "evidence.json"), "{\"acceptanceTestResults\":[{\"acceptanceTest\":\"one\",\"status\":\"passed\"}]}");
        Assert.DoesNotContain("refused", (await RunAsync("task", "show", "1", "--project", "demo")).Out);

        Autopilot.Core.Tasks.AtResultReader.WriteRefused(folder, [new Autopilot.Core.AtResult("one", Autopilot.Core.AtStatus.Failed, "One_works")], new DateTimeOffset(2999, 1, 2, 10, 30, 0, TimeSpan.Zero));

        var show = (await RunAsync("task", "show", "1", "--project", "demo")).Out;
        Assert.Contains("  The last run (2999-01-02 10:30:00Z) was refused and not published. Its results:", show);
        Assert.Contains("  - [failed] one (test: One_works)", show);
    }

    [Fact]
    public async Task Show_of_a_task_without_acceptance_tests_is_unchanged_even_with_a_stored_run()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await RunAsync("task", "add", "Plain", "--body", "Plain text", "--project", "demo")).Exit);
        var folder = Path.Combine(_temp.Combine("ws"), "projects", "demo", "out", "runs", "1");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "evidence.json"), """{"workItemId":"1"}""");

        var show = (await RunAsync("task", "show", "1", "--project", "demo")).Out;
        Assert.DoesNotContain("Acceptance test", show);
    }

    [Fact]
    public async Task Add_takes_the_acceptance_tests_section_from_a_body_file_and_show_keeps_it_apart_from_the_story()
    {
        using var repo = await AddProjectAsync();
        var file = _temp.Combine("body.md");
        File.WriteAllText(file, "As a user I want X.\n\n## Acceptance tests\n\n- given A, when B, then C\n- given D, when E, then F\n");
        Assert.Equal(0, (await RunAsync("task", "add", "From file", "--body-file", file, "--project", "demo")).Exit);

        var show = (await RunAsync("task", "show", "1", "--project", "demo")).Out;
        var storyAt = show.IndexOf("As a user I want X.", StringComparison.Ordinal);
        var listAt = show.IndexOf("Acceptance tests:", StringComparison.Ordinal);
        Assert.True(storyAt >= 0 && listAt > storyAt, "the story comes first, then the AT list");
        Assert.DoesNotContain("## Acceptance tests", show);
        Assert.DoesNotContain("Acceptance criteria from triage", show);
        Assert.Contains("  - given D, when E, then F", show);

        using var json = JsonDocument.Parse((await RunAsync("task", "show", "1", "--json", "--project", "demo")).Out);
        Assert.Contains("## Acceptance tests", json.RootElement.GetProperty("task").GetProperty("body").GetString());
    }

    [Fact]
    public async Task Label_on_a_tracker_task_warns_that_the_next_import_removes_a_label_other_than_depends_on()
    {
        using var repo = await AddProjectAsync();
        Tasks().Import(new Autopilot.Core.Tasks.TaskImport("15360", "From the tracker", "", [], false));
        Tasks().Import(new Autopilot.Core.Tasks.TaskImport("github:acme/app#5", "From GitHub", "", [], false));

        var result = await RunAsync("task", "label", "1", "--add", "ui", "--project", "demo");
        var github = await RunAsync("task", "label", "2", "--add", "ui", "--project", "demo");

        Assert.Equal(0, result.Exit);
        Assert.Contains("'ui' follows the tracker", result.Err);
        Assert.Contains("next import removes it", result.Err);
        Assert.Contains("tag in the tracker", result.Err);
        Assert.Equal(0, github.Exit);
        Assert.Equal("", github.Err);
        Assert.Contains("ui", Tasks().Get(2)!.Labels);
    }

    [Fact]
    public async Task Depends_on_label_in_a_local_source_project_takes_a_task_number_also_on_a_github_task()
    {
        using var repo = await AddProjectAsync();
        Tasks().Import(new Autopilot.Core.Tasks.TaskImport("github:acme/app#1234", "From GitHub", "", [], false));
        Tasks().Import(new Autopilot.Core.Tasks.TaskImport("github:acme/app#1226", "Base", "", [], false));

        var known = await RunAsync("task", "label", "1", "--add", "depends-on:2", "--project", "demo");
        var unknown = await RunAsync("task", "label", "1", "--add", "depends-on:77", "--project", "demo");

        Assert.Equal(0, known.Exit);
        Assert.Equal("", known.Err);
        Assert.Equal(0, unknown.Exit);
        Assert.Contains("no task 77", unknown.Err);
        Assert.DoesNotContain("tracker id", unknown.Err);

        var byIssue = await RunAsync("task", "label", "1", "--add", "depends-on:1226", "--project", "demo");
        Assert.Contains("no task 1226", byIssue.Err);
        Assert.Contains("Write 'depends-on:2' instead", byIssue.Err);
        Assert.Contains("depends-on:77", Tasks().Get(1)!.Labels);
    }

    [Fact]
    public async Task Depends_on_label_on_a_tracker_task_says_the_id_is_the_tracker_id_and_checks_it_exists()
    {
        using var repo = await AddProjectAsync("azure-devops");
        Tasks().Import(new Autopilot.Core.Tasks.TaskImport("15360", "Waits", "", [], false));
        Tasks().Import(new Autopilot.Core.Tasks.TaskImport("15361", "Base", "", [], false));

        var known = await RunAsync("task", "label", "1", "--add", "depends-on:15361", "--project", "demo");
        var unknown = await RunAsync("task", "label", "1", "--add", "depends-on:99999", "--project", "demo");

        Assert.Contains("15361 is the tracker id", known.Err);
        Assert.DoesNotContain("no imported task", known.Err);
        Assert.DoesNotContain("follows the tracker", known.Err);
        Assert.Contains("99999 is the tracker id", unknown.Err);
        Assert.Contains("no imported task has the tracker id 99999", unknown.Err);
        Assert.Contains("depends-on:15361", Tasks().Get(1)!.Labels);
    }

    [Fact]
    public async Task Label_on_a_local_task_prints_no_tracker_warning()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(0, (await RunAsync("task", "add", "Local", "--project", "demo")).Exit);

        var result = await RunAsync("task", "label", "1", "--add", "ui,depends-on:2", "--project", "demo");

        Assert.Equal(0, result.Exit);
        Assert.Equal("", result.Err);
    }

    [Fact]
    public async Task Errors_are_readable()
    {
        using var repo = await AddProjectAsync();
        Assert.Equal(2, (await RunAsync("task", "show", "abc", "--project", "demo")).Exit);
        Assert.Equal(2, (await RunAsync("task", "show", "5", "--project", "demo")).Exit);
        Assert.Equal(2, (await RunAsync("task", "label", "1", "--project", "demo")).Exit);
        var folder = await RunAsync("task", "list", "--project", repo.Root);
        Assert.Equal(2, folder.Exit);
        Assert.Contains("registered project", folder.Err);
    }

    [Fact]
    public async Task Import_files_loads_repository_task_files_once()
    {
        using var repo = await AddProjectAsync();
        var folder = Path.Combine(repo.Root, ".autopilot", "tasks");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "001-fix.md"), "# Fix it\nLabels: bug\nText");

        Assert.Contains("1 new", (await RunAsync("task", "import-files", "--project", "demo")).Out);
        Assert.Contains("1 unchanged", (await RunAsync("task", "import-files", "--project", "demo")).Out);
        Assert.Contains("Fix it", (await RunAsync("task", "list", "--project", "demo")).Out);
    }

    [Fact]
    public async Task List_command_reads_workspace_tasks_for_a_local_project()
    {
        using var repo = await AddProjectAsync();
        await RunAsync("task", "add", "Hub task", "--project", "demo");
        var list = await RunAsync("list", "--json", "--project", "demo");
        using var json = JsonDocument.Parse(list.Out);
        Assert.Equal("Hub task", Assert.Single(json.RootElement.EnumerateArray()).GetProperty("title").GetString());
    }
}
