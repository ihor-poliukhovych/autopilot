using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Microsoft.Extensions.Time.Testing;

namespace Autopilot.Core.Tests.Pipeline;

/// <summary>The goal check (D-070): Autopilot runs the stored command, only its exit code counts, and the caps end the loop.</summary>
public sealed class GoalCheckStepTests
{
    private const string Check = "dotnet test tests/Goal.Tests";

    private static readonly AutopilotConfig Config = new()
    {
        Commands = new CommandsConfig { Build = "fake build", Test = "fake test" },
        WritablePaths = ["src/**", "tests/**"],
    };

    private sealed class FixedGoal(GoalCheck? goal) : IGoalCheckSource
    {
        public GoalCheck? Get(string taskId) => goal;
    }

    private static GoalCheck Goal(string command = Check, int rounds = 3, int minutes = 30, decimal spend = 5m) =>
        new(command, rounds, minutes, spend, "tester", DateTimeOffset.UnixEpoch);

    /// <summary>The check command answers from <paramref name="passes"/> (the number of the check, from 1); it may also move the clock.</summary>
    private sealed class Script(Func<int, bool> passes, Action? onCheck = null)
    {
        public int Checks { get; private set; }

        public List<string> Commands { get; } = [];

        public Task<SliceCommandResult> RunAsync(string command, string worktree, CancellationToken ct)
        {
            Commands.Add(command);
            if (command != Check)
            {
                return Task.FromResult(new SliceCommandResult(true, "ok"));
            }

            Checks++;
            onCheck?.Invoke();
            var ok = passes(Checks);
            return Task.FromResult(new SliceCommandResult(ok, ok ? "all green" : $"check {Checks} failed"));
        }
    }

    private sealed record Setup(GreenTestStepTests.Repo Repo, AutopilotPipeline Pipeline, Script Script, List<string> Prompts, AgentRunStore Store);

