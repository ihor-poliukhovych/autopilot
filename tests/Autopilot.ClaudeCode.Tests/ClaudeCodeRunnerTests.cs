using Autopilot.Core.Config;

namespace Autopilot.ClaudeCode.Tests;

public class ClaudeEnvironmentTests
{
    [Fact]
    public void Only_the_allow_list_is_kept_and_anthropic_variables_are_always_removed()
    {
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["ANTHROPIC_API_KEY"] = "k",
            ["anthropic_auth_token"] = "t",
            ["ANTHROPIC_MODEL"] = "m",
            ["AUTOPILOT_ADO_PAT"] = "p",
            ["Path"] = "/usr/bin",
            ["DOTNET_ROOT"] = "/dotnet",
            ["MSBUILDDEBUGPATH"] = "/x",
            ["GITHUB_TOKEN"] = "secret",
            ["MY_TOOL_HOME"] = "/tool",
        };

        ClaudeEnvironment.Apply(env, ["MY_TOOL_HOME", "AUTOPILOT_ADO_PAT", "ANTHROPIC_MODEL"]);

        Assert.Equal(["DOTNET_ROOT", "MSBUILDDEBUGPATH", "MY_TOOL_HOME", "Path"], env.Keys.Order(StringComparer.Ordinal));
    }

    private const string FakeKey = "sk-test-not-a-real-key-123";

    [Fact]
    public void An_api_runner_puts_the_key_from_its_variable_on_the_claude_environment_only()
    {
        var parent = new Dictionary<string, string?> { ["MY_KEY"] = FakeKey };
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["ANTHROPIC_API_KEY"] = "other", ["Path"] = "p" };
        ClaudeEnvironment.Apply(env);

        var problem = ClaudeEnvironment.ApplyRunner(env, RunnerKinds.Api, "MY_KEY", name => parent.GetValueOrDefault(name));

        Assert.Null(problem);
        Assert.Equal(FakeKey, env["ANTHROPIC_API_KEY"]);

        // Gate, build and test commands use ChildEnvironment, which never lets ANTHROPIC_* through, also when it is named.
        var child = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["ANTHROPIC_API_KEY"] = FakeKey, ["MY_KEY"] = FakeKey, ["Path"] = "p" };
        Autopilot.Core.Process.ChildEnvironment.Apply(child, ["ANTHROPIC_API_KEY"]);
        Assert.Equal(["Path"], child.Keys);
    }

    [Fact]
    public void The_subscription_runner_adds_nothing_and_a_missing_key_is_a_problem_without_the_value()
    {
        var env = new Dictionary<string, string?>();

        Assert.Null(ClaudeEnvironment.ApplyRunner(env, RunnerKinds.Subscription, null, _ => FakeKey));
        Assert.Empty(env);

        var problem = ClaudeEnvironment.ApplyRunner(env, RunnerKinds.Api, "MY_KEY", _ => null);
        Assert.Contains("MY_KEY", problem);
        Assert.Empty(env);
    }

    [Fact]
    public void Bedrock_and_vertex_set_their_switch_and_copy_their_usual_variables()
    {
        var parent = new Dictionary<string, string?> { ["AWS_REGION"] = "eu-west-1", ["CLOUD_ML_REGION"] = "us-east5", ["GITHUB_TOKEN"] = "x" };
        var bedrock = new Dictionary<string, string?>();
        var vertex = new Dictionary<string, string?>();

        Assert.Null(ClaudeEnvironment.ApplyRunner(bedrock, RunnerKinds.Bedrock, null, name => parent.GetValueOrDefault(name)));
        Assert.Null(ClaudeEnvironment.ApplyRunner(vertex, RunnerKinds.Vertex, null, name => parent.GetValueOrDefault(name)));

        Assert.Equal("1", bedrock["CLAUDE_CODE_USE_BEDROCK"]);
        Assert.Equal("eu-west-1", bedrock["AWS_REGION"]);
        Assert.Equal("1", vertex["CLAUDE_CODE_USE_VERTEX"]);
        Assert.Equal("us-east5", vertex["CLOUD_ML_REGION"]);
        Assert.DoesNotContain("GITHUB_TOKEN", bedrock.Keys.Concat(vertex.Keys));
    }

    [Fact]
    public void Apply_works_on_process_start_info_environment()
    {
        var psi = new System.Diagnostics.ProcessStartInfo("x");
        psi.Environment["ANTHROPIC_API_KEY"] = "k";
        psi.Environment["SOME_SECRET"] = "s";
        psi.Environment["TEMP"] = "t";

        ClaudeEnvironment.Apply(psi.Environment);

        Assert.False(psi.Environment.ContainsKey("ANTHROPIC_API_KEY"));
        Assert.False(psi.Environment.ContainsKey("SOME_SECRET"));
        Assert.True(psi.Environment.ContainsKey("TEMP"));
    }
}

