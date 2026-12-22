using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Prompts;
using Autopilot.Core.Review;
using Xunit;

namespace Autopilot.Core.Tests.Review;

/// <summary>
/// Task 203: false positives stay out of review findings, by code. The reviewer answers below are saved outputs of a reviewer
/// that mixes real defects with the noise people learn to ignore; no model is called.
/// </summary>
public sealed class ReviewNoiseTests
{
    private static AgentRunResult Run(string json) =>
        new(true, json, null, 1, new TokenUsage(0, 0, 0, 0), TimeSpan.Zero, null, null);

    private static string Finding(string severity, string text, string file = "src/Calc.cs", int line = 10, string? scenario = "Add(2, 3) returns 6.", string? ruleId = null, string? fix = "Return a + b.") =>
        JsonSerializer.Serialize(new { severity, file, line, text, scenario, ruleId, fix });

    private static ReviewResult Parse(string verdict, string[] findings, ISet<string>? seen = null, string notes = "[]")
    {
        Assert.True(OutputParser.TryParseReview(Run($$"""{"verdict":"{{verdict}}","findings":[{{string.Join(",", findings)}}],"notes":{{notes}}}"""), out var review, out var error, seen), error);
        return review;
    }

    [Fact]
    public void A_saved_review_posts_no_style_only_finding_and_keeps_every_real_defect()
    {
        var review = Parse("request-changes",
        [
            Finding("major", "Add returns the wrong sum for positive numbers.", line: 12),
            Finding("blocker", "The acceptance test for negative numbers is deleted.", file: "tests/CalcTests.cs", line: 4, scenario: "Add(-1, 1) is no longer tested.", fix: "Restore the test."),
            Finding("minor", "Consider renaming this variable to something clearer.", line: 3, scenario: "Reads badly.", fix: "Rename it."),
            Finding("minor", "Unused import System.Linq.", line: 1, scenario: "Compiler warning.", fix: "Remove it."),
            Finding("major", "Missing a comment on the public method.", line: 9, scenario: "No doc.", fix: "Add a comment."),
            Finding("minor", "Prefer const over let here.", file: "src/app.ts", line: 8, scenario: "It is never reassigned.", fix: "Use const."),
        ]);

        Assert.Equal(2, review.Findings.Count);
        Assert.Contains(review.Findings, f => f.Contains("wrong sum", StringComparison.Ordinal));
        Assert.Contains(review.Findings, f => f.Contains("negative numbers is deleted", StringComparison.Ordinal));
        Assert.All(review.Dropped!, d => Assert.Contains("linters", d.Reason, StringComparison.Ordinal));
        Assert.Equal(4, review.Dropped!.Count);
        Assert.Null(review.Notes);
    }

    [Theory]
    [InlineData("""{"severity":"major","file":"src/A.cs","line":5,"text":"Wrong result.","fix":"Fix it."}""", "no failing scenario or rule id")]
    [InlineData("""{"severity":"major","file":"src/A.cs","line":5,"text":"Wrong result.","scenario":"   ","fix":"Fix it."}""", "no failing scenario or rule id")]
    [InlineData("""{"severity":"major","file":"","line":5,"text":"Wrong result.","scenario":"x gives y","fix":"Fix it."}""", "no file and line")]
    [InlineData("""{"severity":"major","file":"src/A.cs","line":0,"text":"Wrong result.","scenario":"x gives y","fix":"Fix it."}""", "no file and line")]
    [InlineData("""{"severity":"major","file":"src/A.cs","text":"Wrong result.","scenario":"x gives y","fix":"Fix it."}""", "no file and line")]
    [InlineData("""{"severity":"major","file":"src/A.cs","line":5,"text":"Wrong result.","scenario":"x gives y"}""", "no suggested fix")]
    public void A_finding_without_a_file_and_line_a_scenario_or_rule_and_a_fix_is_dropped_by_code(string finding, string reason)
    {
        var review = Parse("request-changes", [finding]);

        Assert.Empty(review.Findings);
        var dropped = Assert.Single(review.Dropped!);
        Assert.Equal(reason, dropped.Reason);
    }

    [Fact]
    public void A_violated_rule_id_is_evidence_without_a_scenario()
    {
        var review = Parse("request-changes", [Finding("major", "The acceptance test for rounding is not proven by any test.", scenario: null, ruleId: "AT-2")]);

        var finding = Assert.Single(review.Findings);
        Assert.Contains("Rule: AT-2.", finding, StringComparison.Ordinal);
        Assert.Null(review.Dropped);
    }

