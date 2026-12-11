using Autopilot.Core.Sync;

namespace Autopilot.Core.Review;

/// <summary>Writes the <c>review-outcomes</c> event of a task from the review rounds of its run folder.</summary>
public static class ReviewOutcomeRecorder
{
    /// <summary>
    /// Records the outcome of every finding and the rounds the review took. A run without a review round records nothing. The key is the
    /// rounds and outcomes seen, so asking twice for the same state keeps one event and a later attempt that reviews more adds a new one.
    /// Never throws: an unreadable run folder must not stop the pool.
    /// </summary>
    public static bool Record(TaskEventLog log, int taskNumber, string runFolder)
    {
        ArgumentNullException.ThrowIfNull(log);
        try
        {
            var records = ReviewRoundHistory.ReadAsync(runFolder).GetAwaiter().GetResult();
            if (ReviewOutcomes.Summarize(records) is not { } summary)
            {
                return false;
            }

            var identity = string.Join('|', summary.Rounds, summary.Passed, summary.Dismissed,
                string.Join(',', summary.Findings.Select(f => $"{f.Id}={f.Outcome}")));
            return log.Record(TaskEventNames.ReviewOutcomes, taskNumber, identity, e => e with
            {
                ReviewRounds = summary.Rounds,
                ReviewPassed = summary.Passed,
                ReviewFindings = summary.Findings,
                ReviewDismissed = summary.Dismissed,
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>What the review outcomes of a period add up to.</summary>
public sealed record ReviewOutcomeStatsResult(
    int Tasks, int TasksPassed, int Findings, int Fixed, int RejectedAsWrong, int StillOpen, int Dismissed,
    IReadOnlyDictionary<int, int> RoundsPerTask)
{
    /// <summary>Share of blocking findings fixed, 0 to 1 (0 when there are none).</summary>
    public double FixedShare => Findings == 0 ? 0 : (double)Fixed / Findings;

    /// <summary>Share of blocking findings the reviewer withdrew as wrong, 0 to 1.</summary>
    public double RejectedShare => Findings == 0 ? 0 : (double)RejectedAsWrong / Findings;

    /// <summary>Share of all remarks (blocking findings plus dismissed ones) that were dismissed as not important.</summary>
    public double DismissedShare => Findings + Dismissed == 0 ? 0 : (double)Dismissed / (Findings + Dismissed);
}

/// <summary>Adds up <c>review-outcomes</c> events (ADR 0154).</summary>
public static class ReviewOutcomeStats
{
    /// <summary>
    /// The totals over <paramref name="events"/> (only <c>review-outcomes</c> ones count). A task counts once, by its latest event,
    /// because a retried task writes its review again from the whole run folder.
    /// </summary>
    public static ReviewOutcomeStatsResult Of(IEnumerable<TaskEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var latest = events.Where(e => e.Event == TaskEventNames.ReviewOutcomes && e.TaskNumber is not null)
            .GroupBy(e => e.TaskNumber)
            .Select(g => g.OrderBy(e => e.At).ThenBy(e => e.Id, StringComparer.Ordinal).Last())
            .ToList();
        var findings = latest.SelectMany(e => e.ReviewFindings ?? []).ToList();
        return new ReviewOutcomeStatsResult(
            latest.Count,
            latest.Count(e => e.ReviewPassed == true),
            findings.Count,
            findings.Count(f => f.Outcome == FindingOutcomes.Fixed),
            findings.Count(f => f.Outcome == FindingOutcomes.RejectedAsWrong),
            findings.Count(f => f.Outcome == FindingOutcomes.StillOpen),
            latest.Sum(e => e.ReviewDismissed ?? 0),
            latest.GroupBy(e => e.ReviewRounds ?? 0).OrderBy(g => g.Key).ToDictionary(g => g.Key, g => g.Count()));
    }
}
