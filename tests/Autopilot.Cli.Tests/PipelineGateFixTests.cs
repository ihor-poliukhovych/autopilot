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

        /// <summary>The base fails this test; while the branch's tests fail, it fails it and one of its own.</summary>
        public string? BaseFailure { get; set; }

        /// <summary>The gate reports a size failure (it can never be fixed in a round).</summary>
        public bool SizeFails { get; set; }

        /// <summary>The reviewer's answer: blocking findings and notes.</summary>
        public object[] Findings { get; set; } = [PipelineTests.NegativeCaseFinding];
        public string[] Notes { get; set; } = [];

        public int ImplementerRuns { get; set; }
        public int ReviewerRuns { get; set; }
        public bool FixChangesNothing { get; set; }
        public int MaxFixRounds { get; set; } = FixRoundCap.Default;

        /// <summary>These implementer runs (after the first) change no file.</summary>
        public HashSet<int> NoChangeRuns { get; } = [];

        /// <summary>ADR 0237: an unchanged fix round is run once more with the finding first.</summary>
        public bool RerunUnchangedFix { get; set; }

        /// <summary>From this implementer run on, the implementer says in <c>notFixed</c> that it could not fix what it was given.</summary>
        public int SaysNotFixedFromImplementerRun { get; set; } = int.MaxValue;

        /// <summary>The gate's branch test run is cut off this many times (its first runs): 5929 tests on the base, 5208 counted.</summary>
        public int CutOffGates { get; set; }

        /// <summary>How long the gate waited for another task's build and test of the same base.</summary>
        public TimeSpan Waited { get; set; }

        /// <summary>The real merge gate decides instead of the short one of these tests.</summary>
        public bool RealGate { get; set; }

        /// <summary>The short gate passes with a tests.count warning of this text.</summary>
        public string? GateWarning { get; set; }
        public int Gates { get; set; }

        /// <summary>The branch of the one defined release "A"; null defines no release. The run's base is the project's.</summary>
        public string? ReleaseBranch { get; set; }

        /// <summary>The task carries the label of release "A".</summary>
        public bool TaskInRelease { get; set; }
        public List<(string Id, DateTimeOffset Started, TimeSpan Waited)> Waits { get; } = [];
        public StringWriter Log { get; } = new();

        /// <summary>The task has one acceptance test; the reviewer reports it passed from this reviewer run on, else not covered.</summary>
        public int AcceptanceCoveredFromReviewerRun { get; set; }

        /// <summary>When set, the first implementer run writes the test but names none; a later round names this test as passed.</summary>
        public string? FixRoundNamesTest { get; set; }

        /// <summary>What publishes after the local publisher; null publishes locally only.</summary>
        public IPublisher? Remote { get; set; }

        /// <summary>The clock of the pipeline's options; null is the real one.</summary>
        public TimeProvider? Clock { get; set; }
    }

    private const string AcceptanceTest = "Add(2, 3) returns 5";
    private const string AcceptanceTestName = "Adds_two_and_three";

    private sealed class Facts(World world) : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct)
        {
            world.Events.Add("gate");
            if (++world.Gates <= world.CutOffGates)
            {
                return Task.FromResult(new GateInput([], new TestFacts(true, false, 5929, 5208, 0, "the test process ended") { TestsCutOff = true }, evidence));
            }

            var testsFail = world.ImplementerRuns < world.TestsFailUntilImplementerRun;
            var facts = new TestFacts(true, !testsFail, 1, 2, 0, testsFail ? "FAILED Calc.Tests.Add: expected 5 but got 4" : "ok");
            if (world.Waited > TimeSpan.Zero)
            {
                facts = facts with { Waited = world.Waited, WaitStarted = WaitStarted };
            }

            if (world.BaseFailure is { } onBase)
            {
                facts = facts with
                {
                    Log = $"FAILED {onBase}\n{facts.Log}",
                    FailedTestsBefore = [onBase],
                    FailedTestsAfter = testsFail ? [onBase, "Calc.Tests.Add"] : [onBase],
                    TestsSucceeded = false,
                };
            }

            return Task.FromResult(new GateInput([], facts, evidence));
        }
    }

    private static readonly DateTimeOffset WaitStarted = new(2026, 12, 6, 11, 2, 0, TimeSpan.Zero);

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

        return new GateDecision(findings.Count == 0 ? GateOutcome.Passed : GateOutcome.Rejected, findings)
        {
            Warnings = world.GateWarning is { } warning ? [new GateFinding("tests.count", warning)] : [],
        };
    }

    private static async Task<(TestRepo Repo, AutopilotPipeline Pipeline, World World, Autopilot.Core.Runs.AgentRunStore Store)> SetupAsync(World world)
    {
        var repo = await PipelineTests.CreateProjectAsync();
        if (world.AcceptanceCoveredFromReviewerRun > 0)
        {
            repo.Write(".autopilot/tasks/001-add.md", $"# Add numbers\nCalc.Add(a, b) should return a + b.\n\n## Acceptance tests\n\n- {AcceptanceTest}\n");
        }

        if (world.TaskInRelease)
        {
            repo.Write(".autopilot/tasks/001-add.md", "# Add numbers\nLabels: release:A\nCalc.Add(a, b) should return a + b.\n");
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
                    if (world.ImplementerRuns == 1 || !(world.FixChangesNothing || world.NoChangeRuns.Contains(world.ImplementerRuns)))
                    {
                        Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "tests"));
                        File.AppendAllText(Path.Combine(request.WorkingDirectory, "tests", "CalcTests.cs"), $"// run {world.ImplementerRuns}\n");
                        File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", "Calc.cs"), $"public static class Calc {{ /* {world.ImplementerRuns} */ }}\n");
                        if (world.FixRoundNamesTest is not null && world.ImplementerRuns == 1)
                        {
                            File.AppendAllText(Path.Combine(request.WorkingDirectory, "tests", "CalcTests.cs"), $"// {AcceptanceTestName}\n");
                        }

                        if (world.AcceptanceCoveredFromReviewerRun > 0 && world.ImplementerRuns > 1)
                        {
                            // The fix round adds the test that proves the acceptance test.
                            File.AppendAllText(Path.Combine(request.WorkingDirectory, "tests", "CalcTests.cs"), $"// {AcceptanceTestName}\n");
                        }
                    }

                    if (world.FixRoundNamesTest is { } named && world.ImplementerRuns > 1)
                    {
                        return FakeAgentRunner.Answer(new
                        {
                            summary = "Done.",
                            testsThatProveIt = new[] { named },
                            doubts = Array.Empty<string>(),
                            acceptanceTestResults = new[] { new { acceptanceTest = AcceptanceTest, status = "passed", detail = named } },
                        });
                    }

                    return world.ImplementerRuns >= world.SaysNotFixedFromImplementerRun
                        ? FakeAgentRunner.Answer(new { summary = "I did not fix the finding.", testsThatProveIt = Array.Empty<string>(), doubts = Array.Empty<string>(), notFixed = new[] { "the duplicate record is still there: git rm was refused" } })
                        : FakeAgentRunner.Answer(new { summary = "Done.", testsThatProveIt = new[] { "CalcTests.Add" }, doubts = Array.Empty<string>() });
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
            Config = world.ReleaseBranch is { } releaseBranch
                ? PipelineTests.Config with { Releases = new ReleasesConfig { Items = [new ReleaseConfig { Name = "A", Branch = releaseBranch, State = ReleaseStates.Current }] } }
                : PipelineTests.Config,
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = world.Remote is { } remote ? new LocalThenRemotePublisher(new LocalPublisher(repo.Root), remote) : new LocalPublisher(repo.Root),
            Clock = world.Clock,
            Git = repo.Git,
            Facts = new Facts(world),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (input, config) => world.RealGate ? MergeGate.Evaluate(input, config) : Decide(world, input),
            MaxFixRounds = world.MaxFixRounds,
            RerunUnchangedFix = world.RerunUnchangedFix,
            Log = world.Log,
        })
        {
            AgentRunRecorder = new Autopilot.Core.Runs.AgentRunRecorder(store),
            GateWaited = (id, started, waited) => world.Waits.Add((id, started, waited)),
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
        // The review step has its own two rounds; the reviewer still asks for changes after the second, so the gate's fix round is the
        // third implementer run. The gate builds and tests once, on the head the reviewer approved (ADR 0052).
        Assert.Equal(["implementer 1", "reviewer 1", "implementer 2", "reviewer 2", "implementer 3", "reviewer 3", "gate"], world.Events);
        Assert.Contains("tests/CalcTests.cs:1: add a negative case", world.ImplementerPrompts[2], StringComparison.Ordinal);
        var gate = store.ForTask("001").Last(r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Approve);
        Assert.Equal("fixed-after-review", gate.Outcome);
        Assert.Equal("1 round", gate.Details);
        Assert.Single(store.ForTask("001"), r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Approve);
    }

    [Fact]
    public async Task A_test_failure_at_the_gate_gives_a_fix_round_with_the_failing_output_and_the_reviewer_reads_the_fix()
    {
        var (repo, pipeline, world, store) = await SetupAsync(new World { TestsFailUntilImplementerRun = 2 });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(["implementer 1", "reviewer 1", "gate", "implementer 2", "reviewer 2", "gate"], world.Events);
        Assert.Contains("The test command failed", world.ImplementerPrompts[1], StringComparison.Ordinal);
        Assert.Contains("expected 5 but got 4", world.ImplementerPrompts[1], StringComparison.Ordinal);
        Assert.Equal("fixed-after-tests", store.ForTask("001").Single(r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Approve).Outcome);
    }

    [Fact]
    public async Task The_fix_round_gets_only_the_failures_the_base_does_not_have()
    {
        var (repo, pipeline, world, _) = await SetupAsync(new World { TestsFailUntilImplementerRun = 2, BaseFailure = "Old.Tests.AlreadyBroken", RealGate = true });
        using var _ = repo;

        await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(["implementer 1", "reviewer 1", "gate", "implementer 2", "reviewer 2", "gate"], world.Events);
        Assert.Contains("Calc.Tests.Add", world.ImplementerPrompts[1], StringComparison.Ordinal);
        Assert.DoesNotContain("Old.Tests.AlreadyBroken", world.ImplementerPrompts[1], StringComparison.Ordinal);
        Assert.Contains("out of scope", world.ImplementerPrompts[1], StringComparison.Ordinal);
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

        Assert.Equal(["implementer 1", "reviewer 1", "implementer 2", "reviewer 2"], world.Events);
    }

    [Fact]
    public async Task After_the_fix_round_the_gate_decides_as_before()
    {
        var (repo, pipeline, world, store) = await SetupAsync(new World { ReviewerRequestsChanges = 3 });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Equal(["implementer 1", "reviewer 1", "implementer 2", "reviewer 2", "implementer 3", "reviewer 3"], world.Events);
        Assert.Equal("rejected-after-fix", store.ForTask("001").Single(r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Approve).Outcome);
    }

    [Fact]
    public async Task A_reviewer_that_keeps_asking_for_changes_stops_at_the_round_cap_across_review_and_gate()
    {
        var (repo, pipeline, world, _) = await SetupAsync(new World { ReviewerRequestsChanges = 10, MaxFixRounds = 1 });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        // One implementer run plus exactly one fix round (the review step's); the gate starts none.
        Assert.Equal(["implementer 1", "reviewer 1", "implementer 2", "reviewer 2"], world.Events);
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
    public async Task A_fix_round_that_changes_nothing_leaves_the_finding_to_a_person_without_reviewer_gate_or_another_round()
    {
        // Task 762: the head did not change, so the reviewer's finding is still open. Reading it again, the gate and a third
        // implementer run would only repeat it.
        var (repo, pipeline, world, _) = await SetupAsync(new World { ReviewerRequestsChanges = 2, FixChangesNothing = true });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Equal(["implementer 1", "reviewer 1", "implementer 2"], world.Events);
        Assert.Equal("The reviewer's finding is still open and the fix round did not change the branch. Another round would repeat it, so a person decides.", result.PersonReason);
        Assert.Contains("add a negative case", result.Message, StringComparison.Ordinal);
        Assert.Contains("finding still open after a fix round", world.Log.ToString(), StringComparison.Ordinal);
        var rejected = File.ReadAllText(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), "REJECTED.md"));
        Assert.Contains("a person decides", rejected, StringComparison.Ordinal);
        Assert.Contains("add a negative case", rejected, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_finding_the_review_step_s_fix_round_ignored_is_fixed_by_one_rerun_without_a_person()
    {
        // ADR 0237: "test X is missing" was ignored by implementer 2; the rerun quotes it first and fixes it.
        var (repo, pipeline, world, _) = await SetupAsync(new World { ReviewerRequestsChanges = 1, RerunUnchangedFix = true, NoChangeRuns = { 2 } });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(["implementer 1", "reviewer 1", "implementer 2", "implementer 3", "reviewer 2", "gate"], world.Events);
        Assert.StartsWith("FIRST INSTRUCTION", world.ImplementerPrompts[2], StringComparison.Ordinal);
        Assert.Contains("- tests/CalcTests.cs:1: add a negative case", world.ImplementerPrompts[2].Split("\n\n")[0], StringComparison.Ordinal);
        Assert.Contains("say why in `notFixed`", world.ImplementerPrompts[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_finding_the_gate_s_fix_round_ignored_is_fixed_by_one_rerun_without_a_person()
    {
        var (repo, pipeline, world, _) = await SetupAsync(new World { ReviewerRequestsChanges = 2, RerunUnchangedFix = true, NoChangeRuns = { 3 } });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(["implementer 1", "reviewer 1", "implementer 2", "reviewer 2", "implementer 3", "implementer 4", "reviewer 3", "gate"], world.Events);
        Assert.StartsWith("FIRST INSTRUCTION", world.ImplementerPrompts[3], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rerun_that_changes_nothing_and_gives_a_reason_ends_as_a_question_naming_the_finding_and_the_reason()
    {
        var (repo, pipeline, world, _) = await SetupAsync(new World { ReviewerRequestsChanges = 2, FixChangesNothing = true, RerunUnchangedFix = true, SaysNotFixedFromImplementerRun = 3 });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        // One rerun only: no third run for the same finding.
        Assert.Equal(["implementer 1", "reviewer 1", "implementer 2", "implementer 3"], world.Events);
        Assert.Null(result.PersonReason);
        Assert.Contains("add a negative case", result.QuestionReason, StringComparison.Ordinal);
        Assert.Contains("git rm was refused", result.QuestionReason, StringComparison.Ordinal);
        var rejected = File.ReadAllText(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), "REJECTED.md"));
        Assert.Contains("add a negative case", rejected, StringComparison.Ordinal);
        Assert.Contains("git rm was refused", rejected, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rerun_that_changes_nothing_and_gives_no_reason_leaves_the_finding_to_a_person()
    {
        var (repo, pipeline, world, _) = await SetupAsync(new World { ReviewerRequestsChanges = 2, FixChangesNothing = true, RerunUnchangedFix = true });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(["implementer 1", "reviewer 1", "implementer 2", "implementer 3"], world.Events);
        Assert.Null(result.QuestionReason);
        Assert.Contains("a person decides", result.PersonReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_finding_only_on_a_blocked_path_ends_the_run_for_a_person_without_a_fix_round()
    {
        // ADR 0208: the fix round cannot write on a path the tool policy blocks, so no round is spent on it.
        var blocked = new { severity = "major", file = ".autopilot/autopilot.json", line = 1, text = "the setting is missing", scenario = "Startup fails without it.", fix = "Add the setting." };
        var (repo, pipeline, world, _) = await SetupAsync(new World { ReviewerRequestsChanges = 10, Findings = [blocked] });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(["implementer 1", "reviewer 1"], world.Events);
        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains("a person must make that change", result.PersonReason, StringComparison.Ordinal);
        Assert.Contains("the setting is missing", result.PersonReason, StringComparison.Ordinal);
        Assert.DoesNotContain("did not change the branch", result.PersonReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_head_the_reviewer_did_not_approve_is_rejected_without_build_and_tests_and_the_gate_says_so()
    {
        // Task 762: the verdict was RequestChanges on the same commit, and the gate still built and tested for an hour, three times.
        var (repo, pipeline, world, store) = await SetupAsync(new World { ReviewerRequestsChanges = 10 });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.DoesNotContain("gate", world.Events);
        Assert.Equal("evidence.review", Assert.Single(result.Decision!.Findings).RuleId);
        const string notBuilt = "not built or tested: the reviewer did not approve this head";
        var runFolder = ProjectPaths.RunFolder(repo.Root, "001");
        Assert.Contains(notBuilt, File.ReadAllText(Path.Combine(runFolder, "gate-log.txt")), StringComparison.Ordinal);
        using var gate = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(runFolder, "gate.json")));
        Assert.Equal(notBuilt, gate.RootElement.GetProperty("notBuiltOrTested").GetString());
        Assert.False(gate.RootElement.GetProperty("buildSucceeded").GetBoolean());
        Assert.Contains(notBuilt, world.Log.ToString(), StringComparison.Ordinal);
        Assert.Contains(notBuilt, File.ReadAllText(Path.Combine(runFolder, "REJECTED.md")), StringComparison.Ordinal);
        Assert.Single(store.ForTask("001"), r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Approve);
    }

    [Fact]
    public async Task A_gate_warning_is_written_to_the_gate_log()
    {
        const string text = "Test count dropped 120 -> 105: removed Ns.A.One, Ns.A.Two";
        var (repo, pipeline, _, _) = await SetupAsync(new World { GateWarning = text });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(GateOutcome.Passed, result.Decision!.Outcome);
        var log = File.ReadAllText(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), "gate-log.txt"));
        Assert.Contains("[tests.count] " + text, log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_target_that_is_not_the_task_s_release_branch_is_in_the_evidence_and_changes_nothing_else()
    {
        var (repo, pipeline, _, _) = await SetupAsync(new World { ReleaseBranch = "release/A", TaskInRelease = true });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Empty(result.Decision!.Findings);
        var warning = $"The pull request targets {PipelineTests.Config.BaseBranch}, but the task belongs to release A (release/A).";
        var runFolder = ProjectPaths.RunFolder(repo.Root, "001");
        using var evidence = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(runFolder, "evidence.json")));
        Assert.Equal(warning, evidence.RootElement.GetProperty("targetWarning").GetString());
        Assert.Contains(warning, File.ReadAllText(Path.Combine(runFolder, "gate-log.txt")), StringComparison.Ordinal);
        Assert.Contains("- Warning: " + warning, File.ReadAllText(Path.Combine(runFolder, "PULL_REQUEST.md")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rejected_change_with_another_target_says_so_in_REJECTED_md_and_not_as_a_finding()
    {
        var (repo, pipeline, _, _) = await SetupAsync(new World { ReleaseBranch = "release/A", TaskInRelease = true, SizeFails = true });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal("scope.files", Assert.Single(result.Decision!.Findings).RuleId);
        var rejected = File.ReadAllText(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), "REJECTED.md"));
        Assert.Contains("## Gate warning", rejected, StringComparison.Ordinal);
        Assert.Contains("belongs to release A (release/A)", rejected, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, true)] // the target is the release's branch
    [InlineData(false, false)] // the task has no release
    public async Task No_target_warning_for_a_matching_target_or_a_task_without_a_release(bool inRelease, bool matching)
    {
        var branch = matching ? PipelineTests.Config.BaseBranch : "release/A";
        var (repo, pipeline, _, _) = await SetupAsync(new World { ReleaseBranch = branch, TaskInRelease = inRelease });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        var runFolder = ProjectPaths.RunFolder(repo.Root, "001");
        Assert.DoesNotContain("targetWarning", File.ReadAllText(Path.Combine(runFolder, "evidence.json")), StringComparison.Ordinal);
        Assert.DoesNotContain("belongs to release", File.ReadAllText(Path.Combine(runFolder, "gate-log.txt")), StringComparison.Ordinal);
        Assert.DoesNotContain("belongs to release", File.ReadAllText(Path.Combine(runFolder, "PULL_REQUEST.md")), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_real_gate_skips_build_and_tests_only_for_a_head_without_approval()
    {
        var (repo, pipeline, world, _) = await SetupAsync(new World { ReviewerRequestsChanges = 10, RealGate = true, MaxFixRounds = 0 });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Equal(["implementer 1", "reviewer 1"], world.Events);
        Assert.Equal("evidence.review", Assert.Single(result.Decision!.Findings).RuleId);
    }

    [Fact]
    public async Task A_finding_the_implementer_says_it_did_not_fix_goes_to_a_person_when_the_reviewer_still_asks()
    {
        // The implementer changed other files but said plainly that the finding is open ("git rm was refused").
        var (repo, pipeline, world, _) = await SetupAsync(new World { ReviewerRequestsChanges = 10, SaysNotFixedFromImplementerRun = 2 });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Equal(["implementer 1", "reviewer 1", "implementer 2", "reviewer 2"], world.Events);
        Assert.NotNull(result.PersonReason);
        Assert.Contains("git rm was refused", result.PersonReason, StringComparison.Ordinal);
        Assert.Contains("a person decides", result.PersonReason, StringComparison.Ordinal);
        var rounds = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), FixRoundCap.ReviewRoundsFile)))!.AsArray();
        Assert.Equal(FixRoundCap.FindingStands, (string?)rounds[^1]!["stopReason"]);
    }

    [Fact]
    public async Task An_implementer_that_says_not_fixed_is_overruled_by_a_reviewer_that_approves()
    {
        var (repo, pipeline, world, _) = await SetupAsync(new World { ReviewerRequestsChanges = 1, SaysNotFixedFromImplementerRun = 2 });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal(["implementer 1", "reviewer 1", "implementer 2", "reviewer 2", "gate"], world.Events);
    }

    [Fact]
    public async Task A_test_fix_round_whose_implementer_says_not_fixed_does_not_run_the_gate_again()
    {
        var (repo, pipeline, world, _) = await SetupAsync(new World { TestsFailUntilImplementerRun = 100, SaysNotFixedFromImplementerRun = 2 });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Null(result.PersonReason);
        Assert.Equal(["implementer 1", "reviewer 1", "gate", "implementer 2"], world.Events);
        Assert.Equal("tests.pass", Assert.Single(result.Decision!.Findings).RuleId);
    }

    [Fact]
    public async Task A_cut_off_test_run_stops_the_gate_once_without_a_finding_and_never_reports_a_count_drop()
    {
        // Task 762: the gate's test process was killed and the gate said "Test count dropped from 5929 to 5208".
        var (repo, pipeline, world, store) = await SetupAsync(new World { CutOffGates = 2, RealGate = true });
        using var _ = repo;

        var first = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Failed, first.Outcome);
        Assert.Null(first.Decision);
        Assert.StartsWith("The gate's test run was cut off", first.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("dropped", first.Message, StringComparison.Ordinal);
        Assert.NotNull(Autopilot.Core.Evals.InfrastructureErrors.Classify(first.Message));
        Assert.Equal(["implementer 1", "reviewer 1", "gate"], world.Events);
        var runFolder = ProjectPaths.RunFolder(repo.Root, "001");
        Assert.Equal(1, (await RunCheckpoint.LoadAsync(runFolder))!.GateCutOffs);
        Assert.StartsWith("The gate's test run was cut off", store.ForTask("001").Last(r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Approve).Error, StringComparison.Ordinal);

        // The pool sets the branch aside and runs the task again: it goes on from the finished review, straight to the gate.
        // A second cut-off is a finding, and still not a count drop.
        await repo.GitAsync("branch", "-m", "autopilot/001", "autopilot/001-attempt-1");
        var second = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.True(second.Outcome == ImplementOutcome.Rejected, second.Message);
        Assert.Equal(MergeGate.TestsCutOffRule, Assert.Single(second.Decision!.Findings).RuleId);
        Assert.Equal(1, world.ImplementerRuns);
        Assert.Equal(["implementer 1", "reviewer 1", "gate", "gate"], world.Events);
        using var gate = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(runFolder, "gate.json")));
        Assert.True(gate.RootElement.GetProperty("testsCutOff").GetBoolean());
    }

    [Fact]
    public async Task The_time_the_gate_waited_for_another_task_is_logged_and_stored_apart_from_the_gate()
    {
        // Task 762: the gate step began at 11:02 and its tests at 11:29; the 27 minutes were the gate of task 779.
        var (repo, pipeline, world, store) = await SetupAsync(new World { Waited = TimeSpan.FromMinutes(27) });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Equal([("001", WaitStarted, TimeSpan.FromMinutes(27))], world.Waits);
        Assert.Contains("001: the gate waited 27 min for another task's build and test of the same base", world.Log.ToString(), StringComparison.Ordinal);
        var wait = Assert.Single(store.ForTask("001"), r => r.Role == Autopilot.Core.Runs.AgentRunRoles.ApproveWait);
        Assert.Equal(WaitStarted, wait.StartedAt);
        Assert.Equal(WaitStarted.AddMinutes(27), wait.EndedAt);
        Assert.True(wait.Succeeded);
        Assert.True(Autopilot.Core.Runs.AgentRunRoles.IsHarnessStep(wait.Role));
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
        var world = new World { SizeFails = true };
        var (repo, pipeline, _, _) = await SetupAsync(world);
        using var _ = repo;
        // Run 1 is green at the gate (tests pass) but rejected on its size: its gate head is the green commit.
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
        // A check failed on that commit (ADR 0058): only then does the next attempt go back to the green commit.
        var broken = (await repo.GitAsync("rev-parse", branch + "-attempt-1")).Trim();
        await File.WriteAllTextAsync(Path.Combine(runFolder, AutopilotPipeline.RedCommitFileName), broken);
        await repo.GitAsync("worktree", "remove", "--force", wt);
        world.SizeFails = false;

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
        var gate = Assert.Single(store.ForTask("001"), r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Approve);
        Assert.Equal("fixed-after-acceptance", gate.Outcome);
    }

    private sealed class Remote(Func<PublishResult> answer) : IPublisher
    {
        public Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct) => Task.FromResult(answer());
    }

    [Fact]
    public async Task A_change_the_gate_rejects_stores_its_acceptance_results_as_refused()
    {
        var (repo, pipeline, _, _) = await SetupAsync(new World { AcceptanceCoveredFromReviewerRun = 100, SizeFails = true });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        var stored = Autopilot.Core.Tasks.AtResultReader.ReadNewest(repo.Root, "001", null)!;
        Assert.False(stored.Published);
        Assert.False(stored.NotPublished);
        Assert.Equal(new AtResult(AcceptanceTest, AtStatus.NotCovered), Assert.Single(stored.Results) with { Detail = null });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the remote publisher throws
    public async Task A_change_the_remote_publisher_refuses_is_stored_as_refused_until_a_later_run_is_published(bool throws)
    {
        var refuses = true;
        var world = new World
        {
            AcceptanceCoveredFromReviewerRun = 2,
            Remote = new Remote(() => !refuses ? new PublishResult(true, "https://example.test/pull/1", null)
                : throws ? throw new InvalidOperationException("no network") : new PublishResult(false, string.Empty, "The text looks like it holds a secret.")),
            Clock = Autopilot.TestSupport.TestClock.At(new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero)), // the stored time is compared with a file time
        };
        var (repo, pipeline, _, _) = await SetupAsync(world);
        using var _ = repo;

        var result = await Record.ExceptionAsync(async () => Assert.Equal(ImplementOutcome.Failed, (await pipeline.ImplementAsync("001", CancellationToken.None)).Outcome));

        Assert.True(throws || result is null, result?.ToString());
        var stored = Autopilot.Core.Tasks.AtResultReader.ReadNewest(repo.Root, "001", null)!;
        Assert.True(File.Exists(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), "evidence.json")));
        Assert.False(stored.Published);
        Assert.True(stored.NotPublished); // cancelled, network or another failure of the publisher: not refused for its results
        Assert.Equal(AtStatus.Passed, Assert.Single(stored.Results).Status);

        refuses = false;
        await repo.GitAsync("branch", "-D", "autopilot/001");
        Assert.Equal(ImplementOutcome.Published, (await pipeline.ImplementAsync("001", CancellationToken.None)).Outcome);
        Assert.True(Autopilot.Core.Tasks.AtResultReader.ReadNewest(repo.Root, "001", null)!.Published);
        Assert.False(File.Exists(Path.Combine(ProjectPaths.RunFolder(repo.Root, "001"), Autopilot.Core.Tasks.AtResultReader.RefusedFileName)));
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

    [Theory]
    [InlineData("CalcTests.Adds_two_and_three", true)]
    [InlineData("CalcTests.Invented_test_name", false)]
    public async Task A_fix_round_that_commits_nothing_still_counts_its_answers_for_publishing(string named, bool publishes)
    {
        var (repo, pipeline, world, _) = await SetupAsync(new World { AcceptanceCoveredFromReviewerRun = 100, FixChangesNothing = true, FixRoundNamesTest = named });
        using var _ = repo;

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(["implementer 1", "reviewer 1", "gate", "implementer 2"], world.Events);
        if (publishes)
        {
            Assert.Equal(ImplementOutcome.Published, result.Outcome);
        }
        else
        {
            Assert.Equal(ImplementOutcome.Failed, result.Outcome);
            Assert.Contains("not-covered: " + AcceptanceTest, result.Message, StringComparison.Ordinal);
        }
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
