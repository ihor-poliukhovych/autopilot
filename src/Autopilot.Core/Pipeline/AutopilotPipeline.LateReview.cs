namespace Autopilot.Core.Pipeline;

public sealed partial class AutopilotPipeline
{
    /// <summary>
    /// The review of what an agent changed after the review step: a fix round of the gate, or conflicts with the base branch it
    /// resolved (ADR 0339). The gate and the publisher then judge a verdict and a shipping risk that belong to the head they get.
    /// The new answer replaces the earlier one. Returns the result that ends the run, or null when the gate goes on.
    /// </summary>
    /// <param name="fix">What the fix round was for; null when the change is not a fix round.</param>
    /// <param name="selfReview">The implementer's answer of that round.</param>
    /// <param name="wholeChange">True when the reviewer reads the whole change, not only the part since the last review.</param>
    private async Task<ImplementResult?> ReviewLateChangeAsync(StepRun run, GateFix? fix, SelfReview? selfReview, bool wholeChange, CancellationToken ct)
    {
        if (await GuardAgainstRevertsAsync(run, ct, allowFix: false).ConfigureAwait(false) is { } defect)
        {
            return defect;
        }

        var before = run.Review;
        var review = await ReviewAsync(run.Item, run.Triage, run.BaseCommit, run.Branch, run.Worktree, run.Context, run.ReviewRound, ct, run.ReviewerDepth, run.Delta, run.RunFolder).ConfigureAwait(false);
        if (review is not null && before is not null && !wholeChange && fix is { Review: false })
        {
            review = KeepOpenPoints(before, review, keepAcceptance: !fix.HasAcceptanceGaps);
        }

        run.Review = review;
        run.ReviewerFailed = review is null;
        await RecordRoundAsync(this, run, run.ReviewRound, review, ct).ConfigureAwait(false);
        if (await BlockedPathStopAsync(run, review, ct).ConfigureAwait(false) is { } blocked)
        {
            return blocked;
        }

        if (review is not null)
        {
            await RunCheckpoint.UpdateAsync(run.RunFolder, c => c with { Review = review, SelfReview = run.SelfReview }, ct).ConfigureAwait(false);
        }

        if (fix is { Review: true } && review is { Verdict: ReviewVerdict.RequestChanges } && selfReview is { SaysNotFixed: true })
        {
            // The implementer said it could not fix the finding and the reviewer still asks for changes: a person decides.
            return await FindingStandsAsync(run, review.Findings, selfReview.NotFixed, ct).ConfigureAwait(false);
        }

        var nothingRead = run.Delta?.Read is { FullReview: false, Files.Count: 0 };
        if (review is { Verdict: ReviewVerdict.Approve } && run.SecondOpinion is not null && !nothingRead)
        {
            // The second opinion was about the change as it was before.
            run.SecondOpinion = null;
            await RunSecondOpinionAsync(run, ct).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>
    /// The review after an agent resolved conflicts with the base branch in front of the gate. It reads the whole change: the part
    /// since the last review would show the work of other tasks too. A change the reviewer had not approved is not read here: the
    /// gate refuses it, and the review after its fix round reads the whole change.
    /// </summary>
    private async Task<ImplementResult?> ReviewResolvedConflictAsync(StepRun run, CancellationToken ct)
    {
        // From here on the whole change is read: neither the last reviewed head nor the gated head of a delta attempt (ADR 0056) is a start.
        Autopilot.Core.Review.ReviewedHead.Delete(run.RunFolder);
        run.Delta = null;
        if (run.Review is not { Verdict: ReviewVerdict.Approve })
        {
            return null;
        }

        Write($"{run.Id}: an agent resolved the conflicts with {_config.BaseBranch}, so the reviewer reads the change again");
        run.ReviewRound++;
        // An interrupted run must not go on with the verdict on the head before the merge.
        await MarkImplementedAsync(run.Branch, run.RunFolder, run.SelfReview, run.ReviewRound, ct).ConfigureAwait(false);
        return await ReviewLateChangeAsync(run, null, run.SelfReview, wholeChange: true, ct).ConfigureAwait(false);
    }

    // The reviewer approved the change before this round and now read only the fix of a failed check: what it said about the rest still stands.
    private static ReviewResult KeepOpenPoints(ReviewResult before, ReviewResult now, bool keepAcceptance)
    {
        static IReadOnlyList<string>? Both(IReadOnlyList<string>? earlier, IReadOnlyList<string>? later) =>
            earlier is not { Count: > 0 } ? later : [.. earlier.Concat(later ?? []).Distinct(StringComparer.Ordinal)];

        // A reviewer who saw only the fix does not lower the risk of the whole change. No rating counts as the highest: it holds auto-merge.
        static ChangeRating? Higher(ChangeRating? earlier, ChangeRating? later) =>
            earlier is null || later is null ? null : Level(later) >= Level(earlier) ? later : earlier;
        static int Level(ChangeRating rating) => rating.Level switch { ChangeRating.Low => 0, ChangeRating.Medium => 1, _ => 2 };
        return now with
        {
            AcceptanceTestResults = keepAcceptance ? MergeAcceptance(before.AcceptanceTestResults, now.AcceptanceTestResults) : now.AcceptanceTestResults,
            Notes = Both(before.Notes, now.Notes),
            PreExisting = Both(before.PreExisting, now.PreExisting),
            ContradictsPerson = now.ContradictsPerson ?? before.ContradictsPerson,
            ShippingRisk = Higher(before.ShippingRisk, now.ShippingRisk),
        };
    }
}