    [Theory]
    [InlineData("Possible null value here.")]
    [InlineData("This might throw when the list is empty.")]
    [InlineData("Consider handling the empty list.")]
    public void A_possible_might_or_consider_finding_is_dropped_as_speculative(string text)
    {
        var review = Parse("request-changes", [Finding("major", text)]);

        Assert.Empty(review.Findings);
        Assert.Contains("speculative", Assert.Single(review.Dropped!).Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_rule_id_keeps_a_finding_whose_words_look_like_style()
    {
        var review = Parse("request-changes", [Finding("major", "Wrong naming of the public API breaks the contract.", scenario: null, ruleId: "AT-1")]);

        Assert.Single(review.Findings);
    }

    [Fact]
    public void Repeated_findings_of_one_round_are_merged()
    {
        var review = Parse("request-changes",
        [
            Finding("major", "Add returns the wrong sum.", line: 12),
            Finding("major", "Add returns the wrong sum.", line: 12),
            Finding("blocker", "Add returns the wrong sum.", line: 13),
        ]);

        Assert.Single(review.Findings);
        Assert.Equal(2, review.Dropped!.Count);
        Assert.All(review.Dropped!, d => Assert.Contains("duplicate", d.Reason, StringComparison.Ordinal));
    }

    [Fact]
    public void A_finding_that_comes_again_in_a_later_round_is_kept_once_and_marked_as_still_open()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var round1 = Parse("request-changes", [Finding("major", "Add returns the wrong sum.", line: 12)], seen);
        var round2 = Parse("request-changes", [Finding("major", "Add returns the wrong sum.", line: 14), Finding("major", "Subtract ignores the sign.", line: 20, scenario: "Subtract(1, 2) returns 1.")], seen);

        Assert.DoesNotContain("Still open", Assert.Single(round1.Findings), StringComparison.Ordinal);
        Assert.Equal(2, round2.Findings.Count);
        Assert.Single(round2.Findings, f => f.StartsWith("Still open from an earlier round:", StringComparison.Ordinal));
        Assert.Null(round2.Dropped);
    }

    [Fact]
    public void At_most_five_blocker_or_major_findings_survive_a_round_the_most_serious_first()
    {
        var majors = Enumerable.Range(1, 5).Select(i => Finding("major", $"Wrong result number {i}.", file: $"src/F{i}.cs", line: i, scenario: $"Input {i} gives the wrong result."));
        var review = Parse("request-changes", [.. majors, Finding("blocker", "A secret is committed.", file: "src/Secrets.cs", line: 1, scenario: "The key is in the diff.")]);

        Assert.Equal(5, review.Findings.Count);
        Assert.Contains("A secret is committed.", review.Findings[0], StringComparison.Ordinal);
        var dropped = Assert.Single(review.Dropped!);
        Assert.Equal(ReviewFindingFilter.OverLimitReason, dropped.Reason);
        Assert.Contains("Wrong result number 5.", dropped.Finding, StringComparison.Ordinal);
    }

    [Fact]
    public void Minor_findings_are_collected_in_one_note_and_never_block()
    {
        var review = Parse("approve",
        [
            Finding("minor", "The loop recomputes the length each time.", line: 5, scenario: "A 1e6 item list is walked twice."),
            Finding("minor", "The error message omits the id.", line: 6, scenario: "Fail(7) prints 'failed'."),
        ], notes: """["src/A.cs: another remark."]""");

        Assert.Empty(review.Findings);
        Assert.Equal(ReviewVerdict.Approve, review.Verdict);
        Assert.Equal(2, review.Notes!.Count);
        Assert.Equal("src/A.cs: another remark.", review.Notes[0]);
        Assert.StartsWith("Minor findings (2):", review.Notes[1], StringComparison.Ordinal);
    }

    [Fact]
    public void An_approving_reviewer_with_a_surviving_major_finding_has_it_as_a_note()
    {
        var review = Parse("approve", [Finding("major", "Add returns the wrong sum.")]);

        Assert.Empty(review.Findings);
        Assert.Contains("wrong sum", Assert.Single(review.Notes!), StringComparison.Ordinal);
    }

    [Fact]
    public void The_model_s_verdict_is_never_changed_and_the_dropped_findings_say_why_a_request_changes_still_rejects()
    {
        var review = Parse("request-changes", [Finding("major", "Maybe this is slow.", scenario: "unknown")]);

        Assert.Equal(ReviewVerdict.RequestChanges, review.Verdict);
        Assert.Empty(review.Findings);
        Assert.Single(review.Dropped!);

        var decision = MergeGate.Evaluate(
            new GateInput([], new TestFacts(true, true, 1, 2, 0, "ok"),
                new Evidence("1", null, new SelfReview("done", ["T"], []), review)),
            new Autopilot.Core.Config.AutopilotConfig());
        Assert.Contains(decision.Findings, f => f.RuleId == "evidence.review");

        var message = Autopilot.Core.Pipeline.AutopilotPipeline.RejectedMessage(decision, review.Findings, review.Dropped);
        Assert.Contains("code dropped", message, StringComparison.Ordinal);
        Assert.Contains("speculative", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"verdict":"request-changes","findings":["src/A.cs: off by one"]}""")]
    [InlineData("""{"verdict":"request-changes","findings":[{"severity":"huge","text":"x"}]}""")]
    [InlineData("""{"verdict":"request-changes","findings":[{"severity":"major"}]}""")]
    [InlineData("""{"verdict":"request-changes"}""")]
    [InlineData("""{"verdict":"maybe","findings":[]}""")]
    public void An_answer_that_does_not_match_the_schema_is_invalid_not_empty(string json)
    {
        Assert.False(OutputParser.TryParseReview(Run(json), out var review, out var error));
        Assert.Null(review);
        Assert.NotEmpty(error);
    }

    [Fact]
    public void The_win_and_shipping_risk_ratings_are_read_with_their_reasons_and_a_missing_or_unknown_one_is_null()
    {
        Assert.True(OutputParser.TryParseReview(Run("""{"verdict":"approve","findings":[],"win":{"level":"High","reason":"Runs on every request."},"shippingRisk":{"level":"low","reason":"Small diff."}}"""), out var rated, out var error), error);
        Assert.Equal(new ChangeRating("high", "Runs on every request."), rated.Win);
        Assert.Equal(new ChangeRating("low", "Small diff."), rated.ShippingRisk);

        Assert.True(OutputParser.TryParseReview(Run("""{"verdict":"approve","findings":[],"shippingRisk":{"level":"severe","reason":"x"}}"""), out var unrated, out _));
        Assert.Null(unrated.Win);
        Assert.Null(unrated.ShippingRisk);
    }

    [Fact]
    public void The_reviewer_prompt_leaves_out_what_linters_cover_and_asks_for_evidence()
    {
        var prompt = PromptLibrary.SystemPrompt(AgentRole.Reviewer);

        Assert.Contains("linters and analyzers", prompt, StringComparison.Ordinal);
        Assert.Contains("scenario", prompt, StringComparison.Ordinal);
        Assert.Contains("`fix`", prompt, StringComparison.Ordinal);
        Assert.Contains("At most 5", prompt, StringComparison.Ordinal);

        // ADR 0246: two separate ratings, and what "low shipping risk" means.
        Assert.Contains("`win`", prompt, StringComparison.Ordinal);
        Assert.Contains("`shippingRisk`", prompt, StringComparison.Ordinal);
        Assert.Contains("low means the exact current diff would be shipped as it is, with no fix, extra test or caveat", prompt, StringComparison.Ordinal);
        Assert.Contains("A green gate, green CI or bot approvals alone do not make a change low risk", prompt, StringComparison.Ordinal);
        Assert.Contains("The severity of the problem the task fixes does not raise or lower this rating", prompt, StringComparison.Ordinal);

        var schema = PromptLibrary.OutputSchema(AgentRole.Reviewer);
        using var doc = JsonDocument.Parse(schema);
        var item = doc.RootElement.GetProperty("properties").GetProperty("findings").GetProperty("items");
        Assert.Equal(["severity", "file", "line", "text", "fix"], item.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void The_second_opinion_drops_a_finding_without_evidence_a_fix_or_with_speculation()
    {
        var run = Run("""
            {"findings":[
              {"file":"src/A.cs","line":3,"text":"Overflow on large input.","scenario":"Add(int.MaxValue, 1) wraps.","fix":"Use checked."},
              {"file":"src/A.cs","line":4,"text":"Wrong result.","fix":"Fix it."},
              {"file":"src/A.cs","line":5,"text":"Wrong result.","scenario":"x gives y"},
              {"file":"src/A.cs","line":6,"text":"This might fail.","scenario":"unclear","fix":"Guard it."},
              {"file":"src/A.cs","line":7,"text":"Unused import.","scenario":"warning","fix":"Remove."}
            ]}
            """);

        Assert.True(OutputParser.TryParseSecondOpinion(run, "m", out var opinion, out _));

        var kept = Assert.Single(opinion.Findings);
        Assert.Equal(3, kept.Line);
        Assert.Equal("Use checked.", kept.Fix);
    }
}
