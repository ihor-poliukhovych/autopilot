namespace Autopilot.Core.Review;

/// <summary>The outcome words of a review finding (ADR 0154).</summary>
public static class FindingOutcomes
{
    /// <summary>A later review round saw the finding fixed (or approved the change without it).</summary>
    public const string Fixed = "fixed";

    /// <summary>The reviewer withdrew the finding in a later round: it was wrong.</summary>
    public const string RejectedAsWrong = "rejected-as-wrong";

    /// <summary>The finding was still open when the review ended (the task passed or stopped without a status that closes it).</summary>
    public const string StillOpen = "still-open";
}

/// <summary>One blocking finding with the round it was raised in and its outcome.</summary>
public sealed record FindingOutcomeRecord(string Id, int Round, string Outcome);

/// <summary>
/// What one task's review came to: the review-fix rounds, whether the last verdict approved, the outcome of each blocking
/// finding, and how many remarks were dismissed as not important (non-blocking notes and findings code dropped).
/// </summary>
public sealed record ReviewOutcomeSummary(int Rounds, bool Passed, IReadOnlyList<FindingOutcomeRecord> Findings, int Dismissed);

/// <summary>
/// Derives the outcome of every review finding from <c>review-rounds.json</c>, which Autopilot already writes, so nobody labels a
/// finding by hand. A finding is fixed when a later round says so, or when the review ended with approve and no round gave it any
/// status; rejected as wrong when the reviewer withdrew it; otherwise still open.
/// </summary>
public static class ReviewOutcomes
{
    /// <summary>The summary of a run's review, or null when the run has no review round.</summary>
    public static ReviewOutcomeSummary? Summarize(IReadOnlyList<ReviewRoundRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        if (records.Count == 0)
        {
            return null;
        }

        var passed = records[^1].Verdict == "approve";
        var status = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var given in records.SelectMany(r => r.EarlierStatuses ?? []))
        {
            status[given.Id] = ReviewRoundHistory.NormalizeStatus(given.Status);
        }

        var findings = new Dictionary<string, FindingOutcomeRecord>(StringComparer.Ordinal);
        foreach (var record in records)
        {
            foreach (var finding in record.Findings)
            {
                var outcome = status.TryGetValue(finding.Id, out var word)
                    ? word switch
                    {
                        ReviewRoundHistory.Fixed => FindingOutcomes.Fixed,
                        ReviewRoundHistory.Withdrawn => FindingOutcomes.RejectedAsWrong,
                        _ => FindingOutcomes.StillOpen,
                    }
                    : passed && !ReferenceEquals(record, records[^1]) ? FindingOutcomes.Fixed : FindingOutcomes.StillOpen;
                findings[finding.Id] = new FindingOutcomeRecord(finding.Id, record.Round, outcome);
            }
        }

        return new ReviewOutcomeSummary(records.Count, passed, [.. findings.Values], records.Sum(r => r.Dismissed));
    }
}
