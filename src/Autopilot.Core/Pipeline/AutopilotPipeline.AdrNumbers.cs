using Autopilot.Core.Git;

namespace Autopilot.Core.Pipeline;

public sealed partial class AutopilotPipeline
{
    /// <summary>
    /// Publish-time check of ADR numbers: the records the draft adds get the next free number when the current
    /// base, or another draft published in this pool run, already has theirs. The renumbering is its own commit on the
    /// task branch. A failure is written to the log and never stops the publish.
    /// </summary>
    private async Task EnsureAdrNumbersFreeAsync(StepRun run, CancellationToken ct)
    {
        var id = run.Id;
        try
        {
            var current = (await _git.ResolveBaseAsync(_config.BaseBranch, _config.Remote, ct).ConfigureAwait(false))?.Branch.Commit ?? run.BaseCommit;
            var reserved = AdrNumberReservations.HeldByOthers(_git.RepositoryPath, id);
            var (moved, held) = await AdrNumberRepair.EnsureFreeAsync(_git, run.Worktree, _config.Adr.Path, current, reserved, ct).ConfigureAwait(false);
            foreach (var one in moved)
            {
                Write($"{id}: ADR number {one.OldNumber} is taken on {_config.BaseBranch} or by another draft; this task's record is now {one.To}");
            }

            if (moved.Count > 0)
            {
                run.HeadCommit = await _git.GetCommitAsync(run.Branch, ct).ConfigureAwait(false);
            }

            AdrNumberReservations.Hold(_git.RepositoryPath, id, held);
        }
        catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException)
        {
            Write($"{id}: the ADR numbers could not be checked before publishing: {ex.Message}");
        }
    }

    // The files of the renumbered head. Not known when git fails, or when the new commit has a file outside the record folder that the
    // gate did not see (a commit hook can add one): the change is published and waits for a person.
    private async Task<IReadOnlyList<string>?> ChangedPathsAsync(StepRun run, CancellationToken ct)
    {
        try
        {
            var paths = PullRequests.AutoMergeRules.PathsOf(await _git.GetChangesAsync(run.BaseCommit, run.HeadCommit, ct).ConfigureAwait(false));
            var folder = Paths.GlobMatcher.Normalize(_config.Adr.Path).TrimEnd('/') + "/";
            if (run.ChangedPaths is null || paths.Except(run.ChangedPaths, StringComparer.OrdinalIgnoreCase).FirstOrDefault(p => !p.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) is not { } unseen)
            {
                return run.ChangedPaths is null ? null : paths;
            }

            Write($"{run.Id}: the commit that renumbered the decision record also changed {unseen}, which the gate did not see");
            return null;
        }
        catch (GitException ex)
        {
            Write($"{run.Id}: the changed files could not be read again: {ex.Message}");
            return null;
        }
    }
}
