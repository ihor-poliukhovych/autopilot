using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// The wizard shows a failed check's full output in an expandable block with a Copy button (task 591), run on the
/// real js/setupform.js in Node. When Node is not installed each test returns without asserting.
/// </summary>
public sealed class CheckOutputBlockTests
{
    private static JsonElement? Page(string scenario) => TasksHarness.Run(scenario, "wizard-harness.mjs");

    [Fact]
    public void The_full_output_is_in_a_closed_expandable_block_and_the_headline_and_explanations_show_at_once()
    {
        if (Page("check-output") is not { } r) return;
        Assert.Equal("python -m pytest failed (exit code 3) on a clean checkout", r.GetProperty("headline").GetString());
        Assert.Equal("details", r.GetProperty("blockTag").GetString());
        Assert.False(r.GetProperty("blockOpen").GetBoolean());
        Assert.Contains("Full output (6 lines)", r.GetProperty("summary").GetString());
        var explanations = r.GetProperty("explanations").EnumerateArray().Select(e => e.GetString() ?? string.Empty).ToArray();
        Assert.Equal(new[] { "pytest exit code 3: internal error", "dependencies are probably not installed, add a setup command" }, explanations);
        var output = r.GetProperty("outputText").GetString();
        Assert.Contains("ModuleNotFoundError", output);
        Assert.Contains("second output line", output);
        Assert.Contains("Full log:", output);
    }

    [Fact]
    public void The_copy_button_puts_the_whole_output_on_the_clipboard()
    {
        if (Page("check-output") is not { } r) return;
        Assert.Equal("Copy output", r.GetProperty("copyLabel").GetString());
        var copied = r.GetProperty("copied");
        Assert.Equal(1, copied.GetArrayLength());
        Assert.Equal(r.GetProperty("outputText").GetString(), copied[0].GetString());
        Assert.Equal("Copied", r.GetProperty("statusAfter").GetString());
    }

    [Fact]
    public void Without_a_clipboard_the_copy_button_says_so_instead_of_failing_silently()
    {
        if (Page("check-output-no-clipboard") is not { } r) return;
        Assert.Equal(0, r.GetProperty("copied").GetArrayLength());
        Assert.Contains("Copy failed", r.GetProperty("statusAfter").GetString());
    }
}
