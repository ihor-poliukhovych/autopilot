using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// The onboarding analysis step of the add-project wizard, run on the real js/wizard.js in Node
/// (tests/Autopilot.Web.Tests/js/wizard-harness.mjs). When Node is not installed each test returns without asserting.
/// </summary>
public sealed class OnboardingWizardTests
{
    private static JsonElement? Page(string scenario) => TasksHarness.Run(scenario, "wizard-harness.mjs");

    [Fact]
    public void The_review_page_shows_the_estimate_and_an_unticked_confirm()
    {
        if (Page("analysis-skip") is not { } r) return;
        Assert.Equal(1, r.GetProperty("estimateCalls").GetInt32());
        var estimate = r.GetProperty("estimate").GetString();
        Assert.Contains("1 agent run", estimate);
        Assert.Contains("30 steps", estimate);
        Assert.Contains("200,000 tokens", estimate);
        Assert.False(r.GetProperty("boxChecked").GetBoolean());
        Assert.True(r.GetProperty("boxEnabled").GetBoolean());
    }

    [Fact]
    public void Skipping_the_confirm_creates_the_project_without_starting_the_analysis()
    {
        if (Page("analysis-skip") is not { } r) return;
        Assert.Equal(1, r.GetProperty("projects").GetInt32());
        Assert.Equal(0, r.GetProperty("starts").GetArrayLength());
        Assert.Equal("[\"POST /projects\"]", r.GetProperty("order").GetRawText());
        Assert.Equal("[\"p/demo/tasks\"]", r.GetProperty("goes").GetRawText());
    }

    [Theory]
    [InlineData("analysis-confirm")]
    [InlineData("summary-analysis-confirm")]
    public void A_ticked_confirm_starts_the_analysis_with_the_confirm_flag_after_the_project_is_created(string scenario)
    {
        if (Page(scenario) is not { } r) return;
        Assert.True(r.GetProperty("createEnabledAfterTick").GetBoolean());
        Assert.False(r.GetProperty("outdatedAfterTick").GetBoolean());
        Assert.Equal("[\"POST /projects\",\"POST /projects/demo/onboarding/start\"]", r.GetProperty("order").GetRawText());
        var start = Assert.Single(r.GetProperty("starts").EnumerateArray());
        Assert.True(start.GetProperty("confirm").GetBoolean());
        Assert.Equal("[\"p/demo/tasks\"]", r.GetProperty("goes").GetRawText());
    }
}
