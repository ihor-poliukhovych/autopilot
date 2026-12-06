using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Process;

namespace Autopilot.Core.Tests.Gate;

/// <summary>
/// ADR 0052, from task 762 (5-6 Dec 2026): the gate built and tested for 40 to 60 minutes three times although the
/// reviewer's verdict on the same commit was RequestChanges, and a test run that was killed by hand was reported as
/// "Test count dropped from 5929 to 5208".
/// </summary>
public class KnownRejectionTests
{
    private static readonly AutopilotConfig Config = new();

    private static Evidence Evidence(ReviewResult? review) => new(
        "762",
        new TriageResult(TriageLabel.AgentReady, "clear", ["works"], RiskLevel.Low),
        new SelfReview("I did not fix the finding.", [], []) { NotFixed = ["git rm was refused"] },
        review);

    private static readonly IReadOnlyList<FileChange> Changes =
    [
        new("src/App/Service.cs", FileChangeKind.Modified, 10, 2),
        new("tests/App.Tests/ServiceTests.cs", FileChangeKind.Modified, 20, 0),
    ];

    private static readonly ReviewResult ChangesAsked = new(ReviewVerdict.RequestChanges, ["docs/adr/0047-x.md:1: delete the duplicate record"]);

    // ---------- part 1: a rejection that is known before the build ----------

