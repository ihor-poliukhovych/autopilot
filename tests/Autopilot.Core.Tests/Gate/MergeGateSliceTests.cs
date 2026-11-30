using Autopilot.Core.Config;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Tests.Gate;

/// <summary>Task 565: the size limits of a task with a slice plan are N times the per-slice limits, capped by gate.maxSliceMultiplier.</summary>
public class MergeGateSliceTests
{
    private static TriageResult Triage(int slices) => new(
        TriageLabel.AgentReady, "big", ["works"], RiskLevel.Low,
        Slices: slices == 0 ? null : Enumerable.Range(1, slices).Select(i => new TriageSlice($"slice {i} end to end", "test")).ToList());

    private static GateInput Input(int sourceFiles, int linesPerFile, int slices) => new(
        Enumerable.Range(1, sourceFiles).Select(i => new FileChange($"src/F{i}.cs", FileChangeKind.Modified, linesPerFile, 0))
            .Append(new FileChange("tests/App.Tests/FTests.cs", FileChangeKind.Modified, 20, 0)).ToList(),
        new TestFacts(true, true, 10, 11, 0, "ok"),
        new Evidence("42", Triage(slices), new SelfReview("did it", ["FTests.Works"], []), new ReviewResult(ReviewVerdict.Approve, [])));

    private static IReadOnlyList<string> Rules(GateDecision decision) => decision.Findings.Select(f => f.RuleId).ToList();

    [Fact]
    public void A_plan_of_three_slices_allows_three_times_the_files_and_lines()
    {
        // 18 files and 18 * 25 = 450 lines: three times the defaults of 6 files and 150 lines.
        var decision = MergeGate.Evaluate(Input(18, 25, 3), new AutopilotConfig());

        Assert.Equal(GateOutcome.Passed, decision.Outcome);
    }

    [Fact]
    public void The_same_change_without_a_plan_is_too_big()
    {
        var rules = Rules(MergeGate.Evaluate(Input(18, 25, 0), new AutopilotConfig()));

        Assert.Contains("scope.files", rules);
        Assert.Contains("scope.source-lines", rules);
    }

    [Fact]
    public void Past_the_multiplied_limit_is_still_rejected_and_says_the_slice_count()
    {
        var decision = MergeGate.Evaluate(Input(19, 1, 3), new AutopilotConfig());

        var finding = Assert.Single(decision.Findings, f => f.RuleId == "scope.files");
        Assert.Contains("the limit is 18 (3 slices)", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_multiplier_is_capped_by_the_setting()
    {
        var config = new AutopilotConfig { Gate = new GateConfig { MaxSliceMultiplier = 2 } };

        var limits = MergeGate.SizeLimits(config.Gate, 6);
        var decision = MergeGate.Evaluate(Input(13, 1, 6), config);

        Assert.Equal(new MergeGate.TaskSizeLimits(12, 300, 2), limits);
        var finding = Assert.Single(decision.Findings, f => f.RuleId == "scope.files");
        Assert.Contains("the limit is 12 (2 slices)", finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_default_cap_is_four_and_one_slice_keeps_the_plain_limits()
    {
        var gate = new GateConfig();

        Assert.Equal(4, gate.MaxSliceMultiplier);
        Assert.Equal(new MergeGate.TaskSizeLimits(24, 600, 4), MergeGate.SizeLimits(gate, 6));
        Assert.Equal(new MergeGate.TaskSizeLimits(6, 150, 1), MergeGate.SizeLimits(gate, 1));
    }
}