public class HookRanCheckTests : IDisposable
{
    private readonly string _dir = TestData.NewTempDirectory();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static Autopilot.Core.AgentRunResult Result(int turns) =>
        new(true, "done", null, turns, Autopilot.Core.TokenUsage.Zero, TimeSpan.FromSeconds(1), "m", null);

    [Fact]
    public void Several_turns_without_a_hook_log_fail_the_run()
    {
        var checkedResult = ClaudeCodeRunner.CheckHookRan(Result(3), ClaudeRunFiles.For(_dir));

        Assert.False(checkedResult.Succeeded);
        Assert.Contains("the policy hook did not run", checkedResult.Error);
        Assert.Equal(Autopilot.Core.AgentFailureKind.Policy, checkedResult.Kind);
    }

    [Fact]
    public void Failure_defaults_to_Other_and_can_carry_Timeout()
    {
        Assert.Equal(Autopilot.Core.AgentFailureKind.Other, ClaudeResultParser.Failure("x", TimeSpan.Zero).Kind);
        Assert.Equal(Autopilot.Core.AgentFailureKind.Timeout, ClaudeResultParser.Failure("x", TimeSpan.Zero, Autopilot.Core.AgentFailureKind.Timeout).Kind);
    }

    [Fact]
    public void Empty_hook_log_fails_the_run()
    {
        File.WriteAllText(Path.Combine(_dir, Autopilot.ClaudeCode.Hooks.PreToolUseHook.LogFileName), string.Empty);

        Assert.False(ClaudeCodeRunner.CheckHookRan(Result(2), ClaudeRunFiles.For(_dir)).Succeeded);
    }

    [Fact]
    public void Hook_log_with_entries_or_a_single_turn_keeps_the_result()
    {
        Assert.True(ClaudeCodeRunner.CheckHookRan(Result(1), ClaudeRunFiles.For(_dir)).Succeeded);

        File.WriteAllText(Path.Combine(_dir, Autopilot.ClaudeCode.Hooks.PreToolUseHook.LogFileName), "{\"tool\":\"Read\"}\n");
        Assert.True(ClaudeCodeRunner.CheckHookRan(Result(5), ClaudeRunFiles.For(_dir)).Succeeded);
    }
}

