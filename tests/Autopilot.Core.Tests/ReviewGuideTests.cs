using Autopilot.Core.Gate;
using Autopilot.Core.Local;

namespace Autopilot.Core.Tests;

public sealed class ReviewGuideTests
{
    private static string FileDiff(string path, int added, int removed) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1,1 +1,1 @@\n"
        + string.Concat(Enumerable.Repeat("-old\n", removed)) + string.Concat(Enumerable.Repeat("+new\n", added));

    private const string Big = "src/Big.cs";
    private const string Small = "src/Small.cs";
    private const string Risky = "src/Risky.csproj";
    private const string Doubted = "src/Doubted.cs";
    private const string Test = "tests/BigTests.cs";
    private const string Other = "src/Other.cs";

    private static string Diff() => string.Concat(
        FileDiff(Test, 50, 0), FileDiff(Small, 1, 1), FileDiff(Big, 20, 5),
        FileDiff(Doubted, 2, 0), FileDiff(Risky, 1, 0), FileDiff(Other, 3, 3));

    private static GateDecision Decision() => new(GateOutcome.Passed,
        [new GateFinding("size", $"{Other} is large"), new GateFinding("risk.path", $"{Risky} needs a person", HighRisk: true)]);

    [Fact]
    public void Files_are_picked_high_risk_first_then_findings_doubts_and_biggest_source_with_tests_last()
    {
        var files = ReviewGuide.SelectFiles(Diff(), Decision(), [$"not sure about {Doubted}"]);

        Assert.Equal([Risky, Other, Doubted, Big, Small], files.Select(f => f.Path));
        Assert.Equal((20, 5), (files[3].Added, files[3].Removed));
        Assert.Contains("high-risk", files[0].Reason);
    }

    [Fact]
    public void Selection_is_capped_and_stable()
    {
        var diff = string.Concat(Enumerable.Range(0, 9).Select(i => FileDiff($"src/F{i}.cs", 1, 0)));

        var first = ReviewGuide.SelectFiles(diff, new GateDecision(GateOutcome.Passed, []), null);

        Assert.Equal(ReviewGuide.MaxFiles, first.Count);
        Assert.Equal(first.Select(f => f.Path), ReviewGuide.SelectFiles(diff, new GateDecision(GateOutcome.Passed, []), null).Select(f => f.Path));
    }

    [Fact]
    public void Pull_request_text_has_the_review_guide_with_doubts_and_tests()
    {
        var evidence = new Evidence("1", null, new SelfReview("Done.", ["T.One"], ["unsure about X"]), new ReviewResult(ReviewVerdict.Approve, []));
        var request = new PublishRequest(new WorkItem("1", "task", "body", []), "autopilot/1", Diff(), Decision(), evidence);

        var text = LocalPublisher.PullRequestText(request);

        Assert.Contains("## Review guide", text);
        Assert.Contains($"`{Risky}`", text);
        var guide = text[text.IndexOf("## Review guide", StringComparison.Ordinal)..text.IndexOf("## Work item", StringComparison.Ordinal)];
        Assert.Contains("unsure about X", guide);
        Assert.Contains("T.One", guide);
    }

    [Fact]
    public void Wording_is_prose_only_and_does_not_change_the_listed_files()
    {
        var plain = ReviewGuide.Render(Diff(), Decision(), null);
        var worded = ReviewGuide.Render(Diff(), Decision(), null, "# Heading\n- a list item\nLook at the risky file first.\n```x```");

        Assert.Contains("a list item Look at the risky file first.", worded);
        Assert.DoesNotContain("# Heading", worded);
        Assert.Equal(plain, ReviewGuide.Render(Diff(), Decision(), null, "  "));
        Assert.Equal(
            plain.Split('\n').Where(l => l.StartsWith("- `", StringComparison.Ordinal)),
            worded.Split('\n').Where(l => l.StartsWith("- `", StringComparison.Ordinal)));
    }

    [Fact]
    public void Facts_prompt_holds_the_code_selected_files_and_no_diff_text()
    {
        var prompt = ReviewGuide.FactsPrompt(Diff(), Decision(), new SelfReview("s", ["T.One"], ["unsure about X"]));

        Assert.Contains(Risky, prompt);
        Assert.Contains("unsure about X", prompt);
        Assert.DoesNotContain("+new", prompt);
    }

    [Fact]
    public void Guide_with_no_diff_still_renders()
    {
        var text = ReviewGuide.Render(string.Empty, new GateDecision(GateOutcome.Passed, []), null);

        Assert.Contains("## Review guide", text);
        Assert.Contains("(no changed files found)", text);
    }
}