    [Fact]
    public void A_head_the_reviewer_did_not_approve_is_rejected_without_build_and_test_facts()
    {
        var notRun = KnownRejection.Input(Changes, Evidence(ChangesAsked), "f1a3a9f20254a80bfe2ea5ab63b1fc23a77f61f3");

        var decision = KnownRejection.Decide(notRun, Config, MergeGate.Evaluate);

        Assert.NotNull(decision);
        Assert.Equal(GateOutcome.Rejected, decision.Outcome);
        var finding = Assert.Single(decision.Findings);
        Assert.Equal("evidence.review", finding.RuleId);
        Assert.Equal("The reviewer said RequestChanges, not Approve.", finding.Message);
        Assert.Equal("not built or tested: the reviewer did not approve this head", notRun.Tests.NotRun);
        Assert.Contains("not built or tested: the reviewer did not approve this head", notRun.Tests.Log, StringComparison.Ordinal);
        Assert.Contains("f1a3a9f20254", notRun.Tests.Log, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_verdict_is_a_known_rejection_too()
    {
        var decision = KnownRejection.Decide(KnownRejection.Input(Changes, Evidence(null), "abc"), Config, MergeGate.Evaluate);

        Assert.Equal("No reviewer verdict.", Assert.Single(decision!.Findings).Message);
    }

    [Fact]
    public void An_approved_head_is_never_decided_without_build_and_tests()
    {
        var approved = Evidence(new ReviewResult(ReviewVerdict.Approve, []));

        Assert.Null(KnownRejection.Decide(KnownRejection.Input(Changes, approved, "abc"), Config, MergeGate.Evaluate));
        // And facts that say "not run" can never pass the gate, whoever hands them in.
        var decision = MergeGate.Evaluate(KnownRejection.Input(Changes, approved, "abc"), Config);
        Assert.Equal(GateOutcome.Rejected, decision.Outcome);
        Assert.Equal("tests.build", Assert.Single(decision.Findings).RuleId);
    }

    [Fact]
    public void The_other_rules_still_speak_and_no_rule_about_a_test_run_does()
    {
        IReadOnlyList<FileChange> risky = [.. Changes, new("tests/App.Tests/Old.cs", FileChangeKind.Deleted, 0, 30)];

        var decision = KnownRejection.Decide(KnownRejection.Input(risky, Evidence(ChangesAsked), "abc"), Config, MergeGate.Evaluate);

        Assert.Equal(["tests.deleted", "evidence.review"], decision!.Findings.Select(f => f.RuleId));
    }

    [Fact]
    public void A_gate_that_does_not_reject_on_the_verdict_alone_runs_in_full()
    {
        // A project's own gate that ignores the reviewer: nothing is known before the build, so nothing is skipped.
        var decision = KnownRejection.Decide(KnownRejection.Input(Changes, Evidence(ChangesAsked), "abc"), Config,
            (_, _) => new GateDecision(GateOutcome.Rejected, [new GateFinding("tests.pass", "Tests failed.")]));

        Assert.Null(decision);
    }

    [Fact]
    public void Findings_about_a_run_that_did_not_happen_are_left_out()
    {
        var decision = KnownRejection.Decide(KnownRejection.Input(Changes, Evidence(ChangesAsked), "abc"), Config,
            (_, _) => new GateDecision(GateOutcome.Rejected, [new GateFinding("tests.pass", "Tests failed."), new GateFinding("evidence.review", "The reviewer said RequestChanges, not Approve.")]));

        Assert.Equal("evidence.review", Assert.Single(decision!.Findings).RuleId);
    }

    // ---------- part 2: a test run that was cut off ----------

    private static GateInput CutOff762() => new(
        Changes,
        new TestFacts(true, false, 5929, 5208, 0, "log") { TestsCutOff = true },
        Evidence(new ReviewResult(ReviewVerdict.Approve, [])));

    [Fact]
    public void A_cut_off_test_run_reports_no_drop_of_the_test_count()
    {
        var decision = MergeGate.Evaluate(CutOff762(), Config);

        Assert.Equal(GateOutcome.Rejected, decision.Outcome);
        var finding = Assert.Single(decision.Findings);
        Assert.Equal(MergeGate.TestsCutOffRule, finding.RuleId);
        Assert.StartsWith("The test run on the branch did not finish", finding.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(decision.Findings, f => f.RuleId is "tests.count" or "tests.pass");
        Assert.DoesNotContain("dropped", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_same_counts_of_a_finished_run_are_still_a_drop()
    {
        var finished = CutOff762() with { Tests = new TestFacts(true, false, 5929, 5208, 0, "log") };

        Assert.Equal(["tests.pass", "tests.count"], MergeGate.Evaluate(finished, Config).Findings.Select(f => f.RuleId));
    }

    [Fact]
    public void A_cut_off_finding_gets_no_fix_round_so_it_is_not_handed_to_the_implementer()
    {
        var decision = MergeGate.Evaluate(CutOff762(), Config);

        Assert.Null(GateFix.Classify(decision, new ReviewResult(ReviewVerdict.Approve, [])));
    }

    private static CheckoutRun Branch(bool testsSucceeded, TrxCounts counts, int exitCode = 1, bool timedOut = false) =>
        new(true, testsSucceeded, counts, null, new ProcessResult(exitCode, string.Empty, string.Empty, string.Empty, timedOut, TimeSpan.Zero), "dotnet test");

    [Fact]
    public void A_failed_test_command_whose_results_name_no_failed_test_was_cut_off()
    {
        // Task 762: the test process was killed; the projects that had finished left 5208 passed tests and no failed one.
        Assert.True(GateFactsCollector.IsCutOff(Branch(false, new TrxCounts(4, 5208, 12, 0))));
    }

    [Fact]
    public void A_run_with_a_failed_test_a_passed_run_and_a_run_without_results_are_not_cut_off()
    {
        Assert.False(GateFactsCollector.IsCutOff(Branch(false, new TrxCounts(5, 5929, 12, 3))));
        Assert.False(GateFactsCollector.IsCutOff(Branch(true, new TrxCounts(5, 5929, 12, 0), exitCode: 0)));
        // No report at all: a test command without a report fails as before (it may not write one).
        Assert.False(GateFactsCollector.IsCutOff(Branch(false, TrxCounts.None)));
        // A timeout is its own stop (ADR 0034).
        Assert.False(GateFactsCollector.IsCutOff(Branch(false, new TrxCounts(4, 5208, 12, 0), timedOut: true)));
    }

    [Fact]
    public void The_first_cut_off_is_an_infrastructure_stop_the_pool_does_not_count_against_the_task()
    {
        var stop = GateTimedOutException.CutOff("the log");

        Assert.Equal("the log", stop.Log);
        Assert.Equal("The gate's test run was cut off while testing the branch: the test command ended without complete results (stopped, killed or crashed).",
            GateTimeout.Reason(stop.Message));
        Assert.NotNull(Evals.InfrastructureErrors.Classify(stop.Message));
        Assert.Equal(StepFailureKind.Network, Pool.StepFailures.Classify(new ImplementResult("762", ImplementOutcome.Failed, stop.Message)));
        Assert.True(Pool.AgentFailure.Describe(stop.Message).Environment);
        // The timeout text is read as before.
        Assert.StartsWith("The gate timed out after 60 minutes", GateTimeout.Reason(GateTimeout.Message(TimeSpan.FromMinutes(60), "the branch")), StringComparison.Ordinal);
    }

    [Fact]
    public void A_second_cut_off_counts_as_a_test_failure_for_the_retry_policy()
    {
        var result = new ImplementResult("762", ImplementOutcome.Rejected, "rejected", Decision: MergeGate.Evaluate(CutOff762(), Config));

        Assert.Equal(StepFailureKind.TestFailure, Pool.StepFailures.Classify(result));
    }
}
