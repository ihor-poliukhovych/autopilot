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

        Assert.Equal([Risky, Other, Doubted, Big, Small, Test], files.Select(f => f.Path));
        Assert.Equal((20, 5), (files[3].Added, files[3].Removed));
        Assert.Contains("high-risk", files[0].Reason);
    }

    [Fact]
    public void Configured_risk_paths_come_first_and_tests_come_last_even_with_many_source_files()
    {
        var diff = string.Concat(Enumerable.Range(0, 9).Select(i => FileDiff($"src/F{i}.cs", 10 + i, 0)))
            + FileDiff("config/secret.json", 1, 0) + FileDiff("tests/ATests.cs", 3, 0) + FileDiff("tests/BTests.cs", 9, 0) + FileDiff("tests/CTests.cs", 1, 0);

        var files = ReviewGuide.SelectFiles(diff, new GateDecision(GateOutcome.Passed, []), null, ["config/**"]);

        Assert.Equal("config/secret.json", files[0].Path);
        Assert.Contains("risk path", files[0].Reason);
        Assert.Equal(ReviewGuide.MaxFiles + ReviewGuide.MaxTestFiles, files.Count);
        Assert.Equal(["tests/BTests.cs", "tests/ATests.cs"], files.Skip(ReviewGuide.MaxFiles).Select(f => f.Path));
        Assert.All(files.Take(ReviewGuide.MaxFiles), f => Assert.DoesNotContain("tests/", f.Path));
    }

    [Fact]
    public void Configured_test_paths_mark_a_file_as_a_test()
    {
        var diff = FileDiff("src/A.cs", 1, 0) + FileDiff("spec/ThingSpec.cs", 5, 0);

        var files = ReviewGuide.SelectFiles(diff, new GateDecision(GateOutcome.Passed, []), null, null, ["spec/**"]);

        Assert.Equal(["src/A.cs", "spec/ThingSpec.cs"], files.Select(f => f.Path));
    }

    private static Evidence FullEvidence() => new("1",
        new TriageResult(TriageLabel.AgentReady, "small and clear", ["criterion one", "criterion two"], RiskLevel.Low),
        new SelfReview("Done.", ["T.One"], ["unsure about X"]),
        new ReviewResult(ReviewVerdict.Approve, [], null, ["note from reviewer"]));

    [Fact]
    public void Guide_lists_triage_reason_criteria_doubts_and_reviewer_notes()
    {
        var text = ReviewGuide.Render(Diff(), Decision(), FullEvidence());

        Assert.Contains("small and clear", text);
        Assert.Contains("criterion one", text);
        Assert.Contains("criterion two", text);
        Assert.Contains("unsure about X", text);
        Assert.Contains("note from reviewer", text);
        Assert.DoesNotContain("(none)", text.Split("Tests that prove it:")[0]);
    }

    [Fact]
    public void Parts_with_no_data_show_none()
    {
        var evidence = new Evidence("1", null, new SelfReview("Done.", [], []), new ReviewResult(ReviewVerdict.Approve, []));

        var text = ReviewGuide.Render(Diff(), Decision(), evidence);

        foreach (var title in new[] { "Triage reason:", "Acceptance criteria (from triage):", "Doubts of the implementer:", "Reviewer notes:", "Tests that prove it:" })
        {
            var from = text.IndexOf(title, StringComparison.Ordinal);
            Assert.True(from >= 0, title);
            Assert.StartsWith("- (none)", text[(from + title.Length)..].TrimStart());
        }
    }

    [Fact]
    public void Facts_prompt_holds_triage_and_review_facts_and_risk_path_files()
    {
        var prompt = ReviewGuide.FactsPrompt(Diff(), Decision(), FullEvidence(), ["src/Other.cs"]);

        Assert.Contains("small and clear", prompt);
        Assert.Contains("criterion one", prompt);
        Assert.Contains("note from reviewer", prompt);
        Assert.Contains("matches a risk path", prompt);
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
        var prompt = ReviewGuide.FactsPrompt(Diff(), Decision(), new Evidence("1", null, new SelfReview("s", ["T.One"], ["unsure about X"]), null));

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
