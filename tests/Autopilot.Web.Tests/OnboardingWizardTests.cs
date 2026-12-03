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

    [Fact]
    public void Signed_in_shows_no_notice_and_checks_the_account_once()
    {
        if (Page("account-signed-in") is not { } r) return;
        var first = r.GetProperty("first");
        Assert.False(first.GetProperty("notice").GetBoolean());
        Assert.False(first.GetProperty("analyzeDisabled").GetBoolean());
        Assert.False(first.GetProperty("checkAgain").GetBoolean());
        Assert.Equal(1, r.GetProperty("accountCalls").GetInt32());
        Assert.Equal(0, r.GetProperty("otherCalls").GetArrayLength());
    }

    [Fact]
    public void Not_signed_in_shows_the_sign_in_command_and_check_again_but_keeps_analyze_on()
    {
        if (Page("account-not-signed-in") is not { } r) return;
        var first = r.GetProperty("first");
        Assert.True(first.GetProperty("notice").GetBoolean());
        Assert.False(first.GetProperty("analyzeDisabled").GetBoolean()); // never held back by the sign-in check
        Assert.True(first.GetProperty("checkAgain").GetBoolean());
        Assert.True(first.GetProperty("signIn").GetBoolean());
        Assert.True(first.GetProperty("commandBox").GetBoolean());
        Assert.Contains("not signed in", first.GetProperty("text").GetString());
        Assert.Contains("not signed in", first.GetProperty("state").GetString());
        Assert.Equal(0, r.GetProperty("otherCalls").GetArrayLength());
    }

    [Fact]
    public void Unknown_says_the_check_failed_and_never_claims_signed_in()
    {
        if (Page("account-unknown") is not { } r) return;
        var first = r.GetProperty("first");
        Assert.Contains("Could not check", first.GetProperty("text").GetString());
        Assert.Contains("PATH", first.GetProperty("text").GetString());
        Assert.False(first.GetProperty("claimsSignedIn").GetBoolean());
        Assert.True(first.GetProperty("checkAgain").GetBoolean());
        Assert.False(first.GetProperty("analyzeDisabled").GetBoolean()); // never held back by the sign-in check
        Assert.Contains("could not be checked", first.GetProperty("state").GetString());
    }

    [Theory]
    [InlineData("account-status-timeout")]
    [InlineData("account-probe-timeout")]
    [InlineData("account-cli-missing")]
    [InlineData("account-not-boolean")]
    public void The_servers_timeout_missing_cli_and_malformed_answers_are_unknown_not_signed_out(string scenario)
    {
        if (Page(scenario) is not { } r) return;
        var first = r.GetProperty("first");
        Assert.Contains("Could not check", first.GetProperty("text").GetString());
        Assert.False(first.GetProperty("claimsSignedIn").GetBoolean());
        Assert.False(first.GetProperty("signIn").GetBoolean());
        Assert.True(first.GetProperty("checkAgain").GetBoolean());
        Assert.False(first.GetProperty("analyzeDisabled").GetBoolean()); // never held back by the sign-in check
    }

    [Fact]
    public void A_failed_real_call_after_a_stored_profile_is_not_signed_in()
    {
        if (Page("account-real-call-failed") is not { } r) return;
        var first = r.GetProperty("first");
        Assert.Contains("not signed in", first.GetProperty("text").GetString());
        Assert.True(first.GetProperty("signIn").GetBoolean());
        Assert.False(first.GetProperty("analyzeDisabled").GetBoolean()); // never held back by the sign-in check
    }

    [Fact]
    public void Check_again_after_signing_in_removes_the_notice()
    {
        if (Page("account-check-again") is not { } r) return;
        Assert.False(r.GetProperty("first").GetProperty("analyzeDisabled").GetBoolean());
        var after = r.GetProperty("after");
        Assert.False(after.GetProperty("notice").GetBoolean());
        Assert.False(after.GetProperty("analyzeDisabled").GetBoolean());
        Assert.Contains("signed in", after.GetProperty("state").GetString());
        Assert.Equal(2, r.GetProperty("accountCallsAfter").GetInt32());
        Assert.Equal(1, r.GetProperty("analyzed").GetInt32());
    }

    [Fact]
    public void While_the_account_check_is_pending_analyze_is_on_and_a_click_analyzes_at_once()
    {
        if (Page("account-held") is not { } r) return;
        Assert.False(r.GetProperty("duringDisabled").GetBoolean());
        Assert.Contains("checking", r.GetProperty("duringState").GetString());
        Assert.Equal(1, r.GetProperty("duringAnalyzePosts").GetInt32());
        Assert.Equal(1, r.GetProperty("accountCallsDuring").GetInt32());
        Assert.Equal(1, r.GetProperty("accountCalls").GetInt32());
    }

    [Fact]
    public void Analyze_works_while_signed_out()
    {
        if (Page("account-blocked-click") is not { } r) return;
        Assert.False(r.GetProperty("disabled").GetBoolean());
        Assert.Equal(1, r.GetProperty("posts").GetInt32());
    }

    [Fact]
    public void A_signed_in_answer_is_kept_for_ten_minutes()
    {
        if (Page("account-cached") is not { } r) return;
        Assert.Equal(1, r.GetProperty("first").GetInt32());
        Assert.Equal(1, r.GetProperty("afterBack").GetInt32());   // back to the folder step: no new read, no waiting
        Assert.Equal(1, r.GetProperty("afterReopen").GetInt32()); // the page opened again within ten minutes
        Assert.Equal(2, r.GetProperty("afterExpiry").GetInt32()); // after ten minutes it is read again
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