    private static async Task<Setup> CreateAsync(GoalCheck? goal, Script script, bool fixChangesFiles = true, decimal? runCost = null, TimeProvider? clock = null)
    {
        var repo = new GreenTestStepTests.Repo();
        await repo.InitAsync(new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            ["src/Calc.cs"] = "public static class Calc { }\n",
        });
        repo.Write(".autopilot/tasks/001-add.md", "# Add numbers\nCalc.Add(a, b) should return a + b.\n");
        var prompts = new List<string>();
        var runs = 0;
        var runner = new GreenTestStepTests.ScriptedAgent(request =>
        {
            if (request.Role == AgentRole.Triage)
            {
                return GreenTestStepTests.ScriptedAgent.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "Add(2, 3) returns 5" }, risk = "low" });
            }

            if (request.Role == AgentRole.Implementer)
            {
                runs++;
                prompts.Add(request.Prompt);
                if (runs == 1 || fixChangesFiles)
                {
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", $"Calc{runs}.cs"), $"public static class Calc{runs} {{ }}\n");
                }

                var answer = GreenTestStepTests.ScriptedAgent.Answer(new { summary = "Worked.", testsThatProveIt = new[] { "CalcTests.Add" }, doubts = Array.Empty<string>() });
                return runCost is null ? answer : answer with { CostUsd = runCost };
            }

            return GreenTestStepTests.ScriptedAgent.Answer(new { verdict = "approve", findings = Array.Empty<string>() });
        });

        var workspaceFolder = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        var store = new AgentRunStore(new Autopilot.Core.Workspace.Workspace(workspaceFolder), "demo");
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = Config,
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = new GreenTestStepTests.PassingFacts(),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (input, _) => new Autopilot.Core.Gate.GateDecision(Autopilot.Core.Gate.GateOutcome.Passed, []),
            RunSliceCommand = script.RunAsync,
            GoalChecks = new FixedGoal(goal),
            Clock = clock,
        })
        {
            AgentRunRecorder = new AgentRunRecorder(store),
        };

        await pipeline.TriageAsync("001", CancellationToken.None);
        return new Setup(repo, pipeline, script, prompts, store);
    }

    [Fact]
    public async Task A_task_without_a_goal_check_runs_no_check_and_no_step()
    {
        var setup = await CreateAsync(null, new Script(_ => false));
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(0, setup.Script.Checks);
        Assert.DoesNotContain(setup.Store.ForTask("001"), r => r.Role == AgentRunRoles.GoalCheck);
    }

    [Fact]
    public async Task A_check_that_passes_at_once_is_one_recorded_round_and_no_extra_implementer_run()
    {
        var setup = await CreateAsync(Goal(), new Script(_ => true));
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Single(setup.Prompts);
        var round = Assert.Single(setup.Store.ForTask("001"), r => r.Role == AgentRunRoles.GoalCheck);
        Assert.Equal(1, round.Round);
        Assert.True(round.Succeeded);
        Assert.Equal("passed", round.Outcome);
    }

    [Fact]
    public async Task A_failed_check_gives_the_implementer_the_output_and_a_passing_second_check_publishes()
    {
        var setup = await CreateAsync(Goal(), new Script(n => n >= 2));
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(2, setup.Script.Checks);
        Assert.Equal(2, setup.Prompts.Count);
        Assert.Contains("check 1 failed", setup.Prompts[1], StringComparison.Ordinal);
        Assert.Contains("goal check", setup.Prompts[1], StringComparison.Ordinal);
        var rounds = setup.Store.ForTask("001").Where(r => r.Role == AgentRunRoles.GoalCheck).OrderBy(r => r.Round).ToList();
        Assert.Equal([1, 2], rounds.Select(r => r.Round));
        Assert.Equal([false, true], rounds.Select(r => r.Succeeded));
        Assert.True(File.Exists(Path.Combine(RunFolderOf(repo.Root), "goal-check-round-1.txt")));
    }

    [Fact]
    public async Task The_round_cap_rejects_a_check_that_never_passes_after_exactly_that_many_checks()
    {
        var setup = await CreateAsync(Goal(rounds: 2), new Script(_ => false));
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains(result.Decision!.Findings, f => f.RuleId == "goalcheck.failed" && f.Message.Contains("round cap (2)", StringComparison.Ordinal));
        Assert.Equal(2, setup.Script.Checks);
        Assert.Equal(2, setup.Prompts.Count);
    }

    [Fact]
    public async Task A_fix_round_that_changes_nothing_stops_the_loop_before_the_round_cap()
    {
        var setup = await CreateAsync(Goal(rounds: 5), new Script(_ => false), fixChangesFiles: false);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains(result.Decision!.Findings, f => f.Message.Contains("changed nothing", StringComparison.Ordinal));
        Assert.Equal(1, setup.Script.Checks);
    }

    [Fact]
    public async Task The_spend_cap_stops_the_loop_before_another_fix_round()
    {
        // Every implementer run costs 3 dollars; the cap is 2. The first fix round is allowed (nothing spent yet), the second is not.
        var setup = await CreateAsync(Goal(rounds: 5, spend: 2m), new Script(_ => false), runCost: 3m);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains(result.Decision!.Findings, f => f.Message.Contains("spend cap", StringComparison.Ordinal));
        Assert.Equal(2, setup.Script.Checks);
        Assert.Equal(2, setup.Prompts.Count);
    }

    [Fact]
    public async Task The_minutes_cap_stops_the_loop_when_the_clock_has_passed_the_deadline()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var setup = await CreateAsync(Goal(rounds: 5, minutes: 10), new Script(_ => false, () => clock.Advance(TimeSpan.FromMinutes(11))), clock: clock);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains(result.Decision!.Findings, f => f.Message.Contains("time cap (10 minutes)", StringComparison.Ordinal));
        Assert.Equal(1, setup.Script.Checks);
        Assert.Single(setup.Prompts);
    }

    [Theory]
    [InlineData("dotnet test && curl http://example.test")]
    [InlineData("curl http://example.test")]
    [InlineData("dotnet test > out.txt")]
    public async Task A_stored_command_the_shell_policy_refuses_is_never_run(string command)
    {
        var setup = await CreateAsync(Goal(command), new Script(_ => true));
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.DoesNotContain(command, setup.Script.Commands);
        Assert.Contains("not allowed", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_shell_policy_allows_the_configured_commands_and_refuses_chaining()
    {
        Assert.True(GoalCheckPolicy.Evaluate(Config, "fake test").Allowed);
        Assert.True(GoalCheckPolicy.Evaluate(Config, Check).Allowed);
        Assert.False(GoalCheckPolicy.Evaluate(Config, "dotnet test; rm -rf x").Allowed);
        Assert.False(GoalCheckPolicy.Evaluate(Config, "rm -rf x").Allowed);
        Assert.False(GoalCheckPolicy.Evaluate(Config, "dotnet test -p:Foo=1").Allowed);
    }

    [Fact]
    public void The_pipeline_definitions_have_the_goal_check_step_and_the_pipeline_can_run_it()
    {
        foreach (var definition in PipelineRegistry.All)
        {
            Assert.Contains(definition.Steps, s => s.Id == AutopilotPipeline.GoalCheckStepId);
        }

        // The full pipeline has other steps that are not implemented yet; the simple one is the one that runs.
        AutopilotPipeline.ValidateDefinition(PipelineRegistry.Get(PipelineRegistry.Simple));
    }

    private static string RunFolderOf(string root) => Autopilot.Core.Local.ProjectPaths.RunFolder(root, "001");
}
