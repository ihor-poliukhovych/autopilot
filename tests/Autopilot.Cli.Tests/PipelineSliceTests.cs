using System.Text.RegularExpressions;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;

namespace Autopilot.Cli.Tests;

/// <summary>Task 565: a task with a slice plan runs its slices in order on one branch, with one review, gate and publish.</summary>
public sealed partial class PipelineSliceTests
{
    private static readonly string[] Titles = ["Tracer: add numbers in the API, page and test", "Subtract, with its test", "Multiply, with its test", "Divide, with its test"];

    private sealed class World
    {
        public List<string> Events { get; } = [];
        public List<string> ImplementerPrompts { get; } = [];
        public List<string> Stages { get; } = [];

        /// <summary>The tests fail while the worktree has the file of this slice (0: never).</summary>
        public int FailTestsAtSlice { get; set; }

        /// <summary>The first full test run with the file of this slice reports failed tests in its TRX file (0: never).</summary>
        public int FlakyAtSlice { get; set; }

        /// <summary>How many tests that run reports as failed.</summary>
        public int FlakyCount { get; set; } = 1;

        /// <summary>True when the failed tests fail again when run alone.</summary>
        public bool FailsAgain { get; set; }

        public List<string> TestCommands { get; } = [];

        /// <summary>The implementer writes no file for this slice number (0: always writes).</summary>
        public int WritesNothingAtSlice { get; set; }

        /// <summary>The implementer also writes run output (test results) into the worktree, as the agent of #620 did.</summary>
        public bool WritesRunOutput { get; set; }

        public bool LayersFirst { get; set; }
        public bool ReviewEachSlice { get; set; }
        public int TriageCalls { get; set; }
    }

