using Autopilot.Core.Config;
using Autopilot.Core.Scheduling;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Prompt schedules (task 585, slice 1): the store, the headless run with a fake agent, the time limit and the needs-a-look rule.</summary>
public sealed class PromptScheduleTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public PromptScheduleTests()
    {
        Directory.CreateDirectory(Repo);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private string Repo => Path.Combine(_temp, "repo");

    private string RunsFolder => Path.Combine(_temp, "ws", "runs");

    private PromptScheduleStore Store(TimeProvider? clock = null) => new(new Ws(Path.Combine(_temp, "ws")), "demo", clock);

    private ScheduledPromptRunner Runner(PromptScheduleStore store, IAgentRunner agent, Func<PromptSchedule, TimeSpan>? limit = null) =>
        new(store, agent, Repo, RunsFolder, ["dotnet build"], null, limit);

    private static PromptSchedule Hello(string id = "hello") => new(id, "Hello", "Say hello in one line.", "daily", "23:59");

    private static AgentRunResult Ok(string text, decimal? cost = 0.42m) =>
        new(true, text, null, 2, TokenUsage.Zero, TimeSpan.FromSeconds(1), "m", null, cost);

    private sealed class FakeAgent(Func<AgentRunRequest, CancellationToken, Task<AgentRunResult>> respond) : IAgentRunner
    {
        public List<AgentRunRequest> Requests { get; } = [];

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
        {
            lock (Requests)
            {
                Requests.Add(request);
            }

            return respond(request, ct);
        }
    }

    private sealed class MovableClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    // ---------- the store ----------

    [Fact]
    public void Add_stores_the_schedule_off_and_keeps_every_field()
    {
        var store = Store();
        store.Add(Hello() with { Model = "sonnet", TimeLimitMinutes = 10, McpServers = ["db"], ExtraWriteFolders = [Path.GetFullPath(_temp)] });

        var read = Assert.Single(store.List());
        Assert.Equal("hello", read.Id);
        Assert.Equal("Say hello in one line.", read.Prompt);
        Assert.Equal("23:59", read.At);
        Assert.Equal("sonnet", read.Model);
        Assert.Equal(10, read.TimeLimitMinutes);
        Assert.Equal(["db"], read.McpServers);
        Assert.Single(read.ExtraWriteFolders);
        Assert.False(read.Enabled);
        Assert.Null(read.ImportedFrom);
        Assert.Equal("every day 23:59", read.When);
    }

    [Fact]
    public void An_id_is_unique_per_project_and_bad_input_is_refused()
    {
        var store = Store();
        store.Add(Hello());

        Assert.Throws<Autopilot.Core.Workspace.WorkspaceException>(() => store.Add(Hello()));
        Assert.Throws<Autopilot.Core.Workspace.WorkspaceException>(() => store.Add(Hello("Bad Id")));
        Assert.Throws<Autopilot.Core.Workspace.WorkspaceException>(() => store.Add(Hello("late") with { At = "25:00" }));
        Assert.Throws<Autopilot.Core.Workspace.WorkspaceException>(() => store.Add(Hello("once") with { Repeat = "none" }));
        Assert.Throws<Autopilot.Core.Workspace.WorkspaceException>(() => store.Add(Hello("blank") with { Prompt = " " }));

        // The same id in another project is a different schedule.
        new PromptScheduleStore(new Ws(Path.Combine(_temp, "ws")), "other").Add(Hello());
        Assert.Single(store.List());
    }

    [Theory]
    [InlineData("daily", "08:30", "every day 08:30")]
    [InlineData("weekdays", "08:30", "weekdays 08:30")]
    [InlineData("mon", "08:00", "Mon 08:00")]
    [InlineData("wed,mon", "08:00", "Mon, Wed 08:00")]
    public void The_schedule_is_told_in_words(string repeat, string at, string expected) =>
        Assert.Equal(expected, (Hello() with { Repeat = ScheduleRepeats.Normalize(repeat), At = at }).When);

    [Fact]
    public void Remove_deletes_the_schedule_and_its_runs()
    {
        var store = Store();
        store.Add(Hello());
        var run = store.TryStartRun("hello", false, TimeSpan.FromHours(1));
        Assert.NotNull(run);

        Assert.True(store.Remove("hello"));
        Assert.False(store.Remove("hello"));
        Assert.Empty(store.List());
        Assert.Empty(store.Runs("hello"));
    }

    // ---------- one run ----------

    [Fact]
    public async Task A_run_asks_the_agent_in_the_repository_folder_with_the_prompt_unchanged()
    {
        var store = Store();
        store.Add(Hello());
        var agent = new FakeAgent((_, _) => Task.FromResult(Ok("Hello!")));

        await Runner(store, agent).RunAsync(store.Get("hello")!, false, default);

        var request = Assert.Single(agent.Requests);
        Assert.Equal(Repo, request.WorkingDirectory);
        Assert.Equal("Say hello in one line.", request.Prompt);
        Assert.Equal(["**"], request.WritablePaths);
        Assert.Equal(["Read", "Grep", "Glob", "Bash", "Write", "Edit", "Skill"], request.RoleConfig.AllowedTools);
        Assert.Contains("dotnet build", request.RoleConfig.AllowedCommands);
        Assert.StartsWith(RunsFolder, request.RunDirectory, StringComparison.Ordinal);
        Assert.DoesNotContain(Repo, request.RunDirectory, StringComparison.Ordinal);
    }

    private ScheduledPromptRunner CliRunner(PromptScheduleStore store, IAgentRunner agent) =>
        new(store, agent, Repo, RunsFolder, ["dotnet build"], buildFolder: Path.Combine(_temp, "build"), projectKey: "demo", workspaceRoot: Path.Combine(_temp, "ws"));

    private static bool BashAllowed(AgentRunRequest request, string command)
    {
        var role = request.RoleConfig;
        var policy = new Autopilot.Core.Policy.ToolPolicy(AgentRole.Implementer, Path.GetFullPath(request.WorkingDirectory), role.AllowedTools, ["**"], [], role.AllowedCommands, 100,
            Path.Combine(Path.GetTempPath(), "counter-" + Guid.NewGuid().ToString("N")));
        return Autopilot.Core.Policy.ToolPolicyEvaluator.Evaluate(
            new Autopilot.Core.Policy.ToolCall("Bash", System.Text.Json.JsonSerializer.SerializeToElement(new { command })), policy, 1).Allowed;
    }

    [Fact]
    public async Task A_scheduled_request_puts_the_build_folder_first_on_path_and_allows_task_list_of_its_own_project()
    {
        var store = Store();
        store.Add(Hello());
        var agent = new FakeAgent((_, _) => Task.FromResult(Ok("Hello!")));

        await CliRunner(store, agent).RunAsync(store.Get("hello")!, false, default);

        var request = Assert.Single(agent.Requests);
        Assert.Equal(Path.Combine(_temp, "build"), request.Environment!.PathPrefix);
        Assert.StartsWith(Path.Combine(_temp, "build"), request.Environment.AutopilotPath, StringComparison.Ordinal);
        Assert.Equal(Path.Combine(_temp, "ws"), request.Environment.WorkspaceRoot);
        Assert.Contains("autopilot task list --project demo", request.RoleConfig.AllowedCommands);
        Assert.True(BashAllowed(request, "autopilot task list --project demo"));
        Assert.True(BashAllowed(request, "autopilot task list --project demo --status open"));
        Assert.True(BashAllowed(request, "dotnet build"));
    }

    [Theory]
    [InlineData("autopilot task list")]
    [InlineData("autopilot task list --project other")]
    [InlineData("autopilot task list --project=other")]
    [InlineData("autopilot task list --project demo --project other")]
    [InlineData("autopilot task list --project demo --project=other")]
    [InlineData("autopilot task list --project demo; autopilot pool run")]
    [InlineData("autopilot task list --project demo > out.txt")]
    [InlineData("autopilot task list --project demo --workspace sub")]
    [InlineData("autopilot task list --project demo --workspace=sub")]
    [InlineData("autopilot pool run --project demo")]
    public async Task A_scheduled_run_cannot_use_another_project_or_chain_commands(string command)
    {
        var store = Store();
        store.Add(Hello());
        var agent = new FakeAgent((_, _) => Task.FromResult(Ok("Hello!")));

        await CliRunner(store, agent).RunAsync(store.Get("hello")!, false, default);

        Assert.False(BashAllowed(Assert.Single(agent.Requests), command));
    }

    [Theory]
    [InlineData("autopilot task list")]
    [InlineData("autopilot task show 5")]
    [InlineData("autopilot task comment 5 done")]
    [InlineData("autopilot task close-merged --dry-run")]
    [InlineData("autopilot list")]
    [InlineData("autopilot pool status")]
    [InlineData("autopilot runs --limit 5")]
    [InlineData("autopilot intake github")]
    [InlineData("autopilot stats")]
    public async Task The_full_list_is_allowed_with_the_own_project_fixed(string command)
    {
        var store = Store();
        store.Add(Hello());
        var agent = new FakeAgent((_, _) => Task.FromResult(Ok("Hello!")));

        await CliRunner(store, agent).RunAsync(store.Get("hello")!, false, default);

        var request = Assert.Single(agent.Requests);
        var parts = command.Split(' ');
        var prefix = string.Join(' ', parts.Take(command.StartsWith("autopilot task", StringComparison.Ordinal) || command.StartsWith("autopilot pool", StringComparison.Ordinal) || command.StartsWith("autopilot intake", StringComparison.Ordinal) ? 3 : 2));
        var rest = string.Join(' ', parts.Skip(prefix.Split(' ').Length));
        var withProject = $"{prefix} --project demo {rest}".Trim();
        Assert.True(BashAllowed(request, $"{prefix} --project demo" + (rest.Length == 0 ? "" : " " + rest)), withProject);
        Assert.False(BashAllowed(request, command + " --project other"));
        Assert.False(BashAllowed(request, command + " --project=other"));
        Assert.False(BashAllowed(request, command + " --project demo --project other"));
    }

    [Theory]
    [InlineData("autopilot pool run --project demo")]
    [InlineData("autopilot pool run")]
    [InlineData("autopilot task close 5 --project demo")]
    [InlineData("autopilot task close 5")]
    [InlineData("autopilot task list --project demo $(whoami)")]
    [InlineData("autopilot task list --project demo | cat")]
    [InlineData("autopilot task list --project demo && autopilot pool run --project demo")]
    [InlineData("autopilot stats --project demo \"x\"")]
    public async Task The_pool_run_and_task_close_and_shell_metacharacters_are_denied(string command)
    {
        var store = Store();
        store.Add(Hello());
        var agent = new FakeAgent((_, _) => Task.FromResult(Ok("Hello!")));

        await CliRunner(store, agent).RunAsync(store.Get("hello")!, false, default);

        Assert.False(BashAllowed(Assert.Single(agent.Requests), command));
    }

    [Fact]
    public async Task The_allowed_cli_lines_are_exactly_the_nine_commands_each_with_the_project()
    {
        var store = Store();
        store.Add(Hello());
        var agent = new FakeAgent((_, _) => Task.FromResult(Ok("Hello!")));

        await CliRunner(store, agent).RunAsync(store.Get("hello")!, false, default);

        var lines = Assert.Single(agent.Requests).RoleConfig.AllowedCommands.Where(c => c.StartsWith("autopilot", StringComparison.Ordinal)).ToList();
        Assert.Equal(
            [
                "autopilot task list --project demo", "autopilot task show --project demo", "autopilot task comment --project demo",
                "autopilot task close-merged --project demo", "autopilot list --project demo", "autopilot pool status --project demo",
                "autopilot runs --project demo", "autopilot intake github --project demo", "autopilot stats --project demo",
            ],
            lines);
    }

    [Fact]
    public void The_implementer_commands_hold_no_autopilot_command()
    {
        var implementer = new AutopilotConfig().Roles.Implementer;

        Assert.DoesNotContain(implementer.AllowedCommands, c => c.StartsWith("autopilot", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(ScheduledPromptRunner.BaseCommands, c => c.StartsWith("autopilot", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Without_a_build_folder_the_scheduled_request_has_no_autopilot_command_and_no_environment()
    {
        var store = Store();
        store.Add(Hello());
        var agent = new FakeAgent((_, _) => Task.FromResult(Ok("Hello!")));

        await Runner(store, agent).RunAsync(store.Get("hello")!, false, default);

        var request = Assert.Single(agent.Requests);
        Assert.Null(request.Environment);
        Assert.DoesNotContain(request.RoleConfig.AllowedCommands, c => c.StartsWith("autopilot", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_run_passes_the_picked_mcp_servers_and_the_extra_write_folders_to_the_agent()
    {
        File.WriteAllText(Path.Combine(Repo, ".mcp.json"),
            """{ "mcpServers": { "db": { "command": "dbtool", "args": ["--ro"] }, "other": { "command": "x" }, "web": { "type": "http", "url": "http://x" } } }""");
        var extra = Path.Combine(_temp, "reports");
        var store = Store();
        store.Add(Hello() with { McpServers = ["db", "web", "missing"], ExtraWriteFolders = [extra] });
        var agent = new FakeAgent((_, _) => Task.FromResult(Ok("Hello!")));

        await Runner(store, agent).RunAsync(store.Get("hello")!, false, default);

        var request = Assert.Single(agent.Requests);
        var server = Assert.Single(request.McpServers!);
        Assert.Equal("db", server.Key);
        Assert.Equal("dbtool", server.Value.Command);
        Assert.Equal(["--ro"], server.Value.Args);
        Assert.Contains("mcp__db", request.RoleConfig.AllowedTools);
        Assert.DoesNotContain("mcp__other", request.RoleConfig.AllowedTools);
        Assert.Equal([extra], request.ExtraFolders);
    }

    [Fact]
    public void The_policy_lets_the_file_tools_use_an_extra_folder_and_a_picked_mcp_server_only()
    {
        var worktree = Path.GetFullPath(Repo);
        var extra = Path.GetFullPath(Path.Combine(_temp, "reports"));
        var policy = new Autopilot.Core.Policy.ToolPolicy(AgentRole.Implementer, worktree, ["Read", "Write", "Bash", "mcp__db"], ["**"], [], [], 100,
            Path.Combine(_temp, "counter"), ExtraFolders: [extra]);

        bool Allowed(string tool, object input) =>
            Autopilot.Core.Policy.ToolPolicyEvaluator.Evaluate(new Autopilot.Core.Policy.ToolCall(tool, System.Text.Json.JsonSerializer.SerializeToElement(input)), policy, 1).Allowed;

        Assert.True(Allowed("Write", new { file_path = Path.Combine(extra, "daily", "a.md") }));
        Assert.True(Allowed("Read", new { file_path = Path.Combine(extra, "a.md") }));
        Assert.False(Allowed("Write", new { file_path = Path.Combine(_temp, "elsewhere", "a.md") }));
        Assert.False(Allowed("Write", new { file_path = extra + "-sibling" + Path.DirectorySeparatorChar + "a.md" }));
        Assert.False(Allowed("Write", new { file_path = Path.Combine(extra, "..", "a.md") }));
        Assert.False(Allowed("Bash", new { command = $"type {Path.Combine(extra, "a.md")}" }));
        Assert.True(Allowed("mcp__db__query", new { }));
        Assert.False(Allowed("mcp__other__query", new { }));
        Assert.False(Allowed("mcp__dbx__query", new { }));
    }

    [Fact]
    public async Task A_run_stores_state_summary_cost_and_log_and_prints_one_line()
    {
        var store = Store();
        store.Add(Hello());
        var agent = new FakeAgent((_, _) => Task.FromResult(Ok("Hello!\nSecond line.")));

        var outcome = await Runner(store, agent).RunAsync(store.Get("hello")!, scheduled: true, default);

        Assert.Equal("hello done in 1 min, $0.42: Hello!", outcome.Line);
        var run = Assert.Single(store.Runs("hello"));
        Assert.Equal(PromptRunStates.Done, run.State);
        Assert.Equal("Hello!\nSecond line.", run.Summary);
        Assert.Equal(0.42m, run.CostUsd);
        Assert.True(run.Scheduled);
        Assert.NotNull(run.FinishedAt);
        Assert.False(run.NeedsLook);
        Assert.True(File.Exists(run.LogPath));
        Assert.Contains("Hello!", File.ReadAllText(run.LogPath!), StringComparison.Ordinal);
        Assert.StartsWith(RunsFolder, run.LogPath, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_summary_keeps_the_first_2000_characters()
    {
        var store = Store();
        store.Add(Hello());
        var agent = new FakeAgent((_, _) => Task.FromResult(Ok(new string('x', 5000))));

        await Runner(store, agent).RunAsync(store.Get("hello")!, false, default);

        Assert.Equal(2000, store.Runs("hello")[0].Summary!.Length);
    }

    [Fact]
    public async Task A_failed_agent_run_is_a_failed_run_that_needs_a_look()
    {
        var store = Store();
        store.Add(Hello());
        var agent = new FakeAgent((_, _) => Task.FromResult(new AgentRunResult(false, string.Empty, null, 0, TokenUsage.Zero, TimeSpan.Zero, null, "Claude Code was not found.")));

        var outcome = await Runner(store, agent).RunAsync(store.Get("hello")!, false, default);

        Assert.False(outcome.Succeeded);
        Assert.StartsWith("hello failed in 1 min, no cost reported: Claude Code was not found.", outcome.Line, StringComparison.Ordinal);
        Assert.True(store.Runs("hello")[0].NeedsLook);
    }

    [Fact]
    public async Task A_run_past_the_time_limit_is_stopped_and_counts_as_failed()
    {
        var store = Store();
        store.Add(Hello());
        var agent = new FakeAgent(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Ok("never");
        });

        var outcome = await Runner(store, agent, _ => TimeSpan.FromMilliseconds(200)).RunAsync(store.Get("hello")!, true, default);

        var run = Assert.Single(store.Runs("hello"));
        Assert.Equal(PromptRunStates.Stopped, run.State);
        Assert.True(run.NeedsLook);
        Assert.False(outcome.Succeeded);
        Assert.Contains("time limit", run.Summary, StringComparison.Ordinal);
        Assert.NotNull(run.FinishedAt);
    }

    [Fact]
    public async Task A_runner_that_turns_the_time_limit_into_a_failed_result_still_gives_a_stopped_run_with_the_time_limit_message()
    {
        var store = Store();
        store.Add(Hello());
        var agent = new FakeAgent(async (_, ct) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
            }

            return new AgentRunResult(false, string.Empty, null, 0, TokenUsage.Zero, TimeSpan.Zero, null, "Claude Code did not finish and was stopped.");
        });

        var outcome = await Runner(store, agent, _ => TimeSpan.FromMilliseconds(200)).RunAsync(store.Get("hello")!, true, default);

        var run = Assert.Single(store.Runs("hello"));
        Assert.Equal(PromptRunStates.Stopped, run.State);
        Assert.Contains("time limit of 45 min", run.Summary, StringComparison.Ordinal);
        Assert.True(run.NeedsLook);
        Assert.False(outcome.Succeeded);
    }

    [Fact]
    public async Task A_failed_result_before_the_time_limit_stays_failed()
    {
        var store = Store();
        store.Add(Hello());
        var agent = new FakeAgent((_, _) => Task.FromResult(new AgentRunResult(false, string.Empty, null, 0, TokenUsage.Zero, TimeSpan.Zero, null, "Boom.")));

        await Runner(store, agent, _ => TimeSpan.FromMinutes(5)).RunAsync(store.Get("hello")!, true, default);

        Assert.Equal(PromptRunStates.Failed, store.Runs("hello")[0].State);
    }

    [Fact]
    public async Task A_second_run_while_one_runs_does_nothing_and_a_later_one_runs_again()
    {
        var store = Store();
        store.Add(Hello());
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var agent = new FakeAgent(async (_, _) =>
        {
            started.TrySetResult();
            await release.Task;
            return Ok("first");
        });
        var runner = Runner(store, agent);

        var first = runner.RunAsync(store.Get("hello")!, true, default);
        await started.Task;
        var second = await runner.RunAsync(store.Get("hello")!, true, default);

        Assert.True(second.AlreadyRunning);
        Assert.Equal("hello already running", second.Line);
        Assert.Single(agent.Requests);
        Assert.Equal(PromptRunStates.Running, Assert.Single(store.Runs("hello")).State);

        release.SetResult();
        Assert.True((await first).Succeeded);
        Assert.False((await runner.RunAsync(store.Get("hello")!, true, default)).AlreadyRunning);
        Assert.Equal(2, store.Runs("hello").Count);
    }

    [Fact]
    public async Task Runs_of_different_schedules_do_not_block_each_other()
    {
        var store = Store();
        store.Add(Hello("one"));
        store.Add(Hello("two"));
        Assert.NotNull(store.TryStartRun("one", false, TimeSpan.FromHours(1)));

        var agent = new FakeAgent((_, _) => Task.FromResult(Ok("fine")));
        Assert.True((await Runner(store, agent).RunAsync(store.Get("two")!, false, default)).Succeeded);
    }

    [Fact]
    public void A_running_row_far_past_its_time_limit_is_closed_as_failed_so_it_cannot_block_forever()
    {
        var clock = new MovableClock(new DateTimeOffset(2026, 11, 30, 3, 0, 0, TimeSpan.Zero));
        var store = Store(clock);
        store.Add(Hello());
        Assert.NotNull(store.TryStartRun("hello", true, TimeSpan.FromMinutes(55)));

        clock.Now = clock.Now.AddMinutes(30);
        Assert.Null(store.TryStartRun("hello", true, TimeSpan.FromMinutes(55)));

        clock.Now = clock.Now.AddMinutes(40);
        Assert.NotNull(store.TryStartRun("hello", true, TimeSpan.FromMinutes(55)));
        var runs = store.Runs("hello");
        Assert.Equal([PromptRunStates.Running, PromptRunStates.Failed], runs.Select(r => r.State));
    }

    // ---------- needs a look ----------

    [Theory]
    [InlineData("The job stopped at step 3.", true)]
    [InlineData("HALTED: no access", true)]
    [InlineData("Access was blocked by the proxy", true)]
    [InlineData("Работа остановлена", true)]
    [InlineData("Агент остановил выполнение", true)]
    [InlineData("Задача остановлен", true)]
    [InlineData("All good, nothing found.", false)]
    [InlineData("The bus stoppedness is fine", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void A_summary_that_says_it_stopped_is_recognised(string? text, bool stopped) =>
        Assert.Equal(stopped, PromptRunRules.IsStopped(text));

    [Fact]
    public void A_done_run_whose_text_says_it_stopped_needs_a_look_and_a_failed_one_always_does()
    {
        Assert.True(PromptRunRules.NeedsLook(PromptRunStates.Done, "Stopped: the database is down."));
        Assert.False(PromptRunRules.NeedsLook(PromptRunStates.Done, "Checked 12 items."));
        Assert.True(PromptRunRules.NeedsLook(PromptRunStates.Failed, "Checked 12 items."));
        Assert.True(PromptRunRules.NeedsLook(PromptRunStates.Stopped, null));
        Assert.False(PromptRunRules.NeedsLook(PromptRunStates.Running, "stopped"));
        Assert.Equal("It stopped here.", PromptRunRules.StoppedSummary("Fine so far.\nIt stopped here.\nLast."));
    }

    [Fact]
    public async Task A_done_run_with_a_stopped_summary_is_stored_done_and_needs_a_look()
    {
        var store = Store();
        store.Add(Hello());
        var agent = new FakeAgent((_, _) => Task.FromResult(Ok("Stopped: the log folder is missing.")));

        await Runner(store, agent).RunAsync(store.Get("hello")!, false, default);

        var run = store.Runs("hello")[0];
        Assert.Equal(PromptRunStates.Done, run.State);
        Assert.True(run.NeedsLook);
    }
}
