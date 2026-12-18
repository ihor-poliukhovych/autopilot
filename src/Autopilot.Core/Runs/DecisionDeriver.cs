using Autopilot.Core.Git;
using Autopilot.Core.Pool;

namespace Autopilot.Core.Runs;

/// <summary>
/// Works out the person's decision on a run from what happened to its change (task 1068), so the agreement rate needs no
/// command. The test for "a person changed it" is the one the task was decided with: any commit on the task branch after
/// the gated head the run stored is a person's, whoever the author is. A decision a person recorded is never replaced.
/// </summary>
public sealed class DecisionDeriver(RunStore runs, GitClient git, string baseBranch, string remote = "origin")
{
    /// <summary>
    /// The task's branch reached the base branch: merged unchanged, or merged after a person changed it. Null when the task
    /// has no run that reached the gate, or a decision is already recorded.
    /// </summary>
    public async Task<DecisionSource?> RecordMergedAsync(string workItemId, CancellationToken ct = default)
    {
        if (LastRunToDecide(workItemId) is not { } run)
        {
            return null;
        }

        var source = await ChangedAfterGatedHeadAsync(run, ct).ConfigureAwait(false) ? DecisionSource.MergedWithChanges : DecisionSource.Merged;
        return runs.RecordDerivedDecision(run.Id, HumanDecision.Merged, source) ? source : null;
    }

    /// <summary>
    /// A task closed while its gated head is reachable from the local base branch (a person merged it locally and has not pushed):
    /// it counts as merged whatever happened to its pull request. Null when the head is not there or a decision exists.
    /// </summary>
    public async Task<DecisionSource?> RecordMergedIfOnLocalBaseAsync(string workItemId, CancellationToken ct = default)
    {
        if (LastRunToDecide(workItemId) is not { } run || string.IsNullOrEmpty(run.GatedHead)
            || await git.TryGetCommitAsync(run.GatedHead, ct).ConfigureAwait(false) is null
            || await git.TryGetCommitAsync(baseBranch, ct).ConfigureAwait(false) is null
            || !await git.IsAncestorAsync(run.GatedHead, baseBranch, ct).ConfigureAwait(false))
        {
            return null;
        }

        return await RecordMergedAsync(workItemId, ct).ConfigureAwait(false);
    }

    /// <summary>The task was closed and its branch is not in the base branch: the person did not take the change.</summary>
    public async Task<bool> RecordClosedUnmergedAsync(string workItemId, CancellationToken ct = default)
    {
        if (LastRunToDecide(workItemId) is not { } run)
        {
            return false;
        }

        var tip = await BranchTipAsync(run, ct).ConfigureAwait(false);
        var baseRef = await BaseRefAsync(ct).ConfigureAwait(false);
        if (tip is not null && baseRef is not null && await git.IsAncestorAsync(tip, baseRef, ct).ConfigureAwait(false))
        {
            return false;
        }

        return runs.RecordDerivedDecision(run.Id, HumanDecision.Rejected, DecisionSource.ClosedUnmerged);
    }

    /// <summary>
    /// For the tasks merged into the integration branch: one whose merge commit is no longer in the branch was taken out,
    /// one that a commit of the branch reverts was reverted. Both count as a person who did not take the change.
    /// Returns how many decisions it recorded.
    /// </summary>
    public async Task<int> ScanIntegrationAsync(string integrationRef, IEnumerable<IntegrationMerge> merges, CancellationToken ct = default)
    {
        if (await git.TryGetCommitAsync(integrationRef, ct).ConfigureAwait(false) is null)
        {
            return 0;
        }

        var recorded = 0;
        foreach (var merge in merges)
        {
            if (!runs.LastRuns().TryGetValue(merge.WorkItemId, out var run) || run.GateVerdict is null || run.HumanDecision == HumanDecision.Rejected
                || (run.HumanDecision is not null && run.DecisionSource is null or DecisionSource.Person))
            {
                continue;
            }

            if (await git.TryGetCommitAsync(merge.Commit, ct).ConfigureAwait(false) is null)
            {
                continue;
            }

            DecisionSource? source = null;
            if (!await git.IsAncestorAsync(merge.Commit, integrationRef, ct).ConfigureAwait(false))
            {
                source = DecisionSource.TakenOut;
            }
            else if (await git.HasCommitMessageAsync(integrationRef, "This reverts commit " + merge.Commit, ct).ConfigureAwait(false))
            {
                source = DecisionSource.Reverted;
            }

            if (source is { } found && runs.RecordDerivedDecision(run.Id, HumanDecision.Rejected, found))
            {
                recorded++;
            }
        }

        return recorded;
    }

    /// <summary>The newest run of the task, when it reached the gate and has no decision yet.</summary>
    private RunRecord? LastRunToDecide(string workItemId) =>
        runs.LastRuns().TryGetValue(workItemId, out var run) && run.GateVerdict is not null && run.HumanDecision is null ? run : null;

    private async Task<bool> ChangedAfterGatedHeadAsync(RunRecord run, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(run.GatedHead) || await git.TryGetCommitAsync(run.GatedHead, ct).ConfigureAwait(false) is not { } gated)
        {
            return false;
        }

        var tip = await BranchTipAsync(run, ct).ConfigureAwait(false);
        if (tip is null || string.Equals(tip, gated, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // A branch that no longer holds the gated head was rewritten by someone after the run.
        return !await git.IsAncestorAsync(gated, tip, ct).ConfigureAwait(false) || await git.CountCommitsAsync(gated, tip, ct).ConfigureAwait(false) > 0;
    }

    private async Task<string?> BranchTipAsync(RunRecord run, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(run.Branch))
        {
            return null;
        }

        return await git.TryGetCommitAsync(run.Branch, ct).ConfigureAwait(false)
            ?? await git.TryGetCommitAsync($"{remote}/{run.Branch}", ct).ConfigureAwait(false);
    }

    private async Task<string?> BaseRefAsync(CancellationToken ct)
    {
        var tracking = $"{remote}/{baseBranch}";
        return await git.TryGetCommitAsync(tracking, ct).ConfigureAwait(false) is not null ? tracking
            : await git.TryGetCommitAsync(baseBranch, ct).ConfigureAwait(false) is not null ? baseBranch : null;
    }
}
