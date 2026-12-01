using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// The add-project wizard has no analysis block and starts no analysis, run on the real js/wizard.js in Node
/// (tests/Autopilot.Web.Tests/js/wizard-harness.mjs). When Node is not installed each test returns without asserting.
/// </summary>
public sealed class OnboardingWizardTests
{
    private static JsonElement? Page(string scenario) => TasksHarness.Run(scenario, "wizard-harness.mjs");

    [Theory]
    [InlineData("analysis-skip")]
    [InlineData("summary-analysis-skip")]
    public void The_wizard_renders_no_analysis_block_and_reads_no_estimate(string scenario)
    {
        if (Page(scenario) is not { } r) return;
        Assert.Equal(0, r.GetProperty("analysisParts").GetArrayLength());
        Assert.False(r.GetProperty("analysisText").GetBoolean());
        Assert.Equal(0, r.GetProperty("estimateCalls").GetInt32());
    }

    [Theory]
    [InlineData("analysis-skip")]
    [InlineData("summary-analysis-skip")]
    public void Adding_the_project_starts_no_analysis(string scenario)
    {
        if (Page(scenario) is not { } r) return;
        Assert.Equal(1, r.GetProperty("projects").GetInt32());
        Assert.Equal(0, r.GetProperty("starts").GetArrayLength());
        Assert.Equal("[\"POST /projects\"]", r.GetProperty("order").GetRawText());
        Assert.Equal("[\"p/demo/tasks\"]", r.GetProperty("goes").GetRawText());
    }
}