    private sealed class Facts(World world) : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct)
        {
            world.Events.Add("gate");
            return Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence));
        }
    }

    private sealed class Publisher(World world, IPublisher inner) : IPublisher
    {
        public Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct)
        {
            world.Events.Add("publish");
            return inner.PublishAsync(request, ct);
        }
    }

    private static AutopilotConfig Config() => new()
    {
        BaseBranch = "main",
        Commands = new CommandsConfig { Build = "dotnet build", Test = "dotnet test" },
        WritablePaths = ["src/**", "tests/**"],
        Pool = new PoolConfig { Retry = new PoolRetryConfig { Continue = true } },
    };

    private static async Task<TestRepo> ProjectAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            ["src/Calc.cs"] = "public static class Calc { }\n",
        });
        repo.Write(".autopilot/tasks/001-calc.md", "# Calculator\nAdd, subtract, multiply and divide.\n");
        return repo;
    }

    [GeneratedRegex(@"Implement slice (\d+) of (\d+)")]
    private static partial Regex SliceInPrompt();

    private static FakeAgentRunner Runner(World world) => new((request, _) =>
    {
        switch (request.Role)
        {
            case AgentRole.Triage:
                world.TriageCalls++;
                var titles = world.LayersFirst && world.TriageCalls == 1 ? ["Models", "API", "UI"] : Titles;
                return FakeAgentRunner.Answer(new
                {
                    label = "agent-ready",
                    reason = "Big, so it runs as slices.",
                    acceptanceCriteria = new[] { "all four work" },
                    risk = "low",
                    writePaths = new[] { "src/**" },
                    slices = titles.Select(t => new { title = t, description = "end to end with a test" }).ToArray(),
                    reviewEachSlice = world.ReviewEachSlice,
                });
            case AgentRole.Implementer:
                world.ImplementerPrompts.Add(request.Prompt);
                var match = SliceInPrompt().Match(request.Prompt);
                var number = match.Success ? match.Groups[1].Value : "fix";
                world.Events.Add("implementer " + number);
                if (world.WritesNothingAtSlice.ToString() != number)
                {
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", $"Slice{number}.cs"), $"// slice {number}, run {world.ImplementerPrompts.Count}\n");
                }

                if (world.WritesRunOutput)
                {
                    Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "ap001-trx"));
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "ap001-trx", "run.trx"), "<TestRun />");
                    Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "TestResults"));
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "TestResults", "result.xml"), "<x />");
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "coverage.cobertura.xml"), "<c />");
                }

                return FakeAgentRunner.Answer(new { summary = "Done.", testsThatProveIt = new[] { "CalcTests.Works" }, doubts = Array.Empty<string>() });
            default:
                world.Events.Add("reviewer");
                return FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() });
        }
    });

    private static AutopilotPipeline Pipeline(TestRepo repo, World world, TextWriter log)
    {
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = Config(),
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = Runner(world),
            Publisher = new Publisher(world, new LocalPublisher(repo.Root)),
            Git = repo.Git,
            Facts = new Facts(world),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
            Log = log,
            RunSliceCommand = (command, worktree, _) =>
            {
                var alone = command.Contains("--filter", StringComparison.Ordinal);
                var name = !command.StartsWith("dotnet test", StringComparison.Ordinal) ? "build" : alone ? "test alone" : "test";
                world.Events.Add(name);
                if (name != "build")
                {
                    world.TestCommands.Add(command);
                }

                if (world.FlakyAtSlice > 0 && name != "build" && File.Exists(Path.Combine(worktree, "src", $"Slice{world.FlakyAtSlice}.cs"))
                    && (alone || world.Events.Count(e => e == "test alone") == 0))
                {
                    var fails = !alone || world.FailsAgain;
                    WriteTrx(command, fails ? world.FlakyCount : 0);
                    return Task.FromResult(new SliceCommandResult(!fails, fails ? "a test failed" : "ok"));
                }

                var failing = world.FailTestsAtSlice > 0 && name == "test" && File.Exists(Path.Combine(worktree, "src", $"Slice{world.FailTestsAtSlice}.cs"));
                return Task.FromResult(new SliceCommandResult(!failing, failing ? "1 test failed" : "ok"));
            },
        });
        pipeline.StageReporter = (_, stage) => world.Stages.Add(stage);
        return pipeline;
    }

    // The result file dotnet test would write into the results folder named by the command.
    private static void WriteTrx(string command, int failed)
    {
        var folder = ResultsFolder().Match(command).Groups[1].Value;
        var results = string.Concat(Enumerable.Range(1, failed).Select(i => $"<UnitTestResult testName=\"Calc.Tests.Slow{i}\" outcome=\"Failed\" />"));
        File.WriteAllText(Path.Combine(folder, "run.trx"),
            $"<TestRun><Results>{results}</Results><ResultSummary><Counters total=\"20\" failed=\"{failed}\" notExecuted=\"0\" /></ResultSummary></TestRun>");
    }

    [GeneratedRegex("--results-directory \"([^\"]+)\"")]
    private static partial Regex ResultsFolder();

    [Fact]
    public async Task A_test_that_fails_after_a_slice_and_passes_alone_does_not_stop_the_plan()
    {
        using var repo = await ProjectAsync();
        var world = new World { FlakyAtSlice = 2 };
        var log = new StringWriter();
        var pipeline = Pipeline(repo, world, log);
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal("test alone", Assert.Single(world.Events, e => e == "test alone"));
        Assert.Contains("--filter \"FullyQualifiedName~Calc.Tests.Slow1\"", Assert.Single(world.TestCommands, c => c.Contains("--filter", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.Contains("001: slice 2 of 4: " + Titles[1] + ": flaky, passed when run again alone: Calc.Tests.Slow1", log.ToString(), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), "slice-2-test-flaky.txt")));
    }

    [Theory]
    [InlineData(1, true, 1)]
    [InlineData(GateFactsCollector.MaxRetriedTests + 1, false, 0)]
    public async Task A_test_that_fails_twice_or_too_many_failures_stop_the_plan(int failures, bool failsAgain, int runsAlone)
    {
        using var repo = await ProjectAsync();
        var world = new World { FlakyAtSlice = 2, FlakyCount = failures, FailsAgain = failsAgain };
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains("stopped at slice 2 of 4", result.Message, StringComparison.Ordinal);
        Assert.Equal(runsAlone, world.Events.Count(e => e == "test alone"));
        Assert.Contains("a test failed", File.ReadAllText(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), "slice-2-test.txt")), StringComparison.Ordinal);
    }

    private static async Task<IReadOnlyList<string>> SubjectsAsync(TestRepo repo, string branch) =>
        (await repo.GitAsync("log", "--format=%B%x00", "main.." + branch)).Split('\0', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Reverse().ToList();

    [Fact]
    public async Task The_slices_run_in_order_on_one_branch_with_build_and_tests_after_each_and_one_gate()
    {
        using var repo = await ProjectAsync();
        var world = new World();
        var log = new StringWriter();
        var pipeline = Pipeline(repo, world, log);
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(
        [
            "implementer 1", "build", "test",
            "implementer 2", "build", "test",
            "implementer 3", "build", "test",
            "implementer 4", "build", "test",
            "reviewer", "gate", "publish",
        ], world.Events);

        // One commit per slice, in order, on the task branch, each marked done.
        var commits = await SubjectsAsync(repo, "autopilot/001");
        Assert.Equal(4, commits.Count);
        for (var i = 0; i < 4; i++)
        {
            Assert.Contains($"slice {i + 1} of 4: {Titles[i]}", commits[i], StringComparison.Ordinal);
            Assert.Contains(AutopilotPipeline.SliceMarker("001", i + 1, 4), commits[i], StringComparison.Ordinal);
        }

        // The run log and the slot stage (the Pool page) show the current slice.
        Assert.Contains($"001: implementer, slice 2 of 4: {Titles[1]}", log.ToString(), StringComparison.Ordinal);
        Assert.Contains($"implementer, slice 3 of 4: {Titles[2]}", world.Stages);
        Assert.Single(world.Stages, s => s == "gate");
    }

    [Fact]
    public async Task With_review_each_slice_every_slice_is_reviewed_and_the_gate_still_runs_once()
    {
        using var repo = await ProjectAsync();
        var world = new World { ReviewEachSlice = true };
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(
        [
            "implementer 1", "build", "test", "reviewer",
            "implementer 2", "build", "test", "reviewer",
            "implementer 3", "build", "test", "reviewer",
            "implementer 4", "build", "test", "reviewer",
            "gate", "publish",
        ], world.Events);
    }

    [Fact]
    public async Task A_plan_that_fails_at_slice_3_keeps_slices_1_and_2_and_the_retry_starts_at_slice_3()
    {
        using var repo = await ProjectAsync();
        var world = new World { FailTestsAtSlice = 3 };
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var failed = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, failed.Outcome);
        Assert.Contains("stopped at slice 3 of 4", failed.Message, StringComparison.Ordinal);
        Assert.Contains("Slices 1 to 2 are done", failed.Message, StringComparison.Ordinal);
        Assert.Equal(["implementer 1", "build", "test", "implementer 2", "build", "test", "implementer 3", "build", "test"], world.Events);
        var commits = await SubjectsAsync(repo, "autopilot/001");
        Assert.Contains(AutopilotPipeline.SliceMarker("001", 1, 4), commits[0], StringComparison.Ordinal);
        Assert.Contains(AutopilotPipeline.SliceMarker("001", 2, 4), commits[1], StringComparison.Ordinal);
        Assert.DoesNotContain(commits, c => c.Contains(AutopilotPipeline.SliceMarker("001", 3, 4), StringComparison.Ordinal));

        // The pool keeps the failed attempt's branch; the retry continues from it.
        await repo.GitAsync("branch", "-m", "autopilot/001", "autopilot/001-attempt-1");
        world.Events.Clear();
        world.FailTestsAtSlice = 0;
        var promptsBefore = world.ImplementerPrompts.Count;

        var retried = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, retried.Outcome);
        Assert.Equal(["implementer 3", "build", "test", "implementer 4", "build", "test", "reviewer", "gate", "publish"], world.Events);
        var retryPrompt = world.ImplementerPrompts[promptsBefore];
        Assert.Contains("Implement slice 3 of 4", retryPrompt, StringComparison.Ordinal);
        Assert.Contains("stopped at this slice", retryPrompt, StringComparison.Ordinal);
        Assert.Contains("slice 3 of 4", retryPrompt, StringComparison.Ordinal);
        Assert.True(await repo.Git.IsAncestorAsync("autopilot/001-attempt-1", "autopilot/001"));
        var files = await repo.GitAsync("ls-tree", "--name-only", "autopilot/001", "src/");
        Assert.Contains("src/Slice1.cs", files, StringComparison.Ordinal);
        Assert.Contains("src/Slice2.cs", files, StringComparison.Ordinal);
        Assert.Contains("src/Slice4.cs", files, StringComparison.Ordinal);
    }

    // Task 622, slice 4: work already on the branch counts when its build and tests pass (case of #592).
    [Fact]
    public async Task A_retry_with_no_changes_passes_when_the_branch_already_holds_the_slice_and_its_build_and_tests_pass()
    {
        using var repo = await ProjectAsync();
        var world = new World { FailTestsAtSlice = 3 };
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);
        Assert.Equal(ImplementOutcome.Rejected, (await pipeline.ImplementAsync("001", CancellationToken.None)).Outcome);
        await repo.GitAsync("branch", "-m", "autopilot/001", "autopilot/001-attempt-1");
        world.Events.Clear();
        world.FailTestsAtSlice = 0;
        world.WritesNothingAtSlice = 3;

        var retried = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, retried.Outcome);
        Assert.Equal(["implementer 3", "build", "test", "implementer 4", "build", "test", "reviewer", "gate", "publish"], world.Events);
        var commits = await SubjectsAsync(repo, "autopilot/001");
        Assert.Contains(commits, c => c.Contains(AutopilotPipeline.SliceMarker("001", 3, 4), StringComparison.Ordinal));
    }

    [Fact]
    public async Task No_changes_and_no_earlier_commits_is_still_a_failure()
    {
        using var repo = await ProjectAsync();
        var world = new World { WritesNothingAtSlice = 1 };
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains("made no changes", result.Message, StringComparison.Ordinal);
    }

    // Case of #620: run output is excluded in the worktree and never committed.
    [Fact]
    public async Task Run_output_is_excluded_and_never_committed_but_the_work_is()
    {
        using var repo = await ProjectAsync();
        var world = new World { WritesRunOutput = true };
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        var files = await repo.GitAsync("ls-tree", "-r", "--name-only", "autopilot/001");
        Assert.Contains("src/Slice1.cs", files, StringComparison.Ordinal);
        Assert.DoesNotContain(".trx", files, StringComparison.Ordinal);
        Assert.DoesNotContain("TestResults", files, StringComparison.Ordinal);
        Assert.DoesNotContain("coverage", files, StringComparison.Ordinal);
        var exclude = File.ReadAllText(Path.Combine(repo.Root, ".git", "info", "exclude"));
        Assert.Contains("*.trx", exclude, StringComparison.Ordinal);
        Assert.Contains("TestResults/", exclude, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_implementer_prompt_names_the_blocked_paths_and_says_to_write_run_output_to_the_temp_folder()
    {
        using var repo = await ProjectAsync();
        var world = new World();
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        await pipeline.ImplementAsync("001", CancellationToken.None);

        var prompt = world.ImplementerPrompts[0];
        Assert.Contains("blocks only these paths", prompt, StringComparison.Ordinal);
        Assert.Contains("`.autopilot/**`", prompt, StringComparison.Ordinal);
        Assert.Contains("Every other path in the list above may be written", prompt, StringComparison.Ordinal);
        Assert.Contains("system temp folder", prompt, StringComparison.Ordinal);
    }

    // Case of #615: a path in the task's Paths that the tool policy blocks is said at the start of triage.
    [Fact]
    public async Task A_task_whose_paths_include_a_blocked_path_needs_a_person_at_the_start_and_triage_asks_no_agent()
    {
        using var repo = await ProjectAsync();
        repo.Write(".autopilot/tasks/001-calc.md", "# Calculator\nAdd.\n\nPaths: src/**, .autopilot/rules.md\n");
        var world = new World();
        var pipeline = Pipeline(repo, world, new StringWriter());

        var triaged = Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None));

        Assert.True(triaged.Succeeded);
        Assert.Equal(TriageLabel.NeedsHuman, triaged.Triage!.Label);
        Assert.Contains("needs a person for .autopilot/rules.md", triaged.Triage.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, world.TriageCalls);
    }

    [Fact]
    public async Task A_plan_of_layers_is_refused_and_triage_is_asked_once_more()
    {
        using var repo = await ProjectAsync();
        var world = new World { LayersFirst = true };
        var log = new StringWriter();
        var pipeline = Pipeline(repo, world, log);

        var triage = Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None));

        Assert.True(triage.Succeeded, triage.Error);
        Assert.Equal(2, world.TriageCalls);
        Assert.Equal(Titles, triage.Triage!.Slices!.Select(s => s.Title));
        Assert.Contains("is a layer, not a vertical slice", log.ToString(), StringComparison.Ordinal);
    }
}
