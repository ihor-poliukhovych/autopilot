using Autopilot.Core.Config;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Tests.Gate;

/// <summary>Task 527: a task's own gate limits, their fallback and the agent guard.</summary>
public class MergeGateOverrideTests
{
    private static GateInput Input(int sourceFiles, string? body, GateOverrideSource source = GateOverrideSource.Human) => new(
        Enumerable.Range(1, sourceFiles).Select(i => new FileChange($"src/F{i}.cs", FileChangeKind.Modified, 5, 0))
            .Append(new FileChange("tests/App.Tests/FTests.cs", FileChangeKind.Modified, 20, 0)).ToList(),
        new TestFacts(true, true, 10, 11, 0, "ok"),
        new Evidence("42", new TriageResult(TriageLabel.AgentReady, "t", ["works"], RiskLevel.Low), new SelfReview("did it", ["FTests.Works"], []), new ReviewResult(ReviewVerdict.Approve, [])))
    {
        TaskOverride = TaskGateOverrideParser.Parse(body, source),
    };

    private static readonly AutopilotConfig Config = new() { WritablePaths = ["src/**", "tests/**"] };

    private static IReadOnlyList<string> Rules(GateDecision d) => d.Findings.Select(f => f.RuleId).ToList();

    [Fact]
    public void Without_an_override_the_project_limit_applies()
    {
        Assert.Contains("scope.files", Rules(MergeGate.Evaluate(Input(8, null), Config)));
    }

    [Fact]
    public void The_task_override_replaces_the_project_limit()
    {
        var d = MergeGate.Evaluate(Input(8, "Gate: files=10 source=500"), Config);
        Assert.DoesNotContain("scope.files", Rules(d));
        Assert.DoesNotContain("scope.source-lines", Rules(d));
    }

    [Fact]
    public void An_invalid_override_falls_back_to_the_project_limit_and_warns()
    {
        var d = MergeGate.Evaluate(Input(8, "Gate: files=0"), Config);
        Assert.Contains("scope.files", Rules(d));
        Assert.Contains(d.Warnings, w => w.RuleId == "gate.override");
    }

    [Fact]
    public void The_agent_cannot_raise_its_own_limit()
    {
        var d = MergeGate.Evaluate(Input(8, "Gate: files=100", GateOverrideSource.Agent), Config);
        Assert.Contains("scope.files", Rules(d));
        Assert.Contains(d.Warnings, w => w.RuleId == "gate.override");
    }
}
