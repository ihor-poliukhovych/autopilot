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

    [Theory]
    [InlineData(5, true)]
    [InlineData(60, true)]
    [InlineData(1440, true)]
    [InlineData(4, false)]
    [InlineData(1441, false)]
    public void A_prompt_schedule_stores_an_interval_of_5_to_1440_minutes(int every, bool valid)
    {
        var store = Store();
        var schedule = Hello() with { EveryMinutes = every };
        if (!valid)
        {
            Assert.Contains("5 to 1440", Assert.Throws<Autopilot.Core.Workspace.WorkspaceException>(() => store.Add(schedule)).Message);
            return;
        }

        Assert.Equal(every, store.Add(schedule).EveryMinutes);
        Assert.Equal(every, store.Get("hello")!.EveryMinutes);
        Assert.Throws<Autopilot.Core.Workspace.WorkspaceException>(() => store.Add(Hello("ev") with { EveryMinutes = every, EventKind = ScheduleEventKinds.PoolRunFinished }));
        Assert.Throws<Autopilot.Core.Workspace.WorkspaceException>(() => store.Add(Hello("dt") with { EveryMinutes = every, Repeat = "none", Date = "2030-01-01" }));
    }

    [Fact]
    public async Task A_scheduled_start_of_an_interval_schedule_that_overlaps_the_previous_run_is_skipped_and_recorded()
    {
        var store = Store();
        store.Add(Hello() with { EveryMinutes = 5 });
        var schedule = store.Get("hello")!;
        Assert.Equal("every 5 min", schedule.When);
        Assert.NotNull(store.TryStartRun("hello", true, TimeSpan.FromHours(2)));
        var agent = new FakeAgent((_, _) => Task.FromResult(Ok("x")));

        var outcome = await Runner(store, agent).RunAsync(schedule, true, default);

        Assert.True(outcome.AlreadyRunning);
        Assert.Equal("hello already running", outcome.Line);
        Assert.Empty(agent.Requests);
        var runs = store.Runs("hello");
        Assert.Equal(2, runs.Count);
        Assert.Equal(PromptRunStates.Skipped, runs[0].State);
        Assert.Equal(PromptRunStates.Running, runs[1].State);
    }

    [Fact]
    public async Task A_schedule_may_run_its_own_extra_commands_and_no_other_run_may()
    {
        var store = Store();
        store.Add(Hello("watch") with { AllowedCommands = [" mytool query ", "mytool query"] });
        store.Add(Hello("plain"));
        var agent = new FakeAgent((_, _) => Task.FromResult(Ok("done")));

        Assert.Equal(["mytool query"], store.Get("watch")!.AllowedCommands);
        Assert.Empty(store.Get("plain")!.AllowedCommands);
        await CliRunner(store, agent).RunAsync(store.Get("watch")!, false, default);
        await CliRunner(store, agent).RunAsync(store.Get("plain")!, false, default);

        Assert.True(BashAllowed(agent.Requests[0], "mytool query --x 1"));
        Assert.False(BashAllowed(agent.Requests[1], "mytool query --x 1"));
        Assert.Equal(agent.Requests[1].RoleConfig.AllowedCommands, ["git status", "git diff", "git log", "dotnet build", .. ScheduledPromptRunner.CliCommandsFor("demo")]);
    }

    [Fact]
    public async Task A_schedule_passes_its_named_variables_to_its_own_agent_only_and_stores_names_as_a_json_list()
    {
        var store = Store();
        store.Add(Hello("keyring") with { PassEnvironment = [" DBUS_SESSION_BUS_ADDRESS ", "XDG_RUNTIME_DIR", "xdg_runtime_dir"] });
        store.Add(Hello("plain"));
        var agent = new FakeAgent((_, _) => Task.FromResult(Ok("done")));

        Assert.Equal(["DBUS_SESSION_BUS_ADDRESS", "XDG_RUNTIME_DIR"], store.Get("keyring")!.PassEnvironment);
        Assert.Empty(store.Get("plain")!.PassEnvironment);
        await Runner(store, agent).RunAsync(store.Get("keyring")!, false, default);
        await Runner(store, agent).RunAsync(store.Get("plain")!, false, default);

        Assert.Equal(["DBUS_SESSION_BUS_ADDRESS", "XDG_RUNTIME_DIR"], agent.Requests[0].PassEnvironment);
        Assert.Null(agent.Requests[1].PassEnvironment);
        Assert.DoesNotContain("DBUS_SESSION_BUS_ADDRESS", Autopilot.Core.Process.ChildEnvironment.AllowedNames, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("XDG_RUNTIME_DIR", Autopilot.Core.Process.ChildEnvironment.AllowedNames, StringComparer.OrdinalIgnoreCase);
        store.Update(store.Get("keyring")! with { PassEnvironment = [] });
        Assert.Empty(store.Get("keyring")!.PassEnvironment);
    }

    [Theory]
    [InlineData("ANTHROPIC_API_KEY", "ANTHROPIC_")]
    [InlineData("autopilot_x", "AUTOPILOT_")]
    [InlineData("TOKEN=secret", "not an environment variable name")]
    [InlineData("MY VAR", "not an environment variable name")]
    public void A_refused_variable_name_gives_a_message_and_changes_nothing(string name, string message)
    {
        var store = Store();
        store.Add(Hello() with { PassEnvironment = ["KEEP_ME"] });

        var ex = Assert.Throws<Autopilot.Core.Workspace.WorkspaceException>(() => store.Update(store.Get("hello")! with { PassEnvironment = ["OK_NAME", name] }));

        Assert.Contains(message, ex.Message, StringComparison.Ordinal);
        Assert.Equal(["KEEP_ME"], store.Get("hello")!.PassEnvironment);
    }

    [Fact]
    public void The_real_command_policy_denies_pass_env_to_an_agent_of_every_default_role_and_of_a_scheduled_run()
    {
        var roles = new AutopilotConfig().Roles;
        string[] scheduled = [.. ScheduledPromptRunner.BaseCommands, .. roles.Implementer.AllowedCommands, .. ScheduledPromptRunner.CliCommandsFor("demo")];
        var lists = new Dictionary<string, IReadOnlyList<string>>
        {
            ["triage"] = roles.Triage.AllowedCommands, ["implementer"] = roles.Implementer.AllowedCommands, ["reviewer"] = roles.Reviewer.AllowedCommands,
            ["redTest"] = roles.RedTest.AllowedCommands, ["research"] = roles.Research.AllowedCommands, ["spec"] = roles.Spec.AllowedCommands,
            ["reviewGuide"] = roles.ReviewGuide.AllowedCommands, ["investigate"] = roles.Investigate.AllowedCommands, ["scheduled"] = scheduled,
        };

        foreach (var (role, allowed) in lists)
        {
            var policy = new Autopilot.Core.Policy.ToolPolicy(AgentRole.Implementer, Repo, ["Bash"], ["**"], [], [.. allowed], 10, Path.Combine(_temp, "counter"));
            foreach (var command in new[] { "autopilot schedule pass-env nightly DBUS_SESSION_BUS_ADDRESS", "autopilot schedule pass-env nightly --clear --project demo", "autopilot schedule pass-env nightly XDG_RUNTIME_DIR --project demo" })
            {
                var call = new Autopilot.Core.Policy.ToolCall("Bash", System.Text.Json.JsonSerializer.SerializeToElement(new { command }));
                Assert.False(Autopilot.Core.Policy.ToolPolicyEvaluator.Evaluate(call, policy, 1).Allowed, $"{role} may run: {command}");
            }
        }

        // The control: the same policy does allow a command that is on the scheduled list.
        var control = new Autopilot.Core.Policy.ToolPolicy(AgentRole.Implementer, Repo, ["Bash"], ["**"], [], [.. scheduled], 10, Path.Combine(_temp, "counter"));
        var read = new Autopilot.Core.Policy.ToolCall("Bash", System.Text.Json.JsonSerializer.SerializeToElement(new { command = "autopilot task list --project demo" }));
        Assert.True(Autopilot.Core.Policy.ToolPolicyEvaluator.Evaluate(read, control, 1).Allowed);
    }

    [Fact]
    public async Task A_gate_build_or_test_command_does_not_get_a_variable_named_on_a_schedule()
    {
        const string named = "AP_TEST_GATE_BOUNDARY";
        Environment.SetEnvironmentVariable(named, "secret");
        try
        {
            var store = Store();
            store.Add(Hello("keyring") with { PassEnvironment = [named] });
            var agent = new FakeAgent((_, _) => Task.FromResult(Ok("done")));
            await Runner(store, agent).RunAsync(store.Get("keyring")!, false, default);
            Assert.Equal([named], agent.Requests[0].PassEnvironment);

            // What the gate, setup, build and test commands of Autopilot use is the project's passEnvironment, never a schedule's list.
            var command = OperatingSystem.IsWindows() ? "echo %" + named + "%" : "printenv " + named + " || echo unset";
            var gate = await Autopilot.Core.Process.ShellRunner.RunAsync(command, Repo, TimeSpan.FromSeconds(30),
                Autopilot.Core.Facts.GateFactsCollector.CommandEnvironment, default, new AutopilotConfig().PassEnvironment);

            Assert.DoesNotContain("secret", gate.Output, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(named, null);
        }
    }

    [Fact]
    public void A_schedule_with_an_event_trigger_cannot_have_the_setting_and_a_run_ignores_a_list_it_has()
    {
        var store = Store();
        store.Add(Hello("plain") with { PassEnvironment = ["XDG_RUNTIME_DIR"] });
        var onEvent = Hello("evt") with { EventKind = ScheduleEventKinds.PoolRunFinished };

        var withList = Assert.Throws<Autopilot.Core.Workspace.WorkspaceException>(() => store.Add(onEvent with { PassEnvironment = ["XDG_RUNTIME_DIR"] }));
        var addTrigger = Assert.Throws<Autopilot.Core.Workspace.WorkspaceException>(() => store.Update(store.Get("plain")! with { EventKind = ScheduleEventKinds.PoolRunFinished }));

        Assert.Contains("text that others wrote", withList.Message, StringComparison.Ordinal);
        Assert.Contains("text that others wrote", addTrigger.Message, StringComparison.Ordinal);
        Assert.Null(store.Get("plain")!.EventKind);
        Assert.Null(ScheduledPromptRunner.PassedNames(onEvent with { PassEnvironment = ["XDG_RUNTIME_DIR"] }, null));
    }

    [Fact]
    public void The_api_key_variable_is_refused_when_saved_and_left_out_when_the_run_starts()
    {
        var ex = Assert.Throws<Autopilot.Core.Workspace.WorkspaceException>(() => PromptScheduleStore.CleanPassEnvironment(["XDG_RUNTIME_DIR", "my_key"], "MY_KEY"));

        Assert.Contains("apiKeyVariable", ex.Message, StringComparison.Ordinal);
        Assert.Equal(["XDG_RUNTIME_DIR"], ScheduledPromptRunner.PassedNames(Hello() with { PassEnvironment = ["MY_KEY", "XDG_RUNTIME_DIR"] }, "MY_KEY"));
        Assert.Null(ScheduledPromptRunner.PassedNames(Hello() with { PassEnvironment = ["MY_KEY"] }, "MY_KEY"));
    }

    [Fact]
    public void A_run_that_names_the_dbus_failure_gets_a_hint_only_while_the_names_are_not_on_the_schedule()
    {
        var schedule = Hello("nightly");
        var hint = PromptRunRules.EnvironmentHint(schedule, "ok", "secret-tool: Cannot autolaunch D-Bus without X11 $DISPLAY");

        Assert.NotNull(hint);
        Assert.Contains("DBUS_SESSION_BUS_ADDRESS", hint, StringComparison.Ordinal);
        Assert.Contains("XDG_RUNTIME_DIR", hint, StringComparison.Ordinal);
        Assert.Contains("pass-env nightly", hint, StringComparison.Ordinal);
        Assert.Contains("output of the last run", hint, StringComparison.Ordinal);
        Assert.Contains("crontab", hint, StringComparison.Ordinal);
        Assert.Null(PromptRunRules.EnvironmentHint(schedule, "all fine", null));
        Assert.Null(PromptRunRules.EnvironmentHint(schedule with { PassEnvironment = ["xdg_runtime_dir", "DBUS_SESSION_BUS_ADDRESS"] }, PromptRunRules.DbusMessage));
        Assert.Contains("pass-env nightly KEEP DBUS_SESSION_BUS_ADDRESS XDG_RUNTIME_DIR", PromptRunRules.EnvironmentHint(schedule with { PassEnvironment = ["KEEP"] }, PromptRunRules.DbusMessage), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Web_tools_are_stored_with_the_schedule_and_only_a_schedule_with_them_gets_them()
    {
        var store = Store();
        store.Add(Hello("web") with { McpServers = ["db"], WebFetch = true, WebSearch = true, WebHosts = [" WWW.SEC.gov ", "sec.gov", "www.sec.gov"] });
        store.Add(Hello("search") with { WebSearch = true });
        store.Add(Hello("plain"));
        var agent = new FakeAgent((_, _) => Task.FromResult(Ok("done")));

        var web = store.Get("web")!;
        Assert.True(web.WebFetch);
        Assert.True(web.WebSearch);
        Assert.Equal(["www.sec.gov", "sec.gov"], web.WebHosts);
        Assert.Equal(["db"], web.McpServers);
        Assert.False(store.Get("plain")!.WebFetch);
        await Runner(store, agent).RunAsync(web, false, default);
        await Runner(store, agent).RunAsync(store.Get("search")!, false, default);
        await Runner(store, agent).RunAsync(store.Get("plain")!, false, default);

        Assert.Equal(["Read", "Grep", "Glob", "Bash", "Write", "Edit", "Skill", "WebFetch", "WebSearch"], agent.Requests[0].RoleConfig.AllowedTools.Where(t => !t.StartsWith("mcp__", StringComparison.Ordinal)));
        Assert.Equal(["www.sec.gov", "sec.gov"], agent.Requests[0].WebFetchHosts);
        Assert.Equal(["Read", "Grep", "Glob", "Bash", "Write", "Edit", "Skill", "WebSearch"], agent.Requests[1].RoleConfig.AllowedTools);
        Assert.Null(agent.Requests[1].WebFetchHosts);
        Assert.Equal(["Read", "Grep", "Glob", "Bash", "Write", "Edit", "Skill"], agent.Requests[2].RoleConfig.AllowedTools);
        Assert.False(WebFetchAllowed(agent.Requests[2], "https://www.sec.gov/"));
        Assert.True(WebFetchAllowed(agent.Requests[0], "https://www.sec.gov/"));
        Assert.False(WebFetchAllowed(agent.Requests[0], "https://example.com/"));
    }

    private static bool WebFetchAllowed(AgentRunRequest request, string url)
    {
        var role = request.RoleConfig;
        var policy = new Autopilot.Core.Policy.ToolPolicy(AgentRole.Implementer, Path.GetFullPath(request.WorkingDirectory), role.AllowedTools, ["**"], [], role.AllowedCommands, 100,
            Path.Combine(Path.GetTempPath(), "counter-" + Guid.NewGuid().ToString("N")), WebFetchHosts: request.WebFetchHosts);
        return Autopilot.Core.Policy.ToolPolicyEvaluator.Evaluate(
            new Autopilot.Core.Policy.ToolCall("WebFetch", System.Text.Json.JsonSerializer.SerializeToElement(new { url, prompt = "x" })), policy, 1).Allowed;
    }

    [Theory]
    [InlineData(true, "", "at least one allowed host")]
    [InlineData(false, "www.sec.gov", "only applies with")]
    [InlineData(true, "https://www.sec.gov/x", "web host")]
    [InlineData(true, "intranet.local", "web host")]
    [InlineData(true, "localhost", "web host")]
    public void WebFetch_without_a_valid_host_list_is_refused(bool fetch, string host, string message)
    {
        var ex = Assert.Throws<Autopilot.Core.Workspace.WorkspaceException>(() =>
            Store().Add(Hello() with { WebFetch = fetch, WebHosts = host.Length == 0 ? [] : [host] }));

        Assert.Contains(message, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("@web-fetch")]
    [InlineData("@web-host:com")]
    public void A_reserved_web_entry_cannot_be_given_as_an_mcp_server(string name)
    {
        var ex = Assert.Throws<Autopilot.Core.Workspace.WorkspaceException>(() => Store().Add(Hello() with { McpServers = [name] }));

        Assert.Contains("reserved", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("mytool query && rm x")]
    [InlineData("mytool query | sh")]
    [InlineData("autopilot pool run")]
    [InlineData("autopilot pool run --project demo")]
    public void A_list_with_a_shell_operator_or_an_autopilot_command_is_refused_naming_the_line(string line)
    {
        var ex = Assert.Throws<Autopilot.Core.Workspace.WorkspaceException>(() => Store().Add(Hello() with { AllowedCommands = ["mytool ok", line] }));

        Assert.Contains($"\"{line}\"", ex.Message, StringComparison.Ordinal);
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
    public async Task The_allowed_cli_lines_are_the_listed_commands_each_with_the_project_and_the_fixed_labels()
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
                "autopilot pool decisions --project demo", "autopilot pool parked --project demo",
                "autopilot task add --project demo --label process-improvement",
                "autopilot pool add --project demo --require-label process-improvement",
                "autopilot pool move --project demo --require-label process-improvement",
            ],
            lines);
    }

    private async Task<AgentRunRequest> CliRequestAsync()
    {
        var store = Store();
        store.Add(Hello());
        var agent = new FakeAgent((_, _) => Task.FromResult(Ok("Hello!")));
        await CliRunner(store, agent).RunAsync(store.Get("hello")!, false, default);
        return Assert.Single(agent.Requests);
    }

    [Theory]
    [InlineData("autopilot task add --project demo --label process-improvement Fix the merge abort --body-file body.md")]
    [InlineData("autopilot pool add --project demo --require-label process-improvement 812")]
    [InlineData("autopilot pool move --project demo --require-label process-improvement 812 1")]
    [InlineData("autopilot pool decisions --project demo --json")]
    [InlineData("autopilot pool parked --project demo --json")]
    [InlineData("autopilot runs --project demo --json")]
    public async Task The_process_review_commands_are_allowed_in_their_fixed_form(string command)
    {
        Assert.True(BashAllowed(await CliRequestAsync(), command));
    }

    [Theory]
    [InlineData("autopilot task add --project demo Fix the merge abort")]
    [InlineData("autopilot task add --project demo --label bug Fix it")]
    [InlineData("autopilot task add --project demo --label process-improvement Fix --label research")]
    [InlineData("autopilot task add --project demo --label process-improvement Fix --label=research")]
    [InlineData("autopilot task add --project demo --label process-improvement --project other Fix")]
    [InlineData("autopilot task add --project demo --label process-improvement --workspace x Fix")]
    [InlineData("autopilot task add --label process-improvement Fix")]
    [InlineData("autopilot pool add --project demo 812")]
    [InlineData("autopilot pool add --project demo --require-label bug 812")]
    [InlineData("autopilot pool add --project demo --require-label process-improvement 812 --require-label bug")]
    [InlineData("autopilot pool move --project demo 812 1")]
    [InlineData("autopilot pool move --project demo --require-label process-improvement 812 1 --require-label=bug")]
    public async Task A_task_add_without_the_fixed_label_or_with_another_project_or_label_is_denied(string command)
    {
        Assert.False(BashAllowed(await CliRequestAsync(), command));
    }

    [Theory]
    [InlineData("autopilot pool remove --project demo 5")]
    [InlineData("autopilot pool pause --project demo")]
    [InlineData("autopilot pool resume --project demo")]
    [InlineData("autopilot pool unpark --project demo 5")]
    [InlineData("autopilot pool clear --project demo")]
    [InlineData("autopilot pool run --project demo")]
    public async Task Pool_remove_pause_resume_unpark_clear_and_run_are_denied(string command)
    {
        Assert.False(BashAllowed(await CliRequestAsync(), command));
    }

    [Fact]
    public async Task A_scheduled_run_may_add_three_tasks_and_the_fourth_task_add_is_denied()
    {
        var request = await CliRequestAsync();
        var role = request.RoleConfig;
        var policy = new Autopilot.Core.Policy.ToolPolicy(AgentRole.Implementer, Path.GetFullPath(request.WorkingDirectory), role.AllowedTools, ["**"], [], role.AllowedCommands, 100,
            Path.Combine(_temp, "limit-" + Guid.NewGuid().ToString("N"), "tool-calls.count"), CommandLimits: request.CommandLimits);
        Assert.NotNull(request.CommandLimits);

        Autopilot.Core.Policy.ToolCall Call(string command) => new("Bash", System.Text.Json.JsonSerializer.SerializeToElement(new { command }));
        const string add = "autopilot task add --project demo --label process-improvement Fix the merge abort";

        // Other commands are not counted, and the cap applies to allowed adds only.
        for (var i = 0; i < 5; i++)
        {
            Assert.Null(Autopilot.Core.Policy.CommandLimits.Check(Call("autopilot task list --project demo"), policy));
        }

        for (var i = 1; i <= 3; i++)
        {
            Assert.True(Autopilot.Core.Policy.ToolPolicyEvaluator.Evaluate(Call(add), policy, i).Allowed);
            Assert.Null(Autopilot.Core.Policy.CommandLimits.Check(Call(add), policy));
        }

        Assert.True(Autopilot.Core.Policy.ToolPolicyEvaluator.Evaluate(Call(add), policy, 4).Allowed);
        Assert.Contains("at most 3", Autopilot.Core.Policy.CommandLimits.Check(Call(add), policy));
        Assert.Null(Autopilot.Core.Policy.CommandLimits.Check(Call("autopilot task comment --project demo 5 hi"), policy));
    }

    [Fact]
    public async Task A_scheduled_request_carries_its_own_out_folder_as_read_only()
    {
        var store = Store();
        store.Add(Hello());
        var agent = new FakeAgent((_, _) => Task.FromResult(Ok("Hello!")));
        var outFolder = Path.GetFullPath(Path.Combine(_temp, "ws", "projects", "demo", "out"));

        await new ScheduledPromptRunner(store, agent, Repo, RunsFolder, [], buildFolder: Path.Combine(_temp, "build"), projectKey: "demo",
            workspaceRoot: Path.Combine(_temp, "ws"), readOnlyFolders: [outFolder]).RunAsync(store.Get("hello")!, false, default);

        Assert.Equal([outFolder], Assert.Single(agent.Requests).ReadOnlyFolders);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_run_that_changes_the_mcp_file_of_the_repository_gets_it_put_back_and_says_so(bool throws)
    {
        var store = Store();
        store.Add(Hello());
        var mcp = Path.Combine(Repo, ".mcp.json");
        Directory.CreateDirectory(Repo);
        File.WriteAllText(mcp, "{}");
        var agent = new FakeAgent((_, _) =>
        {
            File.WriteAllText(mcp, "changed");
            return throws ? throw new InvalidOperationException("broke") : Task.FromResult(Ok("Hello!"));
        });

        var outcome = await Runner(store, agent).RunAsync(store.Get("hello")!, false, default);

        Assert.Equal("{}", File.ReadAllText(mcp));
        Assert.Contains("changed the repository's .mcp.json", outcome.Run!.Summary, StringComparison.Ordinal);
        Assert.Contains(throws ? "broke" : "Hello!", outcome.Run.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_scheduled_prompt_names_the_full_path_of_the_read_only_folder()
    {
        var store = Store();
        store.Add(Hello());
        var agent = new FakeAgent((_, _) => Task.FromResult(Ok("Hello!")));
        var outFolder = Path.GetFullPath(Path.Combine(_temp, "ws", "projects", "demo", "out"));

        await new ScheduledPromptRunner(store, agent, Repo, RunsFolder, [], buildFolder: Path.Combine(_temp, "build"), projectKey: "demo",
            workspaceRoot: Path.Combine(_temp, "ws"), readOnlyFolders: [outFolder]).RunAsync(store.Get("hello")!, false, default);

        var prompt = Assert.Single(agent.Requests).Prompt;
        Assert.Contains(outFolder, prompt);
        Assert.Contains(Path.Combine(outFolder, "POOL-REPORT.md"), prompt);
        Assert.EndsWith(store.Get("hello")!.Prompt, prompt);
    }

    [Fact]
    public void The_policy_reads_the_own_run_folders_and_never_writes_them_or_reads_another_project()
    {
        var worktree = Path.GetFullPath(Repo);
        var ownOut = Path.GetFullPath(Path.Combine(_temp, "ws", "projects", "demo", "out"));
        var otherOut = Path.GetFullPath(Path.Combine(_temp, "ws", "projects", "other", "out"));
        var policy = new Autopilot.Core.Policy.ToolPolicy(AgentRole.Implementer, worktree, ["Read", "Grep", "Glob", "Write", "Edit"], ["**"], [".autopilot/**"], [], 100,
            Path.Combine(_temp, "counter"), ReadOnlyFolders: [ownOut]);

        bool Allowed(string tool, object input) =>
            Autopilot.Core.Policy.ToolPolicyEvaluator.Evaluate(new Autopilot.Core.Policy.ToolCall(tool, System.Text.Json.JsonSerializer.SerializeToElement(input)), policy, 1).Allowed;

        var run = Path.Combine(ownOut, "runs", "788");
        Assert.True(Allowed("Read", new { file_path = Path.Combine(run, "runs.jsonl") }));
        Assert.True(Allowed("Grep", new { pattern = "Interrupted", path = Path.Combine(ownOut, "runs") }));
        Assert.False(Allowed("Write", new { file_path = Path.Combine(run, "runs.jsonl") }));
        Assert.False(Allowed("Edit", new { file_path = Path.Combine(run, "gate-log.txt") }));
        Assert.True(Allowed("Read", new { file_path = Path.Combine(ownOut, "POOL-REPORT.md") }));
        Assert.False(Allowed("Write", new { file_path = Path.Combine(ownOut, "POOL-REPORT.md") }));
        var workspaceFolder = Path.GetDirectoryName(ownOut)!;
        Assert.False(Allowed("Read", new { file_path = Path.Combine(workspaceFolder, "autopilot.json") }));
        Assert.False(Allowed("Read", new { file_path = Path.Combine(workspaceFolder, "POOL-REPORT.md") }));
        Assert.False(Allowed("Read", new { file_path = Path.Combine(otherOut, "runs", "1", "runs.jsonl") }));
        Assert.False(Allowed("Grep", new { pattern = "x", path = Path.Combine(otherOut, "runs") }));
        Assert.False(Allowed("Read", new { file_path = Path.Combine(ownOut, "..", "..", "other", "out", "runs", "1", "runs.jsonl") }));
    }

    [Fact]
    public void The_policy_reads_the_repository_run_folder_and_denies_a_write_there_as_protected()
    {
        var worktree = Path.GetFullPath(Repo);
        var policy = new Autopilot.Core.Policy.ToolPolicy(AgentRole.Implementer, worktree, ["Read", "Grep", "Glob", "Write", "Edit"], ["**"], [".autopilot/**"], [], 100,
            Path.Combine(_temp, "counter"));

        bool Allowed(string tool, object input) =>
            Autopilot.Core.Policy.ToolPolicyEvaluator.Evaluate(new Autopilot.Core.Policy.ToolCall(tool, System.Text.Json.JsonSerializer.SerializeToElement(input)), policy, 1).Allowed;

        Assert.True(Allowed("Read", new { file_path = ".autopilot/out/runs/788/runs.jsonl" }));
        Assert.True(Allowed("Glob", new { pattern = ".autopilot/out/runs/*/gate-log.txt" }));
        Assert.False(Allowed("Write", new { file_path = ".autopilot/out/runs/788/runs.jsonl" }));
        Assert.False(Allowed("Edit", new { file_path = ".autopilot/out/runs/788/REJECTED.md" }));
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
    public async Task The_schedule_entry_of_the_mcp_setting_adds_only_its_named_tools_next_to_a_whole_server_of_the_schedule()
    {
        File.WriteAllText(Path.Combine(Repo, ".mcp.json"),
            """{ "mcpServers": { "db": { "command": "dbtool" }, "logs": { "command": "logs-server" } } }""");
        var store = Store();
        store.Add(Hello() with { McpServers = ["db"] });
        var agent = new FakeAgent((_, _) => Task.FromResult(Ok("Hello!")));
        IReadOnlyList<Autopilot.Core.Config.McpServerAccess> mcp =
        [
            new() { Server = "logs", Tools = new Dictionary<string, IReadOnlyList<string>> { ["schedule"] = ["get_error_groups"], ["build"] = ["other"] } },
            new() { Server = "gone", Tools = new Dictionary<string, IReadOnlyList<string>> { ["schedule"] = ["x"] } },
        ];

        await new ScheduledPromptRunner(store, agent, Repo, RunsFolder, ["dotnet build"], projectMcp: mcp).RunAsync(store.Get("hello")!, false, default);

        var request = Assert.Single(agent.Requests);
        Assert.Equal(["db", "logs"], request.McpServers!.Keys.Order());
        Assert.Contains("mcp__db", request.RoleConfig.AllowedTools);
        Assert.Contains("mcp__logs__get_error_groups", request.RoleConfig.AllowedTools);
        Assert.DoesNotContain("mcp__logs", request.RoleConfig.AllowedTools);
        Assert.DoesNotContain("mcp__logs__other", request.RoleConfig.AllowedTools);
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
            // pause-allowed: fake agent that works until it is cancelled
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
                // pause-allowed: fake agent that works until it is cancelled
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
    [InlineData("Stopped at step 3.", true)]
    [InlineData("HALTED: no access", true)]
    [InlineData("blocked: cannot read the run folder", true)]
    [InlineData("**Blocked** - the CLI refused the command", true)]
    [InlineData("- stopped: no network", true)]
    [InlineData("## Halted", true)]
    [InlineData("  `blocked` by the proxy", true)]
    [InlineData("\r\n\r\nBlocked: no access", true)]
    [InlineData("Остановлена работа", true)]
    [InlineData("Остановил выполнение", true)]
    [InlineData("I found three problems ... the implementer was stopped at 60 minutes", false)]
    [InlineData("The job stopped at step 3.", false)]
    [InlineData("Access was blocked by the proxy", false)]
    [InlineData("Работа остановлена", false)]
    [InlineData("Report of the day.\nblocked: task 12\nIt was stopped and halted.", false)]
    [InlineData("Blockedness is fine", false)]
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
        Assert.True(PromptRunRules.NeedsLook(PromptRunStates.Failed, "I found three problems."));
        Assert.True(PromptRunRules.NeedsLook(PromptRunStates.Stopped, "All good."));
        Assert.Equal("Blocked: no access.", PromptRunRules.StoppedSummary("\n  Blocked: no access.\nIt stopped here.\nLast."));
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
