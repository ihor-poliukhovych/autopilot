using System.CommandLine;
using Autopilot.Cli.Commands;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Process;
using Autopilot.Core.Models;

namespace Autopilot.Cli.Tests;

/// <summary>The <c>--model</c> and <c>--effort</c> flags: which commands have them, parsing, rejection, and the unchanged <c>models</c> output.</summary>
public sealed class ModelFlagsTests
{
    private static async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error) { DoctorChecksTools = false };
        var exit = await CliApp.RunAsync(args, context);
        return (exit, output.ToString(), error.ToString());
    }

    private static (ModelFlags Flags, ParseResult Parse) Parse(params string[] args)
    {
        var flags = new ModelFlags();
        var command = new Command("x");
        flags.AddTo(command);
        return (flags, command.Parse(args));
    }

    [Fact]
    public void Valid_flags_are_read()
    {
        var (flags, parse) = Parse("--model", "opus", "--effort", "HIGH");
        Assert.Equal(new CliModelSelection("opus", "high"), flags.Read(parse));
    }

    [Fact]
    public void No_flags_gives_an_empty_selection()
    {
        var (flags, parse) = Parse();
        Assert.True(flags.Read(parse).IsEmpty);
    }

    [Fact]
    public void Invalid_model_is_a_usage_error_that_lists_the_valid_models()
    {
        var (flags, parse) = Parse("--model", "nope");
        var ex = Assert.Throws<UsageException>(() => flags.Read(parse));
        foreach (var id in KnownModels.Default.Ids)
        {
            Assert.Contains(id, ex.Message);
        }
    }

    [Fact]
    public void Invalid_effort_is_a_usage_error_that_lists_the_valid_levels()
    {
        var (flags, parse) = Parse("--effort", "max");
        var ex = Assert.Throws<UsageException>(() => flags.Read(parse));
        foreach (var level in EffortLevels.All)
        {
            Assert.Contains(level, ex.Message);
        }
    }

    [Theory]
    [InlineData("triage")]
    [InlineData("implement", "1")]
    [InlineData("run")]
    public async Task Agent_commands_reject_an_invalid_value_with_exit_2(params string[] command)
    {
        var (exit, _, err) = await RunAsync([.. command, "--model", "nope"]);
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains(KnownModels.Default.Ids[0], err);

        (exit, _, err) = await RunAsync([.. command, "--effort", "max"]);
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("low, medium, high", err);
    }

    [Theory]
    [InlineData("triage")]
    [InlineData("implement", "1")]
    [InlineData("run")]
    [InlineData("eval", "--help")]
    public async Task Agent_commands_list_the_flags_in_help(params string[] command)
    {
        var (_, output, _) = await RunAsync([.. command.Where(c => c != "--help"), "--help"]);
        Assert.Contains("--model", output);
        Assert.Contains("--effort", output);
    }

    [Theory]
    [InlineData("models", "show")]
    [InlineData("doctor")]
    [InlineData("task", "list")]
    [InlineData("kb", "list")]
    public async Task Commands_that_run_no_agent_do_not_accept_the_flags(params string[] command)
    {
        var (exit, _, err) = await RunAsync([.. command, "--model", "opus"]);
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("--model", err);
    }

    [Fact]
    public void Models_show_output_is_unchanged()
    {
        var roles = new[]
        {
            new ResolvedRole(ModelRole.Triage, "m1", SettingSource.Task, "low", SettingSource.Pool, []),
            new ResolvedRole(ModelRole.Implementer, "m2", SettingSource.Project, "high", SettingSource.Default, ["a problem"]),
        };

        var expected =
            $"{"triage",-12} model: m1 (task)  effort: low (pool){Environment.NewLine}" +
            $"{"implementer",-12} model: m2 (project)  effort: high (default){Environment.NewLine}" +
            "WARN  a problem";
        Assert.Equal(expected, ModelsCommand.Render(roles));
    }

    [Fact]
    public void Runner_options_carry_the_resolved_values_whatever_their_source()
    {
        var ids = KnownModels.Default.Ids;
        var config = new Autopilot.Core.Config.AutopilotConfig { Model = ids[1], Effort = "high" };

        var fromProject = ProjectServices.RunnerOptions(new CliContext(TextReader.Null, TextWriter.Null, TextWriter.Null), config);
        Assert.Equal(ids[1], fromProject.Model);
        Assert.Equal("high", fromProject.Effort);

        var fromDefault = ProjectServices.RunnerOptions(new CliContext(TextReader.Null, TextWriter.Null, TextWriter.Null), new Autopilot.Core.Config.AutopilotConfig());
        var expected = KnownModels.Default.DefaultFor(ModelRole.Implementer);
        Assert.Equal(expected.Model, fromDefault.Model);
        Assert.Equal(expected.Effort, fromDefault.Effort);

        var withFlags = new CliContext(TextReader.Null, TextWriter.Null, TextWriter.Null) { ModelSelection = new CliModelSelection(ids[0], "low") };
        var fromFlags = ProjectServices.RunnerOptions(withFlags, config);
        Assert.Equal(ids[0], fromFlags.Model);
        Assert.Equal("low", fromFlags.Effort);

        var wrapped = Assert.IsType<Autopilot.Core.Roles.ProjectSkillRunner>(ProjectServices.CreateRunner(withFlags, config, "repo", dataFolder: null));
        var runner = Assert.IsType<Autopilot.ClaudeCode.ClaudeCodeRunner>(wrapped.Inner);
        Assert.Equal(ids[0], runner.Options.Model);
        Assert.Equal("low", runner.Options.Effort);
    }

    [Fact]
    public async Task Implement_records_the_resolved_values_and_sources_in_the_run_record()
    {
        using var temp = new TempFolder();
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n" });
        Autopilot.Core.Config.ConfigLoader.Save(new Autopilot.Core.Config.AutopilotConfig
        {
            Commands = new Autopilot.Core.Config.CommandsConfig { Build = "echo ok", Test = "echo ok" },
            WritablePaths = ["**"],
        }, repo.Root);
        var workspacePath = temp.Combine("ws");
        var ids = KnownModels.Default.Ids;

        var implementerRequests = new List<AgentRunRequest>();
        var otherRequests = new List<AgentRunRequest>();
        var runner = new FakeAgentRunner((request, _) =>
        {
            (request.Role == AgentRole.Implementer ? implementerRequests : otherRequests).Add(request);
            return request.Role switch
            {
            AgentRole.Triage => FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Trivial.", acceptanceCriteria = new[] { "hello.txt exists" }, risk = "low" }),
            AgentRole.Implementer => WriteHello(request.WorkingDirectory),
            _ => FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() }),
            };
        });

        async Task<int> CliAsync(params string[] args)
        {
            var output = new StringWriter();
            var error = new StringWriter();
            var exit = await CliApp.RunAsync([.. args, "--workspace", workspacePath], new CliContext(TextReader.Null, output, error)
            {
                DoctorChecksTools = false,
                RunnerFactory = () => runner,
                FactsCollectorFactory = _ => new PassingFacts(),
                EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
                WorktreeRoot = repo.WorktreeRoot,
            });
            Assert.True(exit == 0, $"{string.Join(' ', args)} exited {exit}: {output}{error}");
            return exit;
        }

        try
        {
            Assert.Equal(0, await CliAsync("project", "add", "demo", "--repo", repo.Root));
            var projectFolder = temp.Combine("ws", "projects", "demo");
            ConfigLoader.Save(new AutopilotConfig
            {
                Commands = new CommandsConfig { Build = "echo ok", Test = "echo ok" },
                WritablePaths = ["**"],
            }, repo.Root, projectFolder);
            Assert.Equal(0, await CliAsync("task", "add", "Say hello", "--body", "Add hello.txt.", "--label", $"model:{ids[1]}", "--label", "effort:high", "--project", "demo"));
            Assert.Equal(0, await CliAsync("triage", "--project", "demo"));

            // The label decides: no flag.
            Assert.Equal(0, await CliAsync("implement", "1", "--project", "demo"));
            var store = new Autopilot.Core.Runs.RunStore(new Autopilot.Core.Workspace.Workspace(workspacePath), "demo");
            var byLabel = store.List("1").First();
            Assert.Equal(ids[1], byLabel.Model);
            Assert.Equal("task", byLabel.ModelSource);
            Assert.Equal("high", byLabel.Effort);
            Assert.Equal("task", byLabel.EffortSource);

            // The agent ran with the label's values, and only the implementer got a resolved value.
            Assert.All(implementerRequests, r => { Assert.Equal(ids[1], r.Model); Assert.Equal("high", r.Effort); });
            Assert.NotEmpty(implementerRequests);
            Assert.All(otherRequests, r => { Assert.Null(r.Model); Assert.Null(r.Effort); });
            implementerRequests.Clear();

            // A flag wins over the same labels on another task (a task branch can be implemented only once).
            Assert.Equal(0, await CliAsync("task", "add", "Say hello again", "--body", "Add hello.txt.", "--label", $"model:{ids[1]}", "--label", "effort:high", "--project", "demo"));
            Assert.Equal(0, await CliAsync("triage", "--project", "demo"));
            Assert.Equal(0, await CliAsync("implement", "2", "--project", "demo", "--model", ids[0], "--effort", "low"));
            var byFlag = store.List("2").First();
            Assert.Equal(ids[0], byFlag.Model);
            Assert.Equal("cli", byFlag.ModelSource);
            Assert.Equal("low", byFlag.Effort);
            Assert.Equal("cli", byFlag.EffortSource);
            Assert.NotEmpty(implementerRequests);
            Assert.All(implementerRequests, r => { Assert.Equal(ids[0], r.Model); Assert.Equal("low", r.Effort); });
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }

        static AgentRunResult WriteHello(string folder)
        {
            File.WriteAllText(Path.Combine(folder, "hello.txt"), "hello\n");
            return FakeAgentRunner.Answer(new { summary = "Added hello.txt.", testsThatProveIt = new[] { "none" }, doubts = Array.Empty<string>() });
        }
    }

    [Fact]
    public async Task Pool_run_accepts_the_flags_and_rejects_invalid_values()
    {
        var (_, output, _) = await RunAsync("pool", "run", "--help");
        Assert.Contains("--model", output);
        Assert.Contains("--effort", output);

        var (exit, _, err) = await RunAsync("pool", "run", "--model", "nope");
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains(KnownModels.Default.Ids[0], err);
    }

    private sealed class PassingFacts : Autopilot.Core.Facts.IGateFactsCollector
    {
        public Task<Autopilot.Core.Gate.GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new Autopilot.Core.Gate.GateInput([], new TestFacts(true, true, 1, 1, 0, string.Empty), evidence));
    }

    [Fact]
    public void Models_resolve_without_a_flag_never_reports_the_cli_source()
    {
        var roles = ModelResolver.ResolveAll(new Autopilot.Core.Config.AutopilotConfig(), ["model:opus"]);
        Assert.DoesNotContain("(cli)", ModelsCommand.Render(roles));
    }
}
