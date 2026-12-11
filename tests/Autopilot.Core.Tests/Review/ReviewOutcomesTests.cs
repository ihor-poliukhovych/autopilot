using Autopilot.Core.Review;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;
using Xunit;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Review;

/// <summary>Task 1005: the outcome of each review finding and the rounds a task took (ADR 0154).</summary>
public sealed class ReviewOutcomesTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_temp, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static ReviewRoundFinding F(int round, int n) => new(ReviewRoundHistory.IdOf(round, n), "blocking", "text");

    [Fact]
    public void A_finding_is_fixed_wrong_or_open_by_what_the_next_round_says()
    {
        var records = new List<ReviewRoundRecord>
        {
            new(1, "request-changes", [F(1, 1), F(1, 2), F(1, 3)]),
            new(2, "request-changes", [F(2, 1)], [new("R1-F1", "fixed"), new("R1-F2", "withdrawn"), new("R1-F3", "still-open")], Dismissed: 2),
        };

        var summary = ReviewOutcomes.Summarize(records)!;

        Assert.Equal(2, summary.Rounds);
        Assert.False(summary.Passed);
        Assert.Equal(2, summary.Dismissed);
        Assert.Equal(FindingOutcomes.Fixed, summary.Findings.Single(f => f.Id == "R1-F1").Outcome);
        Assert.Equal(FindingOutcomes.RejectedAsWrong, summary.Findings.Single(f => f.Id == "R1-F2").Outcome);
        Assert.Equal(FindingOutcomes.StillOpen, summary.Findings.Single(f => f.Id == "R1-F3").Outcome);
        Assert.Equal(FindingOutcomes.StillOpen, summary.Findings.Single(f => f.Id == "R2-F1").Outcome);
        Assert.Equal(2, summary.Findings.Single(f => f.Id == "R2-F1").Round);
    }

    [Fact]
    public void An_approve_without_any_status_counts_the_earlier_findings_as_fixed()
    {
        var summary = ReviewOutcomes.Summarize([new(1, "request-changes", [F(1, 1)]), new(2, "approve", [])])!;

        Assert.True(summary.Passed);
        Assert.Equal(FindingOutcomes.Fixed, Assert.Single(summary.Findings).Outcome);
    }

    [Fact]
    public void A_run_without_review_rounds_has_no_summary() => Assert.Null(ReviewOutcomes.Summarize([]));

    [Fact]
    public async Task The_recorder_writes_one_event_per_state_and_the_stats_add_it_up()
    {
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        var tasks = new LocalTaskService(workspace, "shop");
        var one = tasks.Add("one");
        var two = tasks.Add("two");
        var folder = Path.Combine(_temp, "run");
        Directory.CreateDirectory(folder);
        await ReviewRoundHistory.AppendAsync(folder, 1, new ReviewResult(ReviewVerdict.RequestChanges, ["a", "b"], Notes: ["nit"]));
        await ReviewRoundHistory.AppendAsync(folder, 2, new ReviewResult(ReviewVerdict.Approve, [],
            EarlierStatuses: [new("R1-F1", "fixed"), new("R1-F2", "withdrawn")]));
        var log = TaskEventLog.For(workspace, "shop");

        Assert.True(ReviewOutcomeRecorder.Record(log, one.Number, folder));
        Assert.False(ReviewOutcomeRecorder.Record(log, one.Number, folder));
        Assert.False(ReviewOutcomeRecorder.Record(log, two.Number, Path.Combine(_temp, "no-such-run")));

        var stats = ReviewOutcomeStats.Of(log.Since(DateTimeOffset.MinValue));
        Assert.Equal(1, stats.Tasks);
        Assert.Equal(1, stats.TasksPassed);
        Assert.Equal(2, stats.Findings);
        Assert.Equal(0.5, stats.FixedShare);
        Assert.Equal(0.5, stats.RejectedShare);
        Assert.Equal(1, stats.Dismissed);
        Assert.Equal(1, stats.RoundsPerTask[2]);
    }
}
