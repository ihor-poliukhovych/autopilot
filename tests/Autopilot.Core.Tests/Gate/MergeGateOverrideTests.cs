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

    [Fact]
    public void A_gate_line_added_during_the_run_is_ignored_and_warned()
    {
        var input = Input(8, null) with
        {
            TaskOverride = TaskGateOverrideParser.ParseForRun("Fix it", "Gate: files=100\n\nFix it"),
        };
        var d = MergeGate.Evaluate(input, Config);
        Assert.Contains("scope.files", Rules(d));
        Assert.Contains(d.Warnings, w => w.RuleId == "gate.override");
    }

    [Fact]
    public void A_gate_line_raised_during_the_run_keeps_the_original_limit()
    {
        var r = TaskGateOverrideParser.ParseForRun("Gate: files=10", "Gate: files=100");
        Assert.Equal(10, r.Override.MaxFilesChanged);
        Assert.NotEmpty(r.Warnings);
    }

    [Fact]
    public void An_unchanged_gate_line_is_accepted()
    {
        var r = TaskGateOverrideParser.ParseForRun("Gate: files=10", "Gate: files=10");
        Assert.Equal(10, r.Override.MaxFilesChanged);
        Assert.Empty(r.Warnings);
    }

    [Fact]
    public void The_gate_result_shows_used_of_limit_files_with_the_source()
    {
        var project = MergeGate.Evaluate(Input(3, null), Config);
        Assert.Contains(project.Limits, l => l.Text == "3 of 6 files (limit from project setting)");

        var task = MergeGate.Evaluate(Input(40, "Gate: files=40 source=1500"), Config);
        Assert.Contains(task.Limits, l => l.Text == "40 of 40 files (limit from task override)");
        Assert.Contains(task.Limits, l => l.Name == "source lines" && l.Source == "task override");

        var preset = MergeGate.Evaluate(Input(3, null), new AutopilotConfig { WritablePaths = ["src/**", "tests/**"], Gate = new GateConfig { Preset = "normal" } });
        Assert.Contains(preset.Limits, l => l.Name == "files" && l.Source == "preset normal");
    }

    [Fact]
    public void The_facts_table_of_the_gate_report_lists_the_limits()
    {
        var input = Input(3, "Gate: files=40");
        var report = Autopilot.Core.Local.GateReport.Create(input, MergeGate.Evaluate(input, Config), Config);
        Assert.Contains("| Limit | 3 of 40 files (limit from task override) |", report.FactsTable());
    }

    [Fact]
    public void The_tests_override_limits_test_lines_and_without_it_tests_are_unlimited()
    {
        Assert.DoesNotContain("scope.test-lines", Rules(MergeGate.Evaluate(Input(1, null), Config)));
        Assert.Contains("scope.test-lines", Rules(MergeGate.Evaluate(Input(1, "Gate: tests=5"), Config)));
        Assert.DoesNotContain("scope.test-lines", Rules(MergeGate.Evaluate(Input(1, "Gate: tests=50"), Config)));
    }
}
