using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Prompts;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Tests.Gate;

public class GateLimitResolverTests
{
    private static readonly GateConfig Project = new() { MaxFilesChanged = 10, MaxSourceLinesChanged = 200 };

    [Fact]
    public void Pool_files_value_wins()
    {
        var r = GateLimitResolver.Resolve(new PoolGateLimits(MaxFilesChanged: 3), Project);
        Assert.Equal(3, r.MaxFilesChanged);
        Assert.True(r.MaxFilesChangedFromPool);
    }

    [Fact]
    public void Pool_source_value_wins()
    {
        var r = GateLimitResolver.Resolve(new PoolGateLimits(MaxSourceLinesChanged: 50), Project);
        Assert.Equal(50, r.MaxSourceLinesChanged);
        Assert.True(r.MaxSourceLinesChangedFromPool);
    }

    [Fact]
    public void Empty_pool_values_use_the_project()
    {
        var r = GateLimitResolver.Resolve(new PoolGateLimits(), Project);
        Assert.Equal((10, 200), (r.MaxFilesChanged, r.MaxSourceLinesChanged));
        Assert.False(r.MaxFilesChangedFromPool || r.MaxSourceLinesChangedFromPool);
    }

    [Fact]
    public void Neither_set_uses_built_in_defaults()
    {
        var r = GateLimitResolver.Resolve(null, null);
        Assert.Equal((6, 150), (r.MaxFilesChanged, r.MaxSourceLinesChanged));
        Assert.False(r.MaxFilesChangedFromPool);
        Assert.Equal(("default", "default"), (r.FilesSource, r.SourceLinesSource));
    }

    [Fact]
    public void Mixed_limits_resolve_independently()
    {
        var r = GateLimitResolver.Resolve(new PoolGateLimits(MaxFilesChanged: 2), Project);
        Assert.Equal((2, 200), (r.MaxFilesChanged, r.MaxSourceLinesChanged));
        Assert.True(r.MaxFilesChangedFromPool);
        Assert.False(r.MaxSourceLinesChangedFromPool);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-4)]
    public void Non_positive_pool_values_are_ignored_and_fall_back_to_the_project(int bad)
    {
        var r = GateLimitResolver.Resolve(new PoolGateLimits(bad, bad), Project);
        Assert.Equal((10, 200), (r.MaxFilesChanged, r.MaxSourceLinesChanged));
        Assert.False(r.MaxFilesChangedFromPool || r.MaxSourceLinesChangedFromPool);
    }

    [Fact]
    public void Precedence_is_label_then_project_value_then_preset_then_default_per_limit()
    {
        var gate = ConfigLoader.Parse("""{ "gate": { "preset": "large", "maxFilesChanged": 9 } }""").Gate;

        var plain = GateLimitResolver.Resolve(null, gate);
        Assert.Equal((9, 600), (plain.MaxFilesChanged, plain.MaxSourceLinesChanged));
        Assert.Equal(("project setting", "preset large"), (plain.FilesSource, plain.SourceLinesSource));

        var labelled = GateLimitResolver.Resolve(null, gate, ["gate:files=40", "Gate:Source=1500"]);
        Assert.Equal((40, 1500), (labelled.MaxFilesChanged, labelled.MaxSourceLinesChanged));
        Assert.Equal(("task label", "task label"), (labelled.FilesSource, labelled.SourceLinesSource));
        Assert.Empty(labelled.Warnings);
    }

    [Fact]
    public void A_set_value_equal_to_the_preset_counts_as_the_preset_and_follows_a_later_preset_change()
    {
        var gate = ConfigLoader.Parse("""{ "gate": { "preset": "normal", "maxFilesChanged": 6, "maxSourceLinesChanged": 150 } }""").Gate;

        Assert.Equal("preset normal", GateLimitResolver.Resolve(null, gate).FilesSource);
        var moved = gate with { Preset = "small" };
        Assert.Equal((3, 80), (moved.MaxFilesChanged, moved.MaxSourceLinesChanged));
    }

    [Theory]
    [InlineData("gate:files=0")]
    [InlineData("gate:files=-3")]
    [InlineData("gate:files=abc")]
    [InlineData("gate:files=")]
    public void An_invalid_label_is_ignored_the_next_source_is_used_and_a_warning_is_given(string label)
    {
        var r = GateLimitResolver.Resolve(null, Project, [label]);

        Assert.Equal(10, r.MaxFilesChanged);
        Assert.Equal("project setting", r.FilesSource);
        Assert.Contains(label, Assert.Single(r.Warnings));
    }

    [Fact]
    public void A_label_limit_is_not_multiplied_by_slices()
    {
        var r = GateLimitResolver.Resolve(null, Project, ["gate:files=12"], slices: 3);
        Assert.Equal((12, 600), (r.MaxFilesChanged, r.MaxSourceLinesChanged));
    }

    [Fact]
    public void The_triage_prompt_uses_the_label_limits_and_never_the_body()
    {
        var item = new WorkItem("1", "t", "gate:files=99\nGate: files=99 source=999", ["gate:source=700"]);

        var prompt = PromptLibrary.TriagePrompt(item, gate: new GateConfig());

        Assert.Contains("up to 6 files and 700 lines outside tests", prompt);
    }

    private static GateDecision Evaluate(int sourceFiles, string[] labels, AutopilotConfig? config = null) => MergeGate.Evaluate(
        new GateInput(
            Enumerable.Range(1, sourceFiles).Select(i => new FileChange($"src/F{i}.cs", FileChangeKind.Modified, 1, 0))
                .Append(new FileChange("tests/App.Tests/FTests.cs", FileChangeKind.Modified, 5000, 0)).ToList(),
            new TestFacts(true, true, 10, 11, 0, "ok"),
            new Evidence("42", new TriageResult(TriageLabel.AgentReady, "gate:files=40", ["gate:files=40"], RiskLevel.Low),
                new SelfReview("gate:files=40", ["FTests.Works"], []), new ReviewResult(ReviewVerdict.Approve, [])) { Labels = labels }),
        config ?? new AutopilotConfig { WritablePaths = ["src/**", "tests/**"] });

    [Fact]
    public void The_merge_gate_takes_the_limit_from_the_task_label_and_shows_its_source()
    {
        Assert.Contains(Evaluate(8, []).Findings, f => f.RuleId == "scope.files");

        var labelled = Evaluate(8, ["gate:files=8"]);
        Assert.DoesNotContain(labelled.Findings, f => f.RuleId == "scope.files");
        Assert.Equal(["8 of 8 files (task label)", "8 of 150 source lines (default)"], labelled.Limits.Select(l => l.Text));

        var preset = Evaluate(3, [], new AutopilotConfig { WritablePaths = ["src/**", "tests/**"], Gate = new GateConfig { Preset = "normal" } });
        Assert.Equal("3 of 6 files (preset normal)", preset.Limits[0].Text);
    }

    [Fact]
    public void An_invalid_label_is_a_gate_warning_and_no_test_line_limit_exists()
    {
        var d = Evaluate(8, ["gate:files=none"]);

        Assert.Contains(d.Findings, f => f.RuleId == "scope.files");
        Assert.Contains(d.Warnings, w => w.RuleId == "gate.override");
        Assert.DoesNotContain(d.Findings, f => f.RuleId == "scope.test-lines");
    }
}
