using System.Globalization;
using Autopilot.Core.Config;
using Autopilot.Core.Git;

namespace Autopilot.Core.Pool;

/// <summary>
/// Cleans up after a run that died (process killed, crash, reboot): the task branch it created and the
/// worktree that has it checked out. Only the pool calls it, and only after it holds the task's lock, so no
/// live run owns the task. Work is never thrown away: edits the dead run had not committed are committed first;
/// then a branch whose commits are all in the base branch is deleted, and any other is renamed to
/// <c>&lt;branch&gt;-attempt-N</c>, from which the next run continues.
/// </summary>
public sealed class RunLeftovers(GitClient git, AutopilotConfig config, Func<IReadOnlyList<string>> baseBranches, string? commitStyle = null)
{
    public RunLeftovers(GitClient git, string branchPrefix, Func<IReadOnlyList<string>> baseBranches, string? commitStyle = null)
        : this(git, new AutopilotConfig { BranchPrefix = branchPrefix }, baseBranches, commitStyle)
    {
    }

    /// <summary>Returns a sentence about what was done, or null when nothing was left over.</summary>
    public async Task<string?> ReleaseAsync(string workItemId, CancellationToken ct)
    {
        var branch = await NamingTemplates.ExistingTaskBranchAsync(config, workItemId, git.BranchExistsAsync, ct).ConfigureAwait(false);
        if (!await git.BranchExistsAsync(branch, ct).ConfigureAwait(false))
        {
            return null;
        }

        var saved = false;
        var notices = new List<string>();
        foreach (var worktree in await git.WorktreesOfBranchAsync(branch, ct).ConfigureAwait(false))
        {
            // When the edits cannot be committed this throws and the folder stays, so nothing is lost.
            await git.RemoveStaleIndexLockAsync(worktree, ct).ConfigureAwait(false);
            var (commit, error) = await git.TrySaveUnfinishedWorkAsync(worktree, CommitMessages.Unfinished(commitStyle, workItemId), ct, notices.Add).ConfigureAwait(false);
            if (error is not null)
            {
                throw new GitException($"The unfinished work in {worktree} could not be committed: {error}");
            }

            saved |= commit is not null;
            await git.RemoveWorktreeAsync(worktree, ct).ConfigureAwait(false);
        }

        // What a review that was cut off left is committed with the work, so the sentence names it.
        var noticed = string.Concat(notices.Select(n => " " + n + "."));
        foreach (var name in baseBranches())
        {
            var baseRef = await git.ResolveBranchAsync(name, ct).ConfigureAwait(false);
            if (baseRef is not null && await git.IsAncestorAsync(branch, baseRef.Ref, ct).ConfigureAwait(false))
            {
                await git.DeleteBranchAsync(branch, ct).ConfigureAwait(false);
                return $"Removed the branch {branch} left over from an earlier run that did not finish; it held nothing that {name} lacks.{noticed}";
            }
        }

        for (var attempt = 1; ; attempt++)
        {
            var kept = $"{branch}-attempt-{attempt.ToString(CultureInfo.InvariantCulture)}";
            if (!await git.BranchExistsAsync(kept, ct).ConfigureAwait(false))
            {
                await git.KeepBranchAsync(branch, kept, ct).ConfigureAwait(false);
                var edits = saved ? " (with the edits it had not committed)" : string.Empty;
                return $"Kept the branch {branch} left over from an earlier run as {kept}{edits}.{noticed}";
            }
        }
    }
}
