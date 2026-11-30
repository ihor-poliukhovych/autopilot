using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;

namespace Autopilot.Cli.Tests;

/// <summary>The fix and green-test sub-steps: the implementer works against fixed red tests and cannot weaken them.</summary>
public sealed class GreenTestStepTests
{
    private const string RedPath = "tests/CalcTests.cs";

    private const string RedText = "public class CalcTests\n{\n    [Fact]\n    public void Add()\n    {\n        Assert.Equal(5, Calc.Add(2, 3));\n    }\n}\n";

    private static readonly AutopilotConfig Config = new()
    {
        Commands = new CommandsConfig { Build = "fake build", Test = "fake test" },
        WritablePaths = ["src/**", "tests/**"],
    };

    private sealed class PassingFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence));
    }

    /// <summary>The fake test runner: records each command and answers from a script.</summary>
    private sealed class FakeTestRunner(Func<string, bool>? passes = null)
    {
        public List<string> Commands { get; } = [];

        public Task<SliceCommandResult> RunAsync(string command, string worktree, CancellationToken ct)
        {
            Commands.Add(command);
            var ok = passes?.Invoke(command) ?? true;
            return Task.FromResult(new SliceCommandResult(ok, ok ? "ok" : "failed"));
        }
    }

    private sealed record Setup(TestRepo Repo, AutopilotPipeline Pipeline, FakeTestRunner Tests, List<string> Prompts, string WorkspaceFolder, AgentRunStore Store);

    private static PipelineDefinition TestFirst(AutopilotConfig config)
    {
        var simple = PipelineRegistry.Resolve(config);
        return simple with
        {
            Stages =
            [
                simple.Stages[0],
                new PipelineStage("test-first", "Test first", [new PipelineStep("fix", "Fix"), new PipelineStep("green-test", "Green test")]),
                .. simple.Stages.Skip(2),
            ],
        };
    }

    /// <summary>The implementer of the fix step runs <paramref name="fix"/> in the worktree and answers with <paramref name="doubts"/>.</summary>
    private static async Task<Setup> CreateAsync(Action<string> fix, string[]? doubts = null, FakeTestRunner? tests = null, bool saveRed = true)
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            ["src/Calc.cs"] = "public static class Calc { }\n",
            [RedPath] = RedText,
        });
        repo.Write(".autopilot/tasks/001-add.md", "# Add numbers\nCalc.Add(a, b) should return a + b.\n");
        if (saveRed)
        {
            await RedTestSnapshot.Take(repo.Root, [RedPath]).SaveAsync(ProjectPaths.RunFolder(repo.Root, "001"), CancellationToken.None);
        }

        var prompts = new List<string>();
        var runner = new FakeAgentRunner((request, _) =>
        {
            switch (request.Role)
            {
                case AgentRole.Triage:
                    return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "Add(2, 3) returns 5" }, risk = "low" });
                case AgentRole.Implementer:
                    prompts.Add(request.Prompt);
                    fix(request.WorkingDirectory);
                    return FakeAgentRunner.Answer(new { summary = "Added Calc.Add.", testsThatProveIt = new[] { "CalcTests.Add" }, doubts = doubts ?? [] });
                default:
                    return FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() });
            }
        });

        tests ??= new FakeTestRunner();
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
            Facts = new PassingFacts(),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (input, _) => new GateDecision(GateOutcome.Passed, []),
            ResolvePipeline = TestFirst,
            RunSliceCommand = tests.RunAsync,
        })
        {
            AgentRunRecorder = new AgentRunRecorder(store),
        };

        await pipeline.TriageAsync("001", CancellationToken.None);
        return new Setup(repo, pipeline, tests, prompts, workspaceFolder, store);
    }

    private static void AddCalc(string worktree) =>
        File.WriteAllText(Path.Combine(worktree, "src", "Calc.cs"), "public static class Calc { public static int Add(int a, int b) => a + b; }\n");

    private static void Edit(string worktree, string relative, Func<string, string> change)
    {
        var path = Path.Combine(worktree, relative);
        File.WriteAllText(path, change(File.ReadAllText(path)));
    }

    [Fact]
    public async Task The_fix_prompt_says_the_red_tests_are_fixed_and_names_the_allowed_exception()
    {
        var setup = await CreateAsync(AddCalc);
        using var repo = setup.Repo;

        await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        var prompt = Assert.Single(setup.Prompts);
        Assert.Contains("Red tests are fixed", prompt, StringComparison.Ordinal);
        Assert.Contains(RedPath, prompt, StringComparison.Ordinal);
        Assert.Contains("Make them pass by changing production code", prompt, StringComparison.Ordinal);
        Assert.Contains("only to fix a compile error or a wrong test setup", prompt, StringComparison.Ordinal);
        Assert.Contains("`doubts`", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unchanged_red_tests_pass_and_fix_and_green_test_are_recorded_with_result_and_time()
    {
        var setup = await CreateAsync(AddCalc);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(["fake build", "fake test"], setup.Tests.Commands);
        var runs = setup.Store.ForTask("001");
        foreach (var role in new[] { "fix", "green-test" })
        {
            var run = Assert.Single(runs, r => r.Role == role);
            Assert.True(run.Succeeded);
            Assert.NotNull(run.EndedAt);
            Assert.True(run.EndedAt >= run.StartedAt);
        }
    }

    [Fact]
    public async Task A_weakened_red_test_rejects_the_change_and_marks_green_test_failed()
    {
        var setup = await CreateAsync(worktree =>
        {
            AddCalc(worktree);
            Edit(worktree, RedPath, t => t.Replace("Assert.Equal(5, Calc.Add(2, 3))", "Assert.NotNull(Calc.Add(2, 3))", StringComparison.Ordinal));
        });
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains(RedTestGuard.LoosenedRule, result.Message, StringComparison.Ordinal);
        Assert.Contains(result.Decision!.Findings, f => f.RuleId == RedTestGuard.LoosenedRule);
        Assert.False(Assert.Single(setup.Store.ForTask("001"), r => r.Role == "green-test").Succeeded);
    }

    [Fact]
    public async Task A_deleted_red_test_rejects_the_change()
    {
        var setup = await CreateAsync(worktree =>
        {
            AddCalc(worktree);
            File.Delete(Path.Combine(worktree, RedPath));
        });
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains(RedTestGuard.DeletedRule, result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_setup_fix_reported_in_the_doubts_passes()
    {
        var setup = await CreateAsync(
            worktree =>
            {
                AddCalc(worktree);
                Edit(worktree, RedPath, t => "using System;\n" + t);
            },
            doubts: ["tests/CalcTests.cs: added a missing using (compile error)"]);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
    }

    [Fact]
    public async Task A_setup_fix_not_reported_in_the_doubts_rejects_the_change()
    {
        var setup = await CreateAsync(worktree =>
        {
            AddCalc(worktree);
            Edit(worktree, RedPath, t => "using System;\n" + t);
        });
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains(RedTestGuard.UnreportedRule, result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_test_command_rejects_the_change_and_is_recorded()
    {
        var tests = new FakeTestRunner(command => command != "fake test");
        var setup = await CreateAsync(AddCalc, tests: tests);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains("greentest.failed", result.Message, StringComparison.Ordinal);
        Assert.False(Assert.Single(setup.Store.ForTask("001"), r => r.Role == "green-test").Succeeded);
    }

    [Fact]
    public async Task Without_a_saved_red_snapshot_the_green_step_still_builds_and_tests()
    {
        var setup = await CreateAsync(AddCalc, saveRed: false);
        using var repo = setup.Repo;

        var result = await setup.Pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(2, setup.Tests.Commands.Count);
        Assert.DoesNotContain("Red tests are fixed", Assert.Single(setup.Prompts), StringComparison.Ordinal);
    }
}
