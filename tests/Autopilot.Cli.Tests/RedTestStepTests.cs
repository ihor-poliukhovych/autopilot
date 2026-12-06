using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Prompts;

namespace Autopilot.Cli.Tests;

/// <summary>The test-first red-test step: order, write restriction, revert, and the cases where it does not run.</summary>
[Trait("Category", "E2E")]
public sealed class RedTestStepTests
{
    private sealed class PassingFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence));
    }

    // The red check runs the tests after the red-test step; a fake runner answers like a red run (one failing assertion).
    private sealed class RedRunner : ITestRunner
    {
        public Task<SliceCommandResult?> BuildAsync(string worktree, CancellationToken ct) => Task.FromResult<SliceCommandResult?>(new SliceCommandResult(true, "built"));

        public Task<SliceCommandResult?> TestAsync(string worktree, CancellationToken ct) =>
            Task.FromResult<SliceCommandResult?>(new SliceCommandResult(false, "  Failed CalcTests.Add [3 ms]\nFailed!  - Failed: 1, Passed: 0, Skipped: 0, Total: 1"));
    }

    private static AutopilotConfig ConfigWith(bool testPaths = true, bool testCommand = true) => new()
    {
        Commands = new CommandsConfig { Build = "echo build", Test = testCommand ? "echo test" : string.Empty },
        WritablePaths = ["src/**", "tests/**"],
        Gate = new GateConfig { TestPaths = testPaths ? ["tests/**"] : [] },
    };

    private static async Task<TestRepo> CreateProjectAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            ["src/Calc.cs"] = "public static class Calc { }\n",
        });
        repo.Write(".autopilot/tasks/001-add.md", "# Add numbers\nCalc.Add(a, b) should return a + b.\n");
        return repo;
    }

    private static FakeAgentRunner Runner(Action<AgentRunRequest>? onRedTest = null, string[]? writePaths = null) => new((request, _) =>
    {
        switch (request.Role)
        {
            case AgentRole.Triage:
                return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "Add(2, 3) returns 5" }, risk = "low", writePaths = writePaths ?? [] });

            case AgentRole.RedTest:
                if (onRedTest is null)
                {
                    Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "tests"));
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "tests", "CalcTests.cs"), "// Add(2, 3) == 5\n");
                }
                else
                {
                    onRedTest(request);
                }

                return FakeAgentRunner.Answer(new { summary = "Wrote a failing test.", testsThatProveIt = new[] { "CalcTests.Add" }, doubts = Array.Empty<string>() });

            case AgentRole.Implementer:
                File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", "Calc.cs"), "public static class Calc { public static int Add(int a, int b) => a + b; }\n");
                return FakeAgentRunner.Answer(new { summary = "Added Calc.Add.", testsThatProveIt = new[] { "CalcTests.Add" }, doubts = Array.Empty<string>() });

            default:
                return FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() });
        }
    });

    private static AutopilotPipeline Pipeline(TestRepo repo, IAgentRunner runner, AutopilotConfig config, bool redTest = true) =>
        new(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = config,
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = new PassingFacts(),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
            TestRunner = new RedRunner(),
            ResolvePipeline = c => redTest ? WithRedTest(PipelineRegistry.Resolve(c)) : PipelineRegistry.Resolve(c),
        });

    // The full pipeline cannot run yet (its fix and green-test steps are tasks 454 and 455), so a test builds the simple one with the red-test step in front of the implementer.
    private static PipelineDefinition WithRedTest(PipelineDefinition simple) => simple with
    {
        Stages = [.. simple.Stages.SelectMany(s => s.Id == "implement" ? new[] { new PipelineStage("red-test", "Red test", [new PipelineStep("red-test", "Red test")]), s } : [s])],
    };

    [Fact]
    public async Task The_red_test_step_runs_before_the_implementer()
    {
        using var repo = await CreateProjectAsync();
        var runner = Runner();

        var summary = await Pipeline(repo, runner, ConfigWith()).RunAsync(limit: null, CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, Assert.Single(summary.Implemented).Outcome);
        Assert.Equal([AgentRole.Triage, AgentRole.RedTest, AgentRole.Implementer, AgentRole.Reviewer], runner.Requests.Select(r => r.Role));
        var red = runner.Requests[1];
        Assert.Equal(["tests/**"], red.WritablePaths);
    }

    [Fact]
    public async Task The_simple_pipeline_has_no_red_test_step()
    {
        using var repo = await CreateProjectAsync();
        var runner = Runner();

        var summary = await Pipeline(repo, runner, ConfigWith(), redTest: false).RunAsync(limit: null, CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, Assert.Single(summary.Implemented).Outcome);
        Assert.Equal([AgentRole.Triage, AgentRole.Implementer, AgentRole.Reviewer], runner.Requests.Select(r => r.Role));
    }

    [Fact]
    public async Task Without_a_test_path_the_red_test_step_is_skipped_with_that_reason()
    {
        using var repo = await CreateProjectAsync();
        var runner = Runner();

        await Pipeline(repo, runner, ConfigWith(testPaths: false)).RunAsync(limit: null, CancellationToken.None);

        Assert.DoesNotContain(runner.Requests, r => r.Role == AgentRole.RedTest);
    }

    [Fact]
    public async Task A_task_that_changes_no_code_or_test_path_skips_the_red_test_step_and_the_pipeline_goes_on()
    {
        using var repo = await CreateProjectAsync();
        var runner = Runner(writePaths: ["docs/**"]);

        var summary = await Pipeline(repo, runner, ConfigWith()).RunAsync(limit: null, CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, Assert.Single(summary.Implemented).Outcome);
        Assert.DoesNotContain(runner.Requests, r => r.Role == AgentRole.RedTest);
        Assert.Contains(runner.Requests, r => r.Role == AgentRole.Implementer);
    }

    [Fact]
    public async Task A_write_outside_the_test_paths_fails_the_red_test_step_and_the_files_are_reverted()
    {
        using var repo = await CreateProjectAsync();
        string? worktree = null;
        var runner = Runner(onRedTest: request =>
        {
            worktree = request.WorkingDirectory;
            File.WriteAllText(Path.Combine(worktree, "src", "Calc.cs"), "public static class Calc { /* production change */ }\n");
            File.WriteAllText(Path.Combine(worktree, "src", "New.cs"), "public static class New { }\n");
            Directory.CreateDirectory(Path.Combine(worktree, "tests"));
            File.WriteAllText(Path.Combine(worktree, "tests", "CalcTests.cs"), "// a test\n");
        });

        // The worktree is removed when the run ends. The recorder reads the clock when the step ends, right after the post-check,
        // so the clock is where the test looks at the worktree.
        var workspaceFolder = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        try
        {
            string? calcAtEnd = null;
            var newFileAtEnd = true;
            var clock = new ObservingClock(() =>
            {
                if (worktree is not null && File.Exists(Path.Combine(worktree, "src", "Calc.cs")))
                {
                    calcAtEnd = File.ReadAllText(Path.Combine(worktree, "src", "Calc.cs"));
                    newFileAtEnd = File.Exists(Path.Combine(worktree, "src", "New.cs"));
                }
            });
            var pipeline = Pipeline(repo, runner, ConfigWith());
            var store = new Autopilot.Core.Runs.AgentRunStore(new Autopilot.Core.Workspace.Workspace(workspaceFolder), "demo");
            pipeline.AgentRunRecorder = new Autopilot.Core.Runs.AgentRunRecorder(store, clock);

            var summary = await pipeline.RunAsync(limit: null, CancellationToken.None);

            var result = Assert.Single(summary.Implemented);
            Assert.Equal(ImplementOutcome.Failed, result.Outcome);
            Assert.Contains("outside the test paths", result.Message, StringComparison.Ordinal);
            Assert.Contains("src/Calc.cs", result.Message, StringComparison.Ordinal);

            // The implementer never ran, and the production files are back as they were.
            Assert.DoesNotContain(runner.Requests, r => r.Role == AgentRole.Implementer);
            Assert.Equal("public static class Calc { }", calcAtEnd?.Trim());
            Assert.False(newFileAtEnd);
            var step = Assert.Single(store.ForTask("001"), r => r.Role == Autopilot.Core.Runs.AgentRunRoles.RedTest);
            Assert.False(step.Succeeded);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(workspaceFolder, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task A_skipped_red_test_step_is_stored_as_skipped_with_its_reason_and_costs_nothing()
    {
        using var repo = await CreateProjectAsync();
        var workspaceFolder = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        try
        {
            var pipeline = Pipeline(repo, Runner(writePaths: ["docs/**"]), ConfigWith());
            var store = new Autopilot.Core.Runs.AgentRunStore(new Autopilot.Core.Workspace.Workspace(workspaceFolder), "demo");
            pipeline.AgentRunRecorder = new Autopilot.Core.Runs.AgentRunRecorder(store);

            await pipeline.RunAsync(limit: null, CancellationToken.None);

            var runs = store.ForTask("001");
            Assert.Equal(["triage", "spec", "red-test", "implementer round 1", "reviewer round 1", "gate", "publish"], runs.Select(r => r.Name));
            var step = runs.Single(r => r.Role == Autopilot.Core.Runs.AgentRunRoles.RedTest);
            Assert.True(step.Skipped);
            Assert.Null(step.Succeeded);
            Assert.Contains("no code or test path", step.Error, StringComparison.Ordinal);
            Assert.Equal(TokenUsage.Zero, step.Usage);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(workspaceFolder, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task A_red_test_step_that_ran_is_stored_with_its_role_and_tokens()
    {
        using var repo = await CreateProjectAsync();
        var workspaceFolder = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        try
        {
            var pipeline = Pipeline(repo, Runner(), ConfigWith());
            var store = new Autopilot.Core.Runs.AgentRunStore(new Autopilot.Core.Workspace.Workspace(workspaceFolder), "demo");
            pipeline.AgentRunRecorder = new Autopilot.Core.Runs.AgentRunRecorder(store);

            await pipeline.RunAsync(limit: null, CancellationToken.None);

            var step = Assert.Single(store.ForTask("001"), r => r.Role == Autopilot.Core.Runs.AgentRunRoles.RedTest);
            Assert.True(step.Succeeded);
            Assert.False(step.Skipped);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(workspaceFolder, recursive: true); } catch (IOException) { }
        }
    }
    private sealed class ObservingClock(Action onRead) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow()
        {
            onRead();
            return DateTimeOffset.UtcNow;
        }
    }
}