public class ClaudeCodeRunnerTests : IDisposable
{
    private readonly string _dir = TestData.NewTempDirectory();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Missing_executable_is_a_failed_result()
    {
        string wt = Directory.CreateDirectory(Path.Combine(_dir, "wt")).FullName;
        var runner = new ClaudeCodeRunner(TestData.Options() with { ClaudeExecutable = Path.Combine(_dir, "no-such-claude") });

        var result = await runner.RunAsync(TestData.Request(workingDirectory: wt, runDirectory: Path.Combine(_dir, "run")), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("not found", result.Error);
    }

    [Fact]
    public async Task Run_directory_inside_the_worktree_is_refused()
    {
        string wt = Directory.CreateDirectory(Path.Combine(_dir, "wt")).FullName;
        var runner = new ClaudeCodeRunner(TestData.Options());

        var result = await runner.RunAsync(TestData.Request(workingDirectory: wt, runDirectory: Path.Combine(wt, "run")), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("outside the working directory", result.Error);
        Assert.False(Directory.Exists(Path.Combine(wt, "run")));
    }

    [Fact]
    public async Task Missing_working_directory_is_refused()
    {
        var runner = new ClaudeCodeRunner(TestData.Options());
        var result = await runner.RunAsync(TestData.Request(workingDirectory: Path.Combine(_dir, "missing"), runDirectory: Path.Combine(_dir, "run")), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("does not exist", result.Error);
    }

    /// <summary>A config folder of this test, so no run touches the developer's real one.</summary>
    private string? MadeUpConfig(string name) => name == "CLAUDE_CONFIG_DIR" ? Path.Combine(_dir, "claude-config") : null;

    [Fact]
    public async Task An_api_run_without_its_key_variable_does_not_start_and_names_the_variable()
    {
        string wt = Directory.CreateDirectory(Path.Combine(_dir, "wt")).FullName;
        var started = false;
        var runner = new ClaudeCodeRunner(TestData.Options() with
        {
            ClaudeExecutable = Environment.ProcessPath!,
            GetEnvironmentVariable = MadeUpConfig,
            ConfigureProcess = _ => started = true,
        });

        var result = await runner.RunAsync(
            TestData.Request(workingDirectory: wt, runDirectory: Path.Combine(_dir, "run")) with { Runner = RunnerKinds.Api, ApiKeyVariable = "MY_KEY" },
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("MY_KEY", result.Error);
        Assert.False(started);
    }

    [Theory]
    [InlineData("2.1.294 (Claude Code)", true)]
    [InlineData("2.1.295 (Claude Code)", false)]
    [InlineData("2.1.332 (Claude Code)", false)]
    public async Task The_start_of_a_run_says_when_the_claude_version_does_not_block_a_failed_hook(string version, bool warns)
    {
        string wt = Directory.CreateDirectory(Path.Combine(_dir, "wt")).FullName;
        var lines = new List<string>();
        var runner = new ClaudeCodeRunner(TestData.Options() with
        {
            ClaudeExecutable = Environment.ProcessPath!,
            GetEnvironmentVariable = MadeUpConfig,
            ReadVersion = (_, _) => Task.FromResult<string?>(version),
            Log = lines.Add,
            ConfigureProcess = psi =>
            {
                psi.ArgumentList.Clear();
                psi.ArgumentList.Add("--version");
            },
        });

        await runner.RunAsync(TestData.Request(workingDirectory: wt, runDirectory: Path.Combine(_dir, "run")), CancellationToken.None);

        Assert.Equal(warns, lines.Any(l => l.Contains("does not block the tool call", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_version_check_that_throws_does_not_fail_the_run()
    {
        string wt = Directory.CreateDirectory(Path.Combine(_dir, "wt")).FullName;
        var runner = new ClaudeCodeRunner(TestData.Options() with
        {
            ClaudeExecutable = Environment.ProcessPath!,
            GetEnvironmentVariable = MadeUpConfig,
            ReadVersion = (_, _) => throw new InvalidDataException("not foreseen"),
            ConfigureProcess = psi =>
            {
                psi.ArgumentList.Clear();
                psi.ArgumentList.Add("--version");
            },
        });

        var exception = await Record.ExceptionAsync(() => runner.RunAsync(TestData.Request(workingDirectory: wt, runDirectory: Path.Combine(_dir, "run")), CancellationToken.None));

        Assert.Null(exception);
    }

    [Fact]
    public async Task An_api_run_gives_the_key_to_the_claude_process_only_and_writes_it_to_no_run_file()
    {
        const string key = "sk-test-not-a-real-key-123";
        string wt = Directory.CreateDirectory(Path.Combine(_dir, "wt")).FullName;
        string run = Path.Combine(_dir, "run");
        IDictionary<string, string?>? seen = null;
        var runner = new ClaudeCodeRunner(TestData.Options() with
        {
            ClaudeExecutable = Environment.ProcessPath!,
            GetEnvironmentVariable = name => name == "MY_KEY" ? key : MadeUpConfig(name),
            ConfigureProcess = psi =>
            {
                seen = new Dictionary<string, string?>(psi.Environment, StringComparer.OrdinalIgnoreCase);

                // Not Claude Code: the test host's own program, which fails at once on these arguments.
                psi.ArgumentList.Clear();
                psi.ArgumentList.Add("--version");
            },
        });

        var result = await runner.RunAsync(
            TestData.Request(workingDirectory: wt, runDirectory: run) with { Runner = RunnerKinds.Api, ApiKeyVariable = "MY_KEY" },
            CancellationToken.None);

        Assert.NotNull(seen);
        Assert.Equal(key, seen["ANTHROPIC_API_KEY"]);
        Assert.DoesNotContain("MY_KEY", seen.Keys);
        Assert.DoesNotContain(key, result.Error ?? string.Empty);
        foreach (var file in Directory.EnumerateFiles(run, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain(key, File.ReadAllText(file));
        }
    }

    [Fact]
    public async Task A_run_process_has_auto_memory_off_whatever_the_own_environment_says()
    {
        string wt = Directory.CreateDirectory(Path.Combine(_dir, "wt")).FullName;
        IDictionary<string, string?>? seen = null;
        var runner = new ClaudeCodeRunner(TestData.Options() with
        {
            ClaudeExecutable = Environment.ProcessPath!,
            GetEnvironmentVariable = MadeUpConfig,
            PassEnvironment = [ClaudeEnvironment.DisableAutoMemoryVariable],
            ConfigureProcess = psi =>
            {
                seen = new Dictionary<string, string?>(psi.Environment, StringComparer.OrdinalIgnoreCase);
                psi.ArgumentList.Clear();
                psi.ArgumentList.Add("--version");
            },
        });

        await runner.RunAsync(TestData.Request(workingDirectory: wt, runDirectory: Path.Combine(_dir, "run")), CancellationToken.None);

        Assert.NotNull(seen);
        Assert.Equal("1", seen["CLAUDE_CODE_DISABLE_AUTO_MEMORY"]);
    }

    [Fact]
    public async Task A_variable_named_on_the_request_reaches_that_run_only_and_ANTHROPIC_and_AUTOPILOT_names_never_do()
    {
        const string named = "AP_TEST_SCHEDULE_NAMED";
        const string other = "AP_TEST_SCHEDULE_OTHER";
        string wt = Directory.CreateDirectory(Path.Combine(_dir, "wt")).FullName;
        Environment.SetEnvironmentVariable(named, "v");
        Environment.SetEnvironmentVariable(other, "v");
        Environment.SetEnvironmentVariable("AUTOPILOT_AP_TEST", "v");
        try
        {
            var runs = new List<IDictionary<string, string?>>();
            var runner = new ClaudeCodeRunner(TestData.Options() with
            {
                ClaudeExecutable = Environment.ProcessPath!,
                GetEnvironmentVariable = MadeUpConfig,
                ConfigureProcess = psi =>
                {
                    runs.Add(new Dictionary<string, string?>(psi.Environment, StringComparer.OrdinalIgnoreCase));
                    psi.ArgumentList.Clear();
                    psi.ArgumentList.Add("--version");
                },
            });
            var request = TestData.Request(workingDirectory: wt, runDirectory: Path.Combine(_dir, "run"));

            await runner.RunAsync(request with { PassEnvironment = [named, "AUTOPILOT_AP_TEST"] }, CancellationToken.None);
            await runner.RunAsync(request, CancellationToken.None);

            Assert.Equal("v", runs[0][named]);
            Assert.False(runs[0].ContainsKey(other));
            Assert.False(runs[0].ContainsKey("AUTOPILOT_AP_TEST"));
            Assert.False(runs[1].ContainsKey(named));
        }
        finally
        {
            Environment.SetEnvironmentVariable(named, null);
            Environment.SetEnvironmentVariable(other, null);
            Environment.SetEnvironmentVariable("AUTOPILOT_AP_TEST", null);
        }
    }

    [Fact]
    public async Task A_servers_env_values_are_in_the_run_mcp_json_while_the_run_lasts_and_never_on_the_claude_environment()
    {
        const string secret = "Server=db;Password=not-a-real-one";
        string wt = Directory.CreateDirectory(Path.Combine(_dir, "wt")).FullName;
        string run = Path.Combine(_dir, "run");
        string? during = null;
        IDictionary<string, string?>? seen = null;
        var runner = new ClaudeCodeRunner(TestData.Options() with
        {
            ClaudeExecutable = Environment.ProcessPath!,
            GetEnvironmentVariable = name => name == "DB_CONN" ? secret : MadeUpConfig(name),
            ConfigureProcess = psi =>
            {
                seen = new Dictionary<string, string?>(psi.Environment, StringComparer.OrdinalIgnoreCase);
                during = File.ReadAllText(ClaudeRunFiles.For(run).McpConfigFile);
                psi.ArgumentList.Clear();
                psi.ArgumentList.Add("--version");
            },
        });
        var servers = new Dictionary<string, Autopilot.Core.McpServerSpec>
        {
            ["db"] = new("db-server", [], new Dictionary<string, string> { ["DB_MCP_CONNECTION_STRING"] = "${DB_CONN}" }),
        };

        await runner.RunAsync(TestData.Request(workingDirectory: wt, runDirectory: run) with { McpServers = servers }, CancellationToken.None);

        Assert.Contains(secret, during);
        Assert.False(File.Exists(ClaudeRunFiles.For(run).McpConfigFile));
        Assert.DoesNotContain("DB_MCP_CONNECTION_STRING", seen!.Keys);
        Assert.DoesNotContain("DB_CONN", seen.Keys);
        Assert.DoesNotContain(secret, seen.Values);
    }

    /// <summary>
    /// Real run against the installed Claude Code. Uses the subscription, so it only runs when
    /// AUTOPILOT_LIVE_CLAUDE=1. AUTOPILOT_LIVE_HOOK must be a command that allows every call.
    /// </summary>
    [Fact]
    public async Task Live_run_with_structured_output()
    {
        string? hook = Environment.GetEnvironmentVariable("AUTOPILOT_LIVE_HOOK");
        if (Environment.GetEnvironmentVariable("AUTOPILOT_LIVE_CLAUDE") != "1" || string.IsNullOrWhiteSpace(hook))
        {
            return;
        }

        string wt = Directory.CreateDirectory(Path.Combine(_dir, "wt")).FullName;
        File.WriteAllText(Path.Combine(wt, "hello.txt"), "hello-content");
        string run = Path.Combine(_dir, "run");
        var role = RoleConfig.TriageDefault with { Model = "haiku", AllowedTools = ["Read"] };
        var request = TestData.Request(
            role,
            schema: """{"type":"object","properties":{"content":{"type":"string"}},"required":["content"]}""",
            systemPrompt: "Answer briefly.",
            workingDirectory: wt,
            runDirectory: run) with { Prompt = "Read hello.txt with the Read tool and return its content." };

        var result = await new ClaudeCodeRunner(new ClaudeCodeRunnerOptions { HookCommand = hook, Timeout = TimeSpan.FromMinutes(3) })
            .RunAsync(request, CancellationToken.None);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("hello-content", result.StructuredOutput!.Value.GetProperty("content").GetString());
        Assert.True(File.Exists(Path.Combine(run, ClaudeRunFiles.StdoutFileName)));
        Assert.True(File.Exists(Path.Combine(run, ClaudeRunFiles.StderrFileName)));
    }
}
