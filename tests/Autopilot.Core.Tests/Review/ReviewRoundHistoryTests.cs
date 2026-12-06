using Autopilot.Core;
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
}
