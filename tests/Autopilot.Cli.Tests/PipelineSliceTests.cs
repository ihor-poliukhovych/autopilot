using System.Text.RegularExpressions;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Prompts;

namespace Autopilot.Cli.Tests;

/// <summary>Task 565: a task with a slice plan runs its slices in order on one branch, with one review, gate and publish.</summary>
[Trait("Category", "E2E")]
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

        /// <summary>The build fails while the worktree has the file of this slice (0: never).</summary>
        public int FailBuildAtSlice { get; set; }

        /// <summary>True when the extra round after a failed build or test fixes it (the failure goes away).</summary>
        public bool ExtraRoundFixes { get; set; }

        public HashSet<string> FixedSlices { get; } = [];

        /// <summary>The next builds of the worktree with the file of slice 2 fail with <see cref="NxOutput"/> (this many times).</summary>
        public int NxFailuresLeft { get; set; }

        public string NxOutput { get; set; } = string.Empty;

        /// <summary>The implementer's first round of this slice number answers that the slice is too big and splits it (0: never).</summary>
        public int ReplanAtSlice { get; set; }

        public bool Replanned { get; set; }

        /// <summary>The implementer's run of this slice number runs out of its time (0: never), once.</summary>
        public int TimeoutAtSlice { get; set; }

        public bool TimedOut { get; set; }

        public List<string> TaskLog { get; } = [];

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

        /// <summary>The structured answer of an implementer round that writes nothing (null: the ordinary "Done." answer).</summary>
        public object? NoChangeAnswer { get; set; }

        /// <summary>The tests fail from the round that changes nothing on (the check of that slice fails).</summary>
        public bool BreakTestsAtNoChange { get; set; }

        public bool TestsBroken { get; set; }

        /// <summary>The implementer writes only a Markdown file under docs/ in each slice.</summary>
        public bool DocsOnly { get; set; }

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

    private static AutopilotConfig Config(string scope = "full") => new()
    {
        BaseBranch = "main",
        Gate = new GateConfig { Scope = scope },
        Commands = new CommandsConfig { Build = "dotnet build", Test = "dotnet test" },
        WritablePaths = ["src/**", "tests/**", "docs/**"],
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
                if (world.TimeoutAtSlice.ToString() == number && !world.TimedOut)
                {
                    world.TimedOut = true;
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", $"Slice{number}.cs"), "// half of it\n");
                    return new AgentRunResult(false, string.Empty, null, 0, TokenUsage.Zero, TimeSpan.FromMinutes(60), null, AgentTimeout.Message(TimeSpan.FromMinutes(60)));
                }

                if (world.ReplanAtSlice.ToString() == number && !world.Replanned)
                {
                    world.Replanned = true;
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", $"Slice{number}.cs"), "// the part that is done\n");
                    return FakeAgentRunner.Answer(new
                    {
                        summary = "Too big.",
                        testsThatProveIt = Array.Empty<string>(),
                        doubts = Array.Empty<string>(),
                        replan = new
                        {
                            reason = "Subtract has two parts that each need a test",
                            slices = new[] { new { title = "Subtract whole numbers, with its test", description = "x" }, new { title = "Subtract negative numbers, with its test", description = "y" } },
                        },
                    });
                }

                if (request.Prompt.Contains("command failed", StringComparison.Ordinal) && world.ExtraRoundFixes)
                {
                    world.FixedSlices.Add(number);
                }

                if (world.WritesNothingAtSlice.ToString() != number && world.DocsOnly)
                {
                    Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "docs"));
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "docs", $"Slice{number}.md"), $"slice {number}\n");
                }
                else if (world.WritesNothingAtSlice.ToString() != number)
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

                if (world.WritesNothingAtSlice.ToString() == number && world.NoChangeAnswer is { } noChange)
                {
                    world.TestsBroken = world.BreakTestsAtNoChange;
                    return FakeAgentRunner.Answer(noChange);
                }

                return FakeAgentRunner.Answer(new { summary = "Done.", testsThatProveIt = new[] { "CalcTests.Works" }, doubts = Array.Empty<string>() });
            default:
                world.Events.Add("reviewer");
                return FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() });
        }
    });

    private static AutopilotPipeline Pipeline(TestRepo repo, World world, TextWriter log, string scope = "full")
    {
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = Config(scope),
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = Runner(world),
            Publisher = new Publisher(world, new LocalPublisher(repo.Root)),
            Git = repo.Git,
            Facts = new Facts(world),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
            Log = log,
            LogOnTask = (id, summary, detail, _) =>
            {
                world.TaskLog.Add(id + ": " + summary + (detail is null ? string.Empty : "\n" + detail));
                return Task.CompletedTask;
            },
            RunSliceCommand = (command, worktree, _) =>
            {
                var alone = command.Contains("FullyQualifiedName", StringComparison.Ordinal);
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

                if (name == "build" && world.NxFailuresLeft > 0 && File.Exists(Path.Combine(worktree, "src", "Slice2.cs")))
                {
                    world.NxFailuresLeft--;
                    return Task.FromResult(new SliceCommandResult(false, world.NxOutput));
                }

                var failing = (world.FailTestsAtSlice > 0 && name == "test" && !world.FixedSlices.Contains(world.FailTestsAtSlice.ToString())
                    && File.Exists(Path.Combine(worktree, "src", $"Slice{world.FailTestsAtSlice}.cs")))
                    || (world.TestsBroken && name == "test");
                var buildFails = world.FailBuildAtSlice > 0 && name == "build" && !world.FixedSlices.Contains(world.FailBuildAtSlice.ToString())
                    && File.Exists(Path.Combine(worktree, "src", $"Slice{world.FailBuildAtSlice}.cs"));
                return Task.FromResult(new SliceCommandResult(!failing && !buildFails, failing ? "1 test failed: Calc.Tests.Divide" : buildFails ? "error CS1002: ; expected" : "ok"));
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
        // A run of chosen tests that passes lists them as passed: the gate counts a rerun test as passed only when the report names it.
        if (failed == 0) results += string.Concat(RerunFilter().Matches(command).Select(m => $"<UnitTestResult testName=\"{m.Groups[1].Value}\" outcome=\"Passed\" />"));
        File.WriteAllText(Path.Combine(folder, "run.trx"),
            $"<TestRun><Results>{results}</Results><ResultSummary><Counters total=\"20\" failed=\"{failed}\" notExecuted=\"0\" /></ResultSummary></TestRun>");
    }

    [GeneratedRegex("FullyQualifiedName~([A-Za-z0-9_.]+?)\\.?(?=[|\"])")]
    private static partial Regex RerunFilter();

    [GeneratedRegex("--results-directory \"([^\"]+)\"")]
    private static partial Regex ResultsFolder();

    private static async Task<TestRepo> ProjectWithTestsAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            ["src/Calc.cs"] = "public static class Calc { }\n",
            ["src/Calc.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\" />",
            ["src/Other/Other.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\" />",
            ["tests/Calc.Tests/Calc.Tests.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"1\" /><ProjectReference Include=\"..\\..\\src\\Calc.csproj\" /></ItemGroup></Project>",
            ["tests/Other.Tests/Other.Tests.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><PackageReference Include=\"Microsoft.NET.Test.Sdk\" Version=\"1\" /><ProjectReference Include=\"..\\..\\src\\Other\\Other.csproj\" /></ItemGroup></Project>",
        });
        repo.Write(".autopilot/tasks/001-calc.md", "# Calculator\nAdd, subtract, multiply and divide.\n");
        return repo;
    }

    [Fact]
    public async Task With_scope_affected_the_checks_after_a_slice_run_only_the_picked_test_project()
    {
        using var repo = await ProjectWithTestsAsync();
        var world = new World();
        var log = new StringWriter();
        var pipeline = Pipeline(repo, world, log, "affected");
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.True(world.TestCommands.All(c => c.Contains("Calc.Tests", StringComparison.Ordinal)), log.ToString());
        Assert.Equal(4, world.TestCommands.Count);
        Assert.All(world.TestCommands, c => Assert.StartsWith("dotnet test \"tests/Calc.Tests/Calc.Tests.csproj\" ", c, StringComparison.Ordinal));
        Assert.All(world.TestCommands, c => Assert.Contains("--no-build", c, StringComparison.Ordinal));
        Assert.All(world.TestCommands, c => Assert.DoesNotContain("Other.Tests", c, StringComparison.Ordinal));
        Assert.Contains("gate scope: affected (1 of 2 test projects", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_scope_affected_a_flaky_test_is_run_again_alone_in_the_picked_project()
    {
        using var repo = await ProjectWithTestsAsync();
        var world = new World { FlakyAtSlice = 2 };
        var log = new StringWriter();
        var pipeline = Pipeline(repo, world, log, "affected");
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        var alone = Assert.Single(world.TestCommands, c => c.Contains("FullyQualifiedName", StringComparison.Ordinal));
        Assert.StartsWith("dotnet test \"tests/Calc.Tests/Calc.Tests.csproj\" ", alone, StringComparison.Ordinal);
        Assert.Contains("flaky, passed when run again alone: Calc.Tests.Slow1", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_scope_affected_a_docs_only_slice_runs_the_build_and_no_test()
    {
        using var repo = await ProjectWithTestsAsync();
        var world = new World { DocsOnly = true };
        var log = new StringWriter();
        var pipeline = Pipeline(repo, world, log, "affected");
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Empty(world.TestCommands);
        Assert.Contains("build", world.Events);
        Assert.Contains("tests skipped: only documentation changed", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_scope_full_a_docs_only_slice_still_runs_the_full_test_command()
    {
        using var repo = await ProjectWithTestsAsync();
        var world = new World { DocsOnly = true };
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(4, world.TestCommands.Count);
        Assert.All(world.TestCommands, c => Assert.StartsWith("dotnet test --logger trx", c, StringComparison.Ordinal));
        Assert.All(world.TestCommands, c => Assert.DoesNotContain(".csproj", c, StringComparison.Ordinal));
    }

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
    [InlineData(1, true, 1, ImplementOutcome.Published)] // the extra round (task 628) runs the full tests again, which the fake lets pass
    [InlineData(GateFactsCollector.MaxRetriedTests + 1, false, 0, ImplementOutcome.Rejected)]
    public async Task A_test_that_fails_twice_or_too_many_failures_get_one_extra_round_then_stop_the_plan(int failures, bool failsAgain, int runsAlone, ImplementOutcome outcome)
    {
        using var repo = await ProjectAsync();
        var world = new World { FlakyAtSlice = 2, FlakyCount = failures, FailsAgain = failsAgain };
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(runsAlone, world.Events.Count(e => e == "test alone"));
        if (outcome == ImplementOutcome.Rejected)
        {
            Assert.Contains("stopped at slice 2 of 4", result.Message, StringComparison.Ordinal);
            Assert.Contains("a test failed", File.ReadAllText(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), "slice-2-test.txt")), StringComparison.Ordinal);
        }
    }

    private static async Task<IReadOnlyList<string>> SubjectsAsync(TestRepo repo, string branch) =>
        (await repo.GitAsync("log", "--format=%B%x00", "main.." + branch)).Split('\0', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Reverse().ToList();

    [Fact]
    public async Task Each_implementer_step_of_a_slice_plan_is_stored_with_its_slice_number_and_the_slice_totals_add_its_tokens()
    {
        using var repo = await ProjectAsync();
        var workspaceFolder = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        try
        {
            var store = new Autopilot.Core.Runs.AgentRunStore(new Autopilot.Core.Workspace.Workspace(workspaceFolder), "demo");
            var world = new World();
            var pipeline = Pipeline(repo, world, new StringWriter());
            pipeline.AgentRunRecorder = new Autopilot.Core.Runs.AgentRunRecorder(store);
            Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

            var result = await pipeline.ImplementAsync("001", CancellationToken.None);

            Assert.Equal(ImplementOutcome.Published, result.Outcome);
            var runs = store.ForTask("001");
            var implementers = runs.Where(r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Builder).ToList();
            Assert.Equal([1, 2, 3, 4], implementers.Select(r => r.Slice));
            Assert.All(runs.Where(r => r.Role != Autopilot.Core.Runs.AgentRunRoles.Builder), r => Assert.Null(r.Slice));
            var slices = Autopilot.Core.Runs.AgentRunStore.SliceTotals(runs);
            Assert.Equal([1, 2, 3, 4], slices.Select(s => s.Slice));
            Assert.All(slices, s => Assert.Equal(new TokenUsage(100, 50, 10, 5), s.Totals.Usage));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(workspaceFolder, recursive: true); } catch (IOException) { }
        }
    }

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
            // The first line says what this slice did; the task title is in the body.
            Assert.StartsWith($"feat: {char.ToLowerInvariant(Titles[i][0])}{Titles[i][1..]}", commits[i], StringComparison.Ordinal);
            Assert.Contains("\nTask: Calculator", commits[i], StringComparison.Ordinal);
        }

        // The run log and the slot stage (the Pool page) show the current slice.
        Assert.Contains($"001: implementer, slice 2 of 4: {Titles[1]}", log.ToString(), StringComparison.Ordinal);
        Assert.Contains($"build, slice 3 of 4: {Titles[2]}", world.Stages);
        Assert.Single(world.Stages, s => s == "approve");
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
        Assert.Equal(["implementer 1", "build", "test", "implementer 2", "build", "test", "implementer 3", "build", "test", "implementer 3", "build", "test"], world.Events);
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
        // The retry starts from the last green commit (slice 2), not from the failed attempt's head (task 641).
        Assert.False(await repo.Git.IsAncestorAsync("autopilot/001-attempt-1", "autopilot/001"));
        Assert.True(await repo.Git.IsAncestorAsync("autopilot/001-attempt-1~1", "autopilot/001"));
        var files = await repo.GitAsync("ls-tree", "--name-only", "autopilot/001", "src/");
        Assert.Contains("src/Slice1.cs", files, StringComparison.Ordinal);
        Assert.Contains("src/Slice2.cs", files, StringComparison.Ordinal);
        Assert.Contains("src/Slice4.cs", files, StringComparison.Ordinal);
    }

    // ADR 0058: the failed check is recorded as red; a kept head with no failed check after the green commit is continued as it is.
    [Theory]
    [InlineData(true, false, true)]   // red recorded after green: start from green (as before)
    [InlineData(false, false, false)] // no red recorded: continue from the kept head
    [InlineData(false, true, false)]  // no green file either: the kept branch, unchanged
    public async Task A_retry_starts_from_green_only_when_a_check_failed_after_it(bool keepRed, bool dropGreen, bool fromGreen)
    {
        using var repo = await ProjectAsync();
        var world = new World { FailTestsAtSlice = 3 };
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);
        Assert.Equal(ImplementOutcome.Rejected, (await pipeline.ImplementAsync("001", CancellationToken.None)).Outcome);
        var runFolder = ProjectPaths.RunFolder(repo.Root, "001");
        Assert.True(File.Exists(Path.Combine(runFolder, AutopilotPipeline.RedCommitFileName)));
        if (!keepRed)
        {
            File.Delete(Path.Combine(runFolder, AutopilotPipeline.RedCommitFileName));
        }

        if (dropGreen)
        {
            File.Delete(Path.Combine(runFolder, AutopilotPipeline.GreenCommitFileName));
        }

        await repo.GitAsync("branch", "-m", "autopilot/001", "autopilot/001-attempt-1");
        world.FailTestsAtSlice = 0;
        var log = new StringWriter();
        var retried = await Pipeline(repo, world, log).ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, retried.Outcome);
        Assert.Equal(fromGreen, !await repo.Git.IsAncestorAsync("autopilot/001-attempt-1", "autopilot/001"));
        Assert.Equal(fromGreen, log.ToString().Contains("starting from the last green commit", StringComparison.Ordinal));
        Assert.Equal(!fromGreen && !dropGreen, log.ToString().Contains("no check failed after the green commit", StringComparison.Ordinal));
    }

    // Issue 582: red-commit.txt belongs to one attempt. The retry reads the rejected run's red commit to choose its start, then
    // the file is the retry's own: empty until a check fails on the retry's head.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_retry_does_not_keep_the_red_commit_of_the_rejected_run_and_writes_its_own_when_a_check_fails(bool failsAgain)
    {
        using var repo = await ProjectAsync();
        var world = new World { FailTestsAtSlice = 3 };
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);
        Assert.Equal(ImplementOutcome.Rejected, (await pipeline.ImplementAsync("001", CancellationToken.None)).Outcome);
        var red = Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), AutopilotPipeline.RedCommitFileName);
        var rejected = (await File.ReadAllTextAsync(red)).Trim();
        await repo.GitAsync("branch", "-m", "autopilot/001", "autopilot/001-attempt-1");
        world.FailTestsAtSlice = failsAgain ? 3 : 0;

        var retried = await Pipeline(repo, world, new StringWriter()).ImplementAsync("001", CancellationToken.None);

        if (!failsAgain)
        {
            Assert.Equal(ImplementOutcome.Published, retried.Outcome);
            Assert.False(File.Exists(red));
            return;
        }

        Assert.Equal(ImplementOutcome.Rejected, retried.Outcome);
        var current = (await File.ReadAllTextAsync(red)).Trim();
        Assert.Equal((await repo.GitAsync("rev-parse", "autopilot/001")).Trim(), current);
        Assert.NotEqual(rejected, current);
    }

    private const string NxDbError = "NX   Successfully ran targets lint, build\n\n NX   DB transaction error: SqliteFailure(Error { code: ConstraintViolation, extended_code: 787 }, Some(\"FOREIGN KEY constraint failed\"))\n";

    // Issue #858: Nx ran every task and then failed on its own database; that is not the change, so the check runs once more.
    [Fact]
    public async Task An_Nx_database_error_after_a_passing_build_is_retried_once_without_a_fix_round()
    {
        using var repo = await ProjectAsync();
        var world = new World { NxFailuresLeft = 1, NxOutput = NxDbError };
        var log = new StringWriter();
        var pipeline = Pipeline(repo, world, log);
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(4, world.Events.Count(e => e.StartsWith("implementer ", StringComparison.Ordinal)));
        Assert.Contains("infrastructure error, run once more", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_Nx_database_error_twice_fails_the_check_as_before_after_one_retry()
    {
        using var repo = await ProjectAsync();
        // Two failures in the first check (run and retry), two more in the check after the extra round.
        var world = new World { NxFailuresLeft = 4, NxOutput = NxDbError };
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Equal(1 + 2 + 2, world.Events.Count(e => e == "build"));
    }

    [Theory]
    [InlineData("NX   Ran targets lint, build\n NX   DB transaction error: SqliteFailure")]
    [InlineData("NX   Successfully ran targets lint, build\nerror CS1002: ; expected\n NX   DB transaction error: x")]
    [InlineData("error CS1002: ; expected")]
    public async Task A_failure_that_is_not_only_an_Nx_database_error_is_not_retried(string output)
    {
        using var repo = await ProjectAsync();
        var world = new World { NxFailuresLeft = 1, NxOutput = output };
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        // The extra round of the failed check ran: five implementer runs for four slices.
        Assert.Equal(5, world.Events.Count(e => e.StartsWith("implementer ", StringComparison.Ordinal)));
    }

    // Task 628: the pool runs the build and the tests when a slice ends; a failure gives the agent its output and one more round.
    [Theory]
    [InlineData(true, "error CS1002: ; expected")]
    [InlineData(false, "1 test failed: Calc.Tests.Divide")]
    public async Task A_slice_whose_build_or_tests_fail_gets_the_output_and_one_more_round_then_goes_on(bool build, string output)
    {
        using var repo = await ProjectAsync();
        var world = new World { ExtraRoundFixes = true, FailBuildAtSlice = build ? 2 : 0, FailTestsAtSlice = build ? 0 : 2 };
        var log = new StringWriter();
        var pipeline = Pipeline(repo, world, log);
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        var expected = build
            ? new[] { "implementer 2", "build", "implementer 2", "build", "test" }
            : ["implementer 2", "build", "test", "implementer 2", "build", "test"];
        Assert.Equal(expected, world.Events.SkipWhile(e => e != "implementer 2").TakeWhile(e => e != "implementer 3"));
        var extraPrompt = world.ImplementerPrompts.Single(p => p.Contains("command failed", StringComparison.Ordinal));
        Assert.Contains(build ? "The build command failed" : "The test command failed", extraPrompt, StringComparison.Ordinal);
        Assert.Contains(output, extraPrompt, StringComparison.Ordinal);
        Assert.Contains("Implement slice 2 of 4", extraPrompt, StringComparison.Ordinal);
        var commits = await SubjectsAsync(repo, "autopilot/001");
        Assert.Contains(AutopilotPipeline.SliceMarker("001", 2, 4), commits[1], StringComparison.Ordinal);
        Assert.Contains("one more round", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_slice_with_green_build_and_tests_gets_no_extra_round()
    {
        using var repo = await ProjectAsync();
        var world = new World();
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        Assert.Equal(ImplementOutcome.Published, (await pipeline.ImplementAsync("001", CancellationToken.None)).Outcome);

        Assert.Equal(4, world.Events.Count(e => e.StartsWith("implementer", StringComparison.Ordinal)));
        Assert.DoesNotContain(world.ImplementerPrompts, p => p.Contains("command failed", StringComparison.Ordinal));
    }

    // Task 637: a slice that is too big is split by the implementer instead of failing.
    [Fact]
    public async Task A_slice_that_is_too_big_is_split_by_the_implementer_the_plan_changes_and_the_re_plan_is_logged_on_the_task()
    {
        using var repo = await ProjectAsync();
        var world = new World { ReplanAtSlice = 2 };
        var log = new StringWriter();
        var pipeline = Pipeline(repo, world, log);
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        // Slice 2 runs twice (the second time as slice 2 of 3): the two new slices replace slice 2 and every later one, and the split round ran no build or tests.
        Assert.Equal(
        [
            "implementer 1", "build", "test",
            "implementer 2", "implementer 2", "build", "test",
            "implementer 3", "build", "test",
            "reviewer", "gate", "publish",
        ], world.Events);
        var commits = await SubjectsAsync(repo, "autopilot/001");
        Assert.Equal(3, commits.Count);
        Assert.Contains("slice 2 of 3: Subtract whole numbers, with its test", commits[1], StringComparison.Ordinal);
        Assert.Contains("slice 3 of 3: Subtract negative numbers, with its test", commits[2], StringComparison.Ordinal);
        var task = Assert.Single(world.TaskLog);
        Assert.Contains("re-planned at slice 2", task, StringComparison.Ordinal);
        Assert.Contains("The plan now has 3 slices", task, StringComparison.Ordinal);
        Assert.Contains("3. Subtract negative numbers, with its test", task, StringComparison.Ordinal);
        Assert.Contains("Subtract has two parts that each need a test", world.ImplementerPrompts.Last(p => p.Contains("Implement slice 2 of 3", StringComparison.Ordinal)), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), ReplannedSlices.FileName)));
    }

    [Fact]
    public async Task A_replan_that_makes_the_plan_too_long_or_is_a_layer_is_refused_and_the_slice_goes_on()
    {
        using var repo = await ProjectAsync();
        // 4 slices + 2 new ones that replace slice 3 and 4 = 6 is fine; replacing slice 1 with 6 new ones is not.
        var world = new World { ReplanAtSlice = 1 };
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        // The fake splits slice 1 into 2 new ones: 2 + 3 later = fine. Check the problem rule itself for too many slices.
        var tooMany = ReplannedSlices.Apply(Enumerable.Range(1, 4).Select(i => new TriageSlice("Slice " + i, "")).ToList(), 2,
            new SliceReplan("big", Enumerable.Range(1, 6).Select(i => new TriageSlice("Part " + i + " with its test", "")).ToList()));
        Assert.Null(tooMany.Plan);
        Assert.Contains("at most 6", tooMany.Problem, StringComparison.Ordinal);
        var layer = ReplannedSlices.Apply(Enumerable.Range(1, 3).Select(i => new TriageSlice("Slice " + i, "")).ToList(), 2,
            new SliceReplan("big", [new TriageSlice("API", ""), new TriageSlice("UI", "")]));
        Assert.Null(layer.Plan);
        var oneSlice = ReplannedSlices.Apply(Enumerable.Range(1, 3).Select(i => new TriageSlice("Slice " + i, "")).ToList(), 2,
            new SliceReplan("big", [new TriageSlice("Whole thing again", "")]));
        Assert.Null(oneSlice.Plan);
        Assert.NotNull(ReplannedSlices.Apply(Enumerable.Range(1, 3).Select(i => new TriageSlice("Slice " + i, "")).ToList(), 2,
            new SliceReplan("big", [new TriageSlice("Add with its test", ""), new TriageSlice("Subtract with its test", "")])).Plan);
        Assert.Equal(ImplementOutcome.Published, (await pipeline.ImplementAsync("001", CancellationToken.None)).Outcome);
    }

    // Task 637: a slice that ran out of time is committed as not finished, and the next attempt continues it.
    [Fact]
    public async Task A_slice_that_runs_out_of_time_is_committed_as_not_finished_and_the_next_attempt_continues_it()
    {
        using var repo = await ProjectAsync();
        var world = new World { TimeoutAtSlice = 3 };
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var first = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Failed, first.Outcome);
        Assert.True(AgentTimeout.IsTimeout(first.Message), first.Message);
        var commits = await SubjectsAsync(repo, "autopilot/001");
        Assert.Contains("not finished", commits[^1], StringComparison.Ordinal);
        Assert.Contains("src/Slice3.cs", await repo.GitAsync("ls-tree", "-r", "--name-only", "autopilot/001"), StringComparison.Ordinal);

        // The pool sets the failed branch aside; the retry goes on at slice 3 from the not finished work.
        await repo.GitAsync("branch", "-m", "autopilot/001", "autopilot/001-attempt-1");
        world.Events.Clear();
        var retried = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, retried.Outcome);
        Assert.Equal("implementer 3", world.Events[0]);
        Assert.DoesNotContain("implementer 1", world.Events);
        Assert.DoesNotContain("implementer 2", world.Events);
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

    // Task 693: a slice with nothing left to do counts as done when the implementer says so with evidence and the checks pass.
    private static object AlreadyDone(string file = "src/Calc.cs", int line = 1) => new
    {
        summary = "Nothing to change.",
        testsThatProveIt = Array.Empty<string>(),
        doubts = Array.Empty<string>(),
        alreadyDone = new { reason = "an earlier slice already did this", evidence = new[] { new { file, line, text = "the class" } } },
    };

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task A_slice_with_no_changes_and_evidence_and_passing_checks_is_done_and_the_plan_goes_on(int slice)
    {
        using var repo = await ProjectAsync();
        var world = new World { WritesNothingAtSlice = slice, NoChangeAnswer = AlreadyDone() };
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        var expected = new List<string>();
        for (var n = 1; n <= 4; n++)
        {
            expected.AddRange([$"implementer {n}", "build", "test"]);
        }

        expected.AddRange(["reviewer", "gate", "publish"]);
        Assert.Equal(expected, world.Events);
        var commits = await SubjectsAsync(repo, "autopilot/001");
        var marked = Assert.Single(commits, c => c.Contains(AutopilotPipeline.SliceMarker("001", slice, 4), StringComparison.Ordinal));
        Assert.Contains("Already done by an earlier slice, no changes: src/Calc.cs:1", marked, StringComparison.Ordinal);
        Assert.Contains(world.TaskLog, l => l.Contains($"Slice {slice} of 4 done without changes", StringComparison.Ordinal));
        Assert.DoesNotContain($"src/Slice{slice}.cs", await repo.GitAsync("ls-tree", "--name-only", "autopilot/001", "src/"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_slice_with_no_changes_whose_check_fails_gets_one_more_round_then_stops_with_the_reason()
    {
        using var repo = await ProjectAsync();
        var world = new World { BreakTestsAtNoChange = true, WritesNothingAtSlice = 3, NoChangeAnswer = AlreadyDone() };
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains("stopped at slice 3 of 4", result.Message, StringComparison.Ordinal);
        Assert.Contains("also after one more round", result.Message, StringComparison.Ordinal);
        Assert.Contains("an earlier slice already did this", result.Message, StringComparison.Ordinal);
        Assert.Equal(2, world.Events.Count(e => e == "implementer 3"));
        Assert.DoesNotContain("implementer 4", world.Events);
        Assert.DoesNotContain("publish", world.Events);
    }

    [Fact]
    public async Task A_slice_with_no_changes_and_no_claim_stops_and_the_park_reason_has_what_the_implementer_said()
    {
        using var repo = await ProjectAsync();
        var world = new World
        {
            WritesNothingAtSlice = 3,
            NoChangeAnswer = new { summary = "The secret host is already fixed.", testsThatProveIt = Array.Empty<string>(), doubts = new[] { "no test names it" } },
        };
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains("made no changes; its reason: The secret host is already fixed. no test names it", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("implementer 4", world.Events);
    }

    [Theory]
    [InlineData("src/Missing.cs", 1, "does not exist")]
    [InlineData("src/Calc.cs", 99, "has no line 99")]
    [InlineData("../outside.txt", 1, "is not a file of the repository")]
    [InlineData(".git/config", 1, "is not a file of the repository")]
    public async Task A_claim_whose_evidence_does_not_check_out_is_not_taken(string file, int line, string problem)
    {
        using var repo = await ProjectAsync();
        var world = new World { WritesNothingAtSlice = 2, NoChangeAnswer = AlreadyDone(file, line) };
        var pipeline = Pipeline(repo, world, new StringWriter());
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains("evidence did not check out", result.Message, StringComparison.Ordinal);
        Assert.Contains(problem, result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("implementer 3", world.Events);
    }

    [Fact]
    public void An_already_done_answer_needs_a_reason_and_at_least_one_complete_evidence_entry()
    {
        static AgentRunResult Run(object alreadyDone) => FakeAgentRunner.Answer(new { summary = "s", testsThatProveIt = Array.Empty<string>(), doubts = Array.Empty<string>(), alreadyDone });

        Assert.True(OutputParser.TryParseAlreadyDone(Run(new { reason = "r", evidence = new object[] { new { file = "a.cs", line = 3 }, new { file = "b.cs", line = 0 }, new { line = 2 } } }), out var ok));
        var entry = Assert.Single(ok!.Evidence);
        Assert.Equal(("a.cs", 3), (entry.File, entry.Line));
        Assert.False(OutputParser.TryParseAlreadyDone(Run(new { reason = " ", evidence = new[] { new { file = "a.cs", line = 3 } } }), out _));
        Assert.False(OutputParser.TryParseAlreadyDone(Run(new { reason = "r", evidence = new[] { new { file = "a.cs", line = 0 } } }), out _));
        Assert.False(OutputParser.TryParseAlreadyDone(FakeAgentRunner.Answer(new { summary = "s", testsThatProveIt = Array.Empty<string>(), doubts = Array.Empty<string>() }), out _));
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
