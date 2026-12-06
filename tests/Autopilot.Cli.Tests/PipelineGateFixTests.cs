using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;

namespace Autopilot.Cli.Tests;

/// <summary>Task 641: a failed gate gets one fix round on the same branch instead of a whole new attempt.</summary>
[Trait("Category", "E2E")]
public sealed class PipelineGateFixTests
{
    private sealed class World
    {
        public List<string> Events { get; } = [];
        public List<string> ImplementerPrompts { get; } = [];

        /// <summary>The reviewer asks for changes this many times (its first answers).</summary>
        public int ReviewerRequestsChanges { get; set; }

        /// <summary>The gate reports failing tests until the implementer has run this many more times.</summary>
        public int TestsFailUntilImplementerRun { get; set; }

        /// <summary>The gate reports a size failure (it can never be fixed in a round).</summary>
        public bool SizeFails { get; set; }

        /// <summary>The reviewer's answer: blocking findings and notes.</summary>
        public object[] Findings { get; set; } = [PipelineTests.NegativeCaseFinding];
        public string[] Notes { get; set; } = [];

        public int ImplementerRuns { get; set; }
        public int ReviewerRuns { get; set; }
        public bool FixChangesNothing { get; set; }
        public int MaxFixRounds { get; set; } = FixRoundCap.Default;
        public StringWriter Log { get; } = new();

        /// <summary>The task has one acceptance test; the reviewer reports it passed from this reviewer run on, else not covered.</summary>
        public int AcceptanceCoveredFromReviewerRun { get; set; }
    }

    private const string AcceptanceTest = "Add(2, 3) returns 5";
    private const string AcceptanceTestName = "Adds_two_and_three";

