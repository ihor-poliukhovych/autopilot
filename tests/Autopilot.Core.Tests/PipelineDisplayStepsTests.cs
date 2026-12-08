using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Tests;

/// <summary>The one list of the pipeline steps and the alias lookup (task 635, ADR 0095).</summary>
public sealed class PipelineDisplayStepsTests
{
    [Fact]
    public void The_registry_has_the_nine_steps_in_order_and_Verify_has_dev_and_prod()
    {
        Assert.Equal(["intake", "triage", "spec", "build", "review", "approve", "merge", "verify", "done"], PipelineDisplaySteps.All.Select(s => s.Id));
        Assert.Equal(["Intake", "Triage", "Spec", "Build", "Review", "Approve", "Merge", "Verify", "Done"], PipelineDisplaySteps.All.Select(s => s.Name));
        Assert.Equal(["dev", "prod"], PipelineDisplaySteps.Find("verify")!.SubSteps.Select(s => s.Id));
        Assert.All(PipelineDisplaySteps.All.Where(s => s.Id != "verify"), s => Assert.Empty(s.SubSteps));
    }

    [Theory]
    [InlineData("Start", "Intake")]
    [InlineData("Qualify", "Triage")]
    [InlineData("QUALIFY", "Triage")]
    [InlineData("Implement", "Build")]
    [InlineData("implement", "Build")]
    [InlineData("Verify dev", "Verify")]
    [InlineData("verify PROD", "Verify")]
    [InlineData("Gate", "Approve")]
    [InlineData("Publish", "Approve")]
    [InlineData("Review", "Review")]
    [InlineData("Merge", "Merge")]
    [InlineData("Done", "Done")]
    [InlineData("triage", "Triage")]
    [InlineData("spec", "Spec")]
    [InlineData("implementer", "Build")]
    [InlineData("implementer, slice 2 of 4: title", "Build")]
    [InlineData("setup", "Build")]
    [InlineData("red-test", "Build")]
    [InlineData("goal-check", "Build")]
    [InlineData("conflicts", "Build")]
    [InlineData("reviewer", "Review")]
    [InlineData("reviewer round 2", "Review")]
    [InlineData("second-opinion", "Review")]
    [InlineData("waiting to merge", "Merge")]
    [InlineData("merging", "Merge")]
    public void An_old_or_runner_name_reads_as_its_step_ignoring_case(string stored, string step) =>
        Assert.Equal(step, PipelineDisplaySteps.NameFor(stored));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("master")]
    [InlineData("Deploy")]
    public void An_unknown_name_gives_null(string? name)
    {
        Assert.Null(PipelineDisplaySteps.IdOf(name));
        Assert.Null(PipelineDisplaySteps.NameFor(name));
    }
}
