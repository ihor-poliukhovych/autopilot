using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Tests;

/// <summary>The one list of the pipeline steps and the alias lookup (task 635, ADR 0095).</summary>
public sealed class PipelineDisplayStepsTests
{
    [Fact]
    public void The_registry_has_the_seven_steps_in_order_and_Verify_has_dev_and_prod()
    {
        Assert.Equal(["intake", "spec", "build", "approve", "merge", "verify", "done"], PipelineDisplaySteps.All.Select(s => s.Id));
        Assert.Equal(["Triage", "Spec", "Build", "Gate", "Merge", "Verify", "Done"], PipelineDisplaySteps.All.Select(s => s.Name));
        Assert.Equal(["dev", "prod"], PipelineDisplaySteps.Find("verify")!.SubSteps.Select(s => s.Id));
        Assert.All(PipelineDisplaySteps.All.Where(s => s.Id != "verify"), s => Assert.Empty(s.SubSteps));
    }

    [Theory]
    [InlineData("Start", "Triage")]
    [InlineData("Intake", "Triage")]
    [InlineData("intake", "Triage")]
    [InlineData("Qualify", "Triage")]
    [InlineData("QUALIFY", "Triage")]
    [InlineData("Implement", "Build")]
    [InlineData("implement", "Build")]
    [InlineData("Verify dev", "Verify")]
    [InlineData("verify PROD", "Verify")]
    [InlineData("Gate", "Gate")]
    [InlineData("Approve", "Gate")]
    [InlineData("draft-pr", "Merge")]
    [InlineData("review-guide", "Merge")]
    [InlineData("Review", "Build")]
    [InlineData("Merge", "Merge")]
    [InlineData("Done", "Done")]
    [InlineData("triage", "Triage")]
    [InlineData("spec", "Spec")]
    [InlineData("builder", "Build")]
    [InlineData("build, slice 2 of 4: title", "Build")]
    [InlineData("setup", "Build")]
    [InlineData("red-test", "Build")]
    [InlineData("goal-check", "Build")]
    [InlineData("conflicts", "Build")]
    [InlineData("reviewer", "Build")]
    [InlineData("review round 2", "Build")]
    [InlineData("second-opinion", "Build")]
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