    private sealed class Facts(World world) : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct)
        {
            world.Events.Add("gate");
            var testsFail = world.ImplementerRuns < world.TestsFailUntilImplementerRun;
            return Task.FromResult(new GateInput([], new TestFacts(true, !testsFail, 1, 2, 0, testsFail ? "FAILED Calc.Tests.Add: expected 5 but got 4" : "ok"), evidence));
        }
    }

    private static GateDecision Decide(World world, GateInput input)
    {
        var findings = new List<GateFinding>();
        if (world.SizeFails)
        {
            findings.Add(new("scope.files", "Too many files changed."));
        }

        if (!input.Tests.TestsSucceeded)
        {
            findings.Add(new("tests.pass", "Tests failed on a clean checkout of the branch. See the gate log."));
        }

        if (input.Evidence.Review?.Verdict != ReviewVerdict.Approve)
        {
            findings.Add(new("evidence.review", $"The reviewer said {input.Evidence.Review?.Verdict}, not Approve."));
        }

        return new GateDecision(findings.Count == 0 ? GateOutcome.Passed : GateOutcome.Rejected, findings);
    }

    private static async Task<(TestRepo Repo, AutopilotPipeline Pipeline, World World, Autopilot.Core.Runs.AgentRunStore Store)> SetupAsync(World world)
    {
        var repo = await PipelineTests.CreateProjectAsync();
        if (world.AcceptanceCoveredFromReviewerRun > 0)
        {
            repo.Write(".autopilot/tasks/001-add.md", $"# Add numbers\nCalc.Add(a, b) should return a + b.\n\n## Acceptance tests\n\n- {AcceptanceTest}\n");
        }

        var runner = new FakeAgentRunner((request, _) =>
        {
            switch (request.Role)
            {
                case AgentRole.Triage:
                    return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Small and clear.", acceptanceCriteria = new[] { "Add(2, 3) returns 5" }, risk = "low" });
                case AgentRole.Implementer:
                    world.ImplementerRuns++;
                    world.ImplementerPrompts.Add(request.Prompt);
                    world.Events.Add("implementer " + world.ImplementerRuns);
                    if (world.ImplementerRuns == 1 || !world.FixChangesNothing)
                    {
                        Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "tests"));
                        File.AppendAllText(Path.Combine(request.WorkingDirectory, "tests", "CalcTests.cs"), $"// run {world.ImplementerRuns}\n");
                        File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", "Calc.cs"), $"public static class Calc {{ /* {world.ImplementerRuns} */ }}\n");
                        if (world.AcceptanceCoveredFromReviewerRun > 0 && world.ImplementerRuns > 1)
                        {
                            // The fix round adds the test that proves the acceptance test.
                            File.AppendAllText(Path.Combine(request.WorkingDirectory, "tests", "CalcTests.cs"), $"// {AcceptanceTestName}\n");
                        }
                    }

                    return FakeAgentRunner.Answer(new { summary = "Done.", testsThatProveIt = new[] { "CalcTests.Add" }, doubts = Array.Empty<string>() });
                default:
                    world.ReviewerRuns++;
                    world.Events.Add("reviewer " + world.ReviewerRuns);
                    if (world.AcceptanceCoveredFromReviewerRun > 0)
                    {
                        var covered = world.ReviewerRuns >= world.AcceptanceCoveredFromReviewerRun;
                        var results = new[] { new { acceptanceTest = AcceptanceTest, status = covered ? "passed" : "not-covered", detail = covered ? $"CalcTests.{AcceptanceTestName}" : "no test for it" } };
                        return FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>(), notes = world.Notes, acceptanceTestResults = results });
                    }

                    return world.ReviewerRuns <= world.ReviewerRequestsChanges
                        ? FakeAgentRunner.Answer(new { verdict = "request-changes", findings = world.Findings, notes = world.Notes })
                        : FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>(), notes = world.Notes });
            }
        });
        var workspace = new Autopilot.Core.Workspace.Workspace(Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]));
        var store = new Autopilot.Core.Runs.AgentRunStore(workspace, "demo");
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = PipelineTests.Config,
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = new Facts(world),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (input, _) => Decide(world, input),
            MaxFixRounds = world.MaxFixRounds,
            Log = world.Log,
        })
        {
            AgentRunRecorder = new Autopilot.Core.Runs.AgentRunRecorder(store),
        };
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);
        return (repo, pipeline, world, store);
    }

    [Fact]
    public async Task A_reviewer_request_for_changes_gives_one_fix_round_and_a_passed_gate_without_a_new_attempt()
    {
        var (repo, pipeline, world, store) = await SetupAsync(new World { ReviewerRequestsChanges = 2 });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        // The review step has its own two rounds; the reviewer still asks for changes after the second, so the gate's fix round is the third implementer run.
        Assert.Equal(["implementer 1", "reviewer 1", "implementer 2", "reviewer 2", "gate", "implementer 3", "reviewer 3", "gate"], world.Events);
        Assert.Contains("tests/CalcTests.cs:1: add a negative case", world.ImplementerPrompts[2], StringComparison.Ordinal);
        var gate = store.ForTask("001").Last(r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Gate);
        Assert.Equal("fixed-after-review", gate.Outcome);
        Assert.Equal("1 round", gate.Details);
        Assert.Single(store.ForTask("001"), r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Gate);
    }

    [Fact]
    public async Task A_test_failure_at_the_gate_gives_a_fix_round_with_the_failing_output_and_the_reviewer_is_not_run_again()
    {
        var (repo, pipeline, world, store) = await SetupAsync(new World { TestsFailUntilImplementerRun = 2 });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(["implementer 1", "reviewer 1", "gate", "implementer 2", "gate"], world.Events);
        Assert.Contains("The test command failed", world.ImplementerPrompts[1], StringComparison.Ordinal);
        Assert.Contains("expected 5 but got 4", world.ImplementerPrompts[1], StringComparison.Ordinal);
        Assert.Equal("fixed-after-tests", store.ForTask("001").Single(r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Gate).Outcome);
    }

    [Fact]
    public async Task A_size_failure_still_ends_the_attempt_without_a_fix_round()
    {
        var (repo, pipeline, world, _) = await SetupAsync(new World { SizeFails = true });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Equal(["implementer 1", "reviewer 1", "gate"], world.Events);
    }

    [Fact]
    public async Task A_size_failure_next_to_a_review_request_is_not_fixed_either()
    {
        var (repo, pipeline, world, _) = await SetupAsync(new World { SizeFails = true, ReviewerRequestsChanges = 2 });
        using var _ = repo;

        Assert.Equal(ImplementOutcome.Rejected, (await pipeline.ImplementAsync("001", CancellationToken.None)).Outcome);

        Assert.Equal(["implementer 1", "reviewer 1", "implementer 2", "reviewer 2", "gate"], world.Events);
    }

    [Fact]
    public async Task After_the_fix_round_the_gate_decides_as_before()
    {
        var (repo, pipeline, world, store) = await SetupAsync(new World { ReviewerRequestsChanges = 3 });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Equal(["implementer 1", "reviewer 1", "implementer 2", "reviewer 2", "gate", "implementer 3", "reviewer 3", "gate"], world.Events);
        Assert.Equal("rejected-after-fix", store.ForTask("001").Single(r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Gate).Outcome);
    }

    [Fact]
    public async Task A_reviewer_that_keeps_asking_for_changes_stops_at_the_round_cap_across_review_and_gate()
    {
        var (repo, pipeline, world, _) = await SetupAsync(new World { ReviewerRequestsChanges = 10, MaxFixRounds = 1 });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        // One implementer run plus exactly one fix round (the review step's); the gate starts none.
        Assert.Equal(["implementer 1", "reviewer 1", "implementer 2", "reviewer 2", "gate"], world.Events);
        Assert.Contains("round cap (1)", world.Log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cap_of_two_allows_one_review_fix_round_and_one_gate_fix_round()
    {
        var (repo, pipeline, world, _) = await SetupAsync(new World { ReviewerRequestsChanges = 10, MaxFixRounds = 2 });
        using var _ = repo;

        await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(3, world.ImplementerRuns);
    }

    [Fact]
    public async Task The_default_cap_keeps_the_fix_rounds_of_the_shipped_pipelines()
    {
        Assert.Equal(3, FixRoundCap.Default);
        var (repo, pipeline, world, _) = await SetupAsync(new World { ReviewerRequestsChanges = 10 });
        using var _ = repo;

        await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(3, world.ImplementerRuns);
        Assert.DoesNotContain("round cap", world.Log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_round_cap_reason_goes_to_the_last_record_of_review_rounds_json_only_when_the_file_exists()
    {
        var folder = Directory.CreateTempSubdirectory("round-cap").FullName;
        try
        {
            await FixRoundCap.WriteReasonAsync(folder, 3, CancellationToken.None);
            Assert.False(File.Exists(Path.Combine(folder, "review-rounds.json")));

            File.WriteAllText(Path.Combine(folder, "review-rounds.json"), "[{\"round\":1},{\"round\":2}]");
            await FixRoundCap.WriteReasonAsync(folder, 3, CancellationToken.None);

            var records = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(folder, "review-rounds.json")))!.AsArray();
            Assert.Null(records[0]!["stopReason"]);
            Assert.Equal("round cap (3)", (string?)records[1]!["stopReason"]);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task A_fix_round_that_changes_nothing_does_not_run_the_gate_again()
    {
        var (repo, pipeline, world, _) = await SetupAsync(new World { ReviewerRequestsChanges = 2, FixChangesNothing = true });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Equal(["implementer 1", "reviewer 1", "implementer 2", "reviewer 2", "gate", "implementer 3"], world.Events);
    }

    [Fact]
    public async Task A_non_blocking_note_does_not_block_and_goes_into_the_draft()
    {
        var world = new World { ReviewerRequestsChanges = 0, Notes = ["src/Calc.cs: a more telling name would help"] };
        var (repo, pipeline, _, _) = await SetupAsync(world);
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(["implementer 1", "reviewer 1", "gate"], world.Events);
        var draft = Directory.EnumerateFiles(repo.Root, "PULL_REQUEST.md", SearchOption.AllDirectories).First();
        Assert.Contains("a more telling name would help", File.ReadAllText(draft), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_attempt_starts_from_the_last_green_commit_of_the_kept_branch()
    {
        var world = new World { ReviewerRequestsChanges = 3 };
        var (repo, pipeline, _, _) = await SetupAsync(world);
        using var _ = repo;
        // Run 1 is green at the gate (tests pass) but rejected on review twice: its gate head is the green commit.
        Assert.Equal(ImplementOutcome.Rejected, (await pipeline.ImplementAsync("001", CancellationToken.None)).Outcome);
        var runFolder = ProjectPaths.RunFolder(repo.Root, "001");
        var green = (await File.ReadAllTextAsync(Path.Combine(runFolder, AutopilotPipeline.GreenCommitFileName))).Trim();
        // After the green commit the agent of a later round broke things on the kept branch.
        var branch = "autopilot/001";
        await repo.GitAsync("branch", "-m", branch, branch + "-attempt-1");
        var wt = Path.Combine(repo.WorktreeRoot, "scratch");
        await repo.GitAsync("worktree", "add", wt, branch + "-attempt-1");
        File.WriteAllText(Path.Combine(wt, "src", "Broken.cs"), "this does not compile\n");
        await repo.GitAsync("-C", wt, "add", "-A");
        await repo.GitAsync("-C", wt, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-m", "broken after green");
        await repo.GitAsync("worktree", "remove", "--force", wt);
        world.ReviewerRuns = 100; // approve from now on

        var retried = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, retried.Outcome);
        var files = await repo.GitAsync("ls-tree", "-r", "--name-only", branch);
        Assert.DoesNotContain("src/Broken.cs", files, StringComparison.Ordinal);
        Assert.True(await repo.Git.IsAncestorAsync(green, branch));
        // The kept branch still has the broken commit.
        Assert.Contains("src/Broken.cs", await repo.GitAsync("ls-tree", "-r", "--name-only", branch + "-attempt-1"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_acceptance_test_not_covered_after_a_passed_gate_gets_a_fix_round_instead_of_a_refused_publish()
    {
        // Task 768: the gate passed, then publishing refused two "not covered" acceptance tests and the task started over.
        var (repo, pipeline, world, store) = await SetupAsync(new World { AcceptanceCoveredFromReviewerRun = 2 });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(["implementer 1", "reviewer 1", "gate", "implementer 2", "reviewer 2", "gate"], world.Events);
        Assert.Contains($"Acceptance test not-covered: {AcceptanceTest}", world.ImplementerPrompts[1], StringComparison.Ordinal);
        var gate = Assert.Single(store.ForTask("001"), r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Gate);
        Assert.Equal("fixed-after-acceptance", gate.Outcome);
    }

    [Fact]
    public async Task An_acceptance_test_still_not_covered_after_its_round_is_refused_at_publishing_as_before()
    {
        var (repo, pipeline, world, _) = await SetupAsync(new World { AcceptanceCoveredFromReviewerRun = 100 });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Failed, result.Outcome);
        Assert.Contains("not-covered: " + AcceptanceTest, result.Message, StringComparison.Ordinal);
        // One fix round only, then the gate decides and publishing refuses as before.
        Assert.Equal(["implementer 1", "reviewer 1", "gate", "implementer 2", "reviewer 2", "gate"], world.Events);
    }

    [Fact]
    public void Classify_gives_a_passed_gate_a_round_only_for_acceptance_gaps()
    {
        var passed = new GateDecision(GateOutcome.Passed, []);

        var fix = GateFix.Classify(passed, null, ["Acceptance test not-covered: a"]);

        Assert.NotNull(fix);
        Assert.True(fix.HasAcceptanceGaps);
        Assert.Null(fix.FailedCheck);
        Assert.Null(GateFix.Classify(passed, null, []));
        Assert.Equal(["Acceptance test not-covered: b (no test)", "Acceptance test failed: c"],
            GateFix.GapsOf([new AtResult("a", AtStatus.Passed, "T"), new AtResult("b", AtStatus.NotCovered, "no test"), new AtResult("c", AtStatus.Failed, null), new AtResult("d", AtStatus.Manual, "by hand")]));
    }

    [Fact]
    public void Classify_fixes_review_and_tests_only()
    {
        var review = new ReviewResult(ReviewVerdict.RequestChanges, ["x"]);
        GateDecision Rejected(params string[] rules) => new(GateOutcome.Rejected, [.. rules.Select(r => new GateFinding(r, "m"))]);

        Assert.True(GateFix.Classify(Rejected("evidence.review"), review)!.Review);
        Assert.Equal("test", GateFix.Classify(Rejected("tests.pass"), null)!.FailedCheck);
        Assert.Equal("build", GateFix.Classify(Rejected("tests.build"), null)!.FailedCheck);
        Assert.NotNull(GateFix.Classify(Rejected("evidence.review", "tests.pass"), review));
        Assert.Null(GateFix.Classify(Rejected("scope.files"), null));
        Assert.Null(GateFix.Classify(Rejected("paths.risk"), null));
        Assert.Null(GateFix.Classify(Rejected("tests.pass", "scope.files"), null));
        Assert.Null(GateFix.Classify(Rejected("evidence.review"), null));
        Assert.Null(GateFix.Classify(new GateDecision(GateOutcome.Passed, []), null));
    }
}
