using Autopilot.Core.Git;

namespace Autopilot.Core.Pipeline;

public sealed partial class AutopilotPipeline
{
    /// <summary>
    /// Publish-time check of ADR numbers: the records the draft adds get the next free number when the current
    /// base, or another draft published in this pool run, already has theirs. The renumbering is its own commit on the
    /// task branch. A failure is written to the log and never stops the publish.
    /// False when the new commit holds something the gate did not judge.
    /// </summary>
    private async Task<bool> EnsureAdrNumbersFreeAsync(StepRun run, CancellationToken ct)
    {
        var id = run.Id;
        try
        {
            var current = (await _git.ResolveBaseAsync(_config.BaseBranch, _config.Remote, ct).ConfigureAwait(false))?.Branch.Commit ?? run.BaseCommit;
            var reserved = AdrNumberReservations.HeldByOthers(_git.RepositoryPath, id);
            var (moved, held, commit) = await AdrNumberRepair.EnsureFreeAsync(_git, run.Worktree, _config.Adr.Path, current, reserved, ct, run.HeadCommit).ConfigureAwait(false);
            foreach (var one in moved)
            {
                Write($"{id}: ADR number {one.OldNumber} is taken on {_config.BaseBranch} or by another draft; this task's record is now {one.To}");
            }

            if (moved.Count > 0)
            {
                run.HeadCommit = commit ?? await _git.GetCommitAsync(run.Branch, ct).ConfigureAwait(false);
            }

            AdrNumberReservations.Hold(_git.RepositoryPath, id, held);
            if (moved.Count > 0 && commit is null)
            {
                Write($"{id}: the commit with the new ADR number holds more than that, so the change is not auto-merged");
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException)
        {
            Write($"{id}: the ADR numbers could not be checked before publishing: {ex.Message}");
            return true; // A commit made before the failure is not the judged one, so the publisher holds it.
        }
    }

    // The files of the renumbered head. Not known when git fails: the change is published and waits for a person.
    private async Task<IReadOnlyList<string>?> ChangedPathsAsync(StepRun run, CancellationToken ct)
    {
        try
        {
            return PullRequests.AutoMergeRules.PathsOf(await _git.GetChangesAsync(run.BaseCommit, run.HeadCommit, ct).ConfigureAwait(false));
        }
        catch (GitException ex)
        {
            Write($"{run.Id}: the changed files could not be read again: {ex.Message}");
            return null;
        }
    }
}
