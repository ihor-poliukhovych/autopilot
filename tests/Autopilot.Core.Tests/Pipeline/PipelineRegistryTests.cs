using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Tests.Pipeline;

public sealed class PipelineRegistryTests
{
    [Fact]
    public void Registry_has_exactly_simple_and_full()
    {
        Assert.Equal(["simple", "full"], PipelineRegistry.All.Select(d => d.Id));
        Assert.All(PipelineRegistry.All, d =>
        {
            Assert.False(string.IsNullOrWhiteSpace(d.Name));
            Assert.False(string.IsNullOrWhiteSpace(d.Description));
            Assert.All(d.Stages, s => Assert.NotEmpty(s.Steps));
        });
    }

    [Fact]
    public void Unknown_id_returns_nothing_or_a_clear_error()
    {
        Assert.Null(PipelineRegistry.Find("nope"));
        Assert.Null(PipelineRegistry.Find(null));
        var ex = Assert.Throws<ArgumentException>(() => PipelineRegistry.Get("nope"));
        Assert.Contains("simple, full", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Simple_has_the_steps_and_the_goal_check_after_code()
    {
        var steps = PipelineRegistry.Get("simple").Steps.ToList();
        Assert.Equal(["triage", "spec", "code", "goal-check", "review", "approve", "draft-pr"], steps.Select(s => s.Id));
        Assert.Equal("2", steps.Single(s => s.Id == "review").Parameters["rounds"]);
        Assert.Equal("build,tests", steps.Single(s => s.Id == "approve").Parameters["checks"]);
    }

    [Fact]
    public void Full_has_test_first_two_reviews_security_gate_merge_and_check()
    {
        var full = PipelineRegistry.Get("full");
        Assert.Equal(
            ["triage", "spec", "red-test", "fix", "green-test", "goal-check", "review-1", "review-2", "approve", "pool-branch", "recheck"],
            full.Steps.Select(s => s.Id));
        Assert.Equal(["red-test", "fix", "green-test", "goal-check"], full.Stages.Single(s => s.Id == "build").Steps.Select(s => s.Id));
        Assert.Contains("security-detectors", full.Steps.Single(s => s.Id == "approve").Parameters["checks"], StringComparison.Ordinal);
    }

    [Fact]
    public void Every_registered_pipeline_uses_only_implemented_steps_so_any_choice_can_run()
    {
        Assert.All(PipelineRegistry.All, d =>
        {
            Assert.All(d.Steps, s => Assert.Contains(s.Id, AutopilotPipeline.ImplementedStepIds));
            AutopilotPipeline.ValidateDefinition(d);
            AutopilotPipeline.ValidateDefinition(PipelineRegistry.Resolve(new AutopilotConfig { Pipeline = d.Id }));
        });
    }

    [Fact]
    public void Full_splits_its_review_into_two_deep_rounds_and_its_gate_runs_the_security_detectors()
    {
        var steps = PipelineRegistry.Get("full").Steps.ToList();
        var first = steps.Single(s => s.Id == "review-1").Parameters;
        var second = steps.Single(s => s.Id == "review-2").Parameters;
        Assert.Equal(("1", "2", "deep"), (first["round"], first["rounds"], first["reviewerDepth"]));
        Assert.Equal(("2", "2", "deep"), (second["round"], second["rounds"], second["reviewerDepth"]));
        Assert.True(Autopilot.Core.Gate.Detectors.SecurityDetectorGate.IsOn(steps.Single(s => s.Id == "approve").Parameters));
        Assert.False(Autopilot.Core.Gate.Detectors.SecurityDetectorGate.IsOn(PipelineRegistry.Get("simple").Steps.Single(s => s.Id == "approve").Parameters));
    }

    [Fact]
    public void Missing_pipeline_key_resolves_to_simple()
    {
        var config = ConfigLoader.Parse("{}");
        Assert.Equal("simple", config.Pipeline);
        Assert.Equal("simple", PipelineRegistry.Resolve(config).Id);
    }

    [Fact]
    public void Pipeline_key_round_trips_through_the_loader()
    {
        var config = ConfigLoader.Parse("""{ "pipeline": "full" }""");
        Assert.Equal("full", config.Pipeline);
        var again = ConfigLoader.Parse(ConfigLoader.Serialize(config));
        Assert.Equal("full", again.Pipeline);
        Assert.Equal("full", PipelineRegistry.Resolve(again).Id);

        var path = Path.Combine(Path.GetTempPath(), "autopilot-pipeline-" + Guid.NewGuid().ToString("N"), "autopilot.json");
        try
        {
            ConfigLoader.SaveFile(config, path);
            Assert.Equal("full", ConfigLoader.LoadFile(path).Pipeline);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    [Fact]
    public void Unknown_pipeline_id_is_a_config_problem_and_known_ids_are_not()
    {
        Assert.Contains(ConfigLoader.Validate(new AutopilotConfig { Pipeline = "turbo" }), p => p.Contains("pipeline is \"turbo\"", StringComparison.Ordinal));
        Assert.DoesNotContain(ConfigLoader.Validate(new AutopilotConfig()), p => p.StartsWith("pipeline", StringComparison.Ordinal));
        Assert.DoesNotContain(ConfigLoader.Validate(new AutopilotConfig { Pipeline = "full" }), p => p.StartsWith("pipeline", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("simple")]
    [InlineData("full")]
    public void Gate_settings_override_the_gate_step_parameters(string id)
    {
        var config = ConfigLoader.Parse($$"""
            { "pipeline": "{{id}}", "gate": { "maxFilesChanged": 3, "maxSourceLinesChanged": 50, "requireTestChange": false, "scope": "affected" } }
            """);
        var gate = PipelineRegistry.Resolve(config).Steps.Single(s => s.Id == "approve").Parameters;
        Assert.Equal("3", gate["maxFilesChanged"]);
        Assert.Equal("50", gate["maxSourceLinesChanged"]);
        Assert.Equal("false", gate["requireTestChange"]);
        Assert.Equal("affected", gate["scope"]);

        // The built-in definition itself is not changed.
        Assert.Equal("6", PipelineRegistry.Get(id).Steps.Single(s => s.Id == "approve").Parameters["maxFilesChanged"]);
    }
}
