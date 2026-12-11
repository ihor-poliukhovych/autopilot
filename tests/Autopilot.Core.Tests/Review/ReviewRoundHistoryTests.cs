using Autopilot.Core;
using Autopilot.Core.Prompts;
using Autopilot.Core.Review;
using Xunit;

namespace Autopilot.Core.Tests.Review;

/// <summary>Task 774: stable finding ids per round and the per-round history file.</summary>
public sealed class ReviewRoundHistoryTests
{
    [Fact]
    public void Ids_start_at_one_in_each_round_and_follow_the_order_of_the_findings()
    {
        var first = ReviewRoundHistory.AssignIds(1, ["a", "b"]);
        var second = ReviewRoundHistory.AssignIds(2, ["c"]);

        Assert.Equal(["R1-F1", "R1-F2"], first.Select(f => f.Id));
        Assert.Equal(["a", "b"], first.Select(f => f.Text));
        Assert.Equal(["R2-F1"], second.Select(f => f.Id));
    }

    [Fact]
    public async Task The_history_gets_one_record_per_round_and_keeps_the_earlier_ones()
    {
        var folder = Path.Combine(Path.GetTempPath(), "review-rounds-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            await ReviewRoundHistory.AppendAsync(folder, 1, new ReviewResult(ReviewVerdict.RequestChanges, ["x", "y"]));
            await ReviewRoundHistory.AppendAsync(folder, 2, new ReviewResult(ReviewVerdict.Approve, []));

            var records = await ReviewRoundHistory.ReadAsync(folder);
            Assert.Equal(2, records.Count);
            Assert.Equal(1, records[0].Round);
            Assert.Equal("request-changes", records[0].Verdict);
            Assert.Equal(["R1-F1", "R1-F2"], records[0].Findings.Select(f => f.Id));
            Assert.All(records[0].Findings, f => Assert.False(string.IsNullOrEmpty(f.Severity)));
            Assert.Equal(2, records[1].Round);
            Assert.Equal("approve", records[1].Verdict);
            Assert.Empty(records[1].Findings);

            // A round number used again (another attempt, the gate fix round) is a new record, not dropped.
            await ReviewRoundHistory.AppendAsync(folder, 2, new ReviewResult(ReviewVerdict.RequestChanges, ["z"]));
            records = await ReviewRoundHistory.ReadAsync(folder);
            Assert.Equal(3, records.Count);
            Assert.Equal("approve", records[1].Verdict);
            Assert.Equal(2, records[2].Round);
            Assert.Equal("request-changes", records[2].Verdict);
            Assert.Equal(["R2-F1"], records[2].Findings.Select(f => f.Id));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    private static AgentRunResult Run(string json) =>
        new(true, json, null, 1, new TokenUsage(0, 0, 0, 0), TimeSpan.Zero, null, null);

    [Fact]
    public void Statuses_of_earlier_findings_are_read_and_a_missing_or_unknown_one_is_still_open()
    {
        var json = """{"verdict":"request-changes","findings":[],"earlierFindings":[{"id":"R1-F1","status":"fixed"},{"id":"R1-F2","status":"maybe"},{"id":"R9-F9","status":"fixed"},{"id":"R1-F4","status":"Withdrawn"}]}""";

        Assert.True(OutputParser.TryParseReview(Run(json), out var review, out var error, null, ["R1-F1", "R1-F2", "R1-F3", "R1-F4"]), error);

        Assert.Equal(
            [("R1-F1", "fixed"), ("R1-F2", "still-open"), ("R1-F3", "still-open"), ("R1-F4", "withdrawn")],
            review.EarlierStatuses!.Select(s => (s.Id, s.Status)));

        // No earlier findings were shown: nothing is recorded.
        Assert.True(OutputParser.TryParseReview(Run(json), out var none, out _));
        Assert.Null(none.EarlierStatuses);
    }

    [Fact]
    public async Task Statuses_are_written_to_the_round_record_and_closed_findings_leave_the_open_list()
    {
        var folder = Path.Combine(Path.GetTempPath(), "review-rounds-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            await ReviewRoundHistory.AppendAsync(folder, 1, new ReviewResult(ReviewVerdict.RequestChanges, ["x", "y"]));
            Assert.Equal(["R1-F1", "R1-F2"], ReviewRoundHistory.OpenFindings(await ReviewRoundHistory.ReadAsync(folder)).Select(f => f.Id));

            await ReviewRoundHistory.AppendAsync(folder, 2, new ReviewResult(ReviewVerdict.RequestChanges, ["z"],
                EarlierStatuses: [new EarlierFindingStatus("R1-F1", "fixed"), new EarlierFindingStatus("R1-F2", "still-open")]));

            var records = await ReviewRoundHistory.ReadAsync(folder);
            Assert.Equal(["fixed", "still-open"], records[1].EarlierStatuses!.Select(s => s.Status));
            Assert.Equal(["R1-F2", "R2-F1"], ReviewRoundHistory.OpenFindings(records).Select(f => f.Id));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void The_reviewer_prompt_lists_earlier_findings_with_ids_only_when_there_are_some()
    {
        var item = new WorkItem("1", "T", "body", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "ok", ["a"], RiskLevel.Low);
        var withEarlier = PromptLibrary.ReviewerPrompt(item, triage, "diff", null, "standard", ReviewRoundHistory.AssignIds(1, ["off by one"]));

        Assert.Contains("## Findings of earlier review rounds", withEarlier);
        Assert.Contains("- R1-F1: off by one", withEarlier);
        Assert.DoesNotContain("earlier review rounds", PromptLibrary.ReviewerPrompt(item, triage, "diff"));
    }
}

/// <summary>Task 1003: a later review round reads only the fix since the previous round.</summary>
public sealed class ReviewedHeadTests
{
    [Fact]
    public async Task The_reviewed_head_is_saved_and_read_back_and_a_missing_file_is_null()
    {
        var folder = Path.Combine(Path.GetTempPath(), "reviewed-head-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            Assert.Null(await ReviewedHead.ReadAsync(folder));
            await ReviewedHead.WriteAsync(folder, "abc123");
            Assert.Equal("abc123", await ReviewedHead.ReadAsync(folder));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public void A_fix_round_prompt_holds_the_fix_diff_and_the_earlier_findings_and_says_not_to_review_again()
    {
        var item = new WorkItem("001", "Fix", "Body text", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "ok", [], RiskLevel.Low);
        var earlier = ReviewRoundHistory.AssignIds(1, ["src/A.cs:10: unchecked"]);

        var prompt = PromptLibrary.ReviewerPrompt(item, triage, "+fixed line", null, "standard", earlier, "abc1234");

        Assert.Contains("Review the fix to this change.", prompt);
        Assert.Contains("`abc1234`", prompt);
        Assert.Contains("only that fix", prompt);
        Assert.Contains("## Fix diff", prompt);
        Assert.Contains("R1-F1: src/A.cs:10: unchecked", prompt);
        Assert.DoesNotContain("## Diff", prompt);
    }

    [Fact]
    public void Without_a_previous_head_the_prompt_is_the_whole_change()
    {
        var item = new WorkItem("001", "Fix", "Body text", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "ok", [], RiskLevel.Low);

        var prompt = PromptLibrary.ReviewerPrompt(item, triage, "+x");

        Assert.Contains("Review this change.", prompt);
        Assert.Contains("## Diff", prompt);
        Assert.DoesNotContain("## Fix diff", prompt);
    }
}
