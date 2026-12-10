using System.Text;
using Autopilot.Core.Config;
using Autopilot.Core.Git;

namespace Autopilot.Core.Runs;

/// <summary>The result of the Branch step. <see cref="Branch"/> is null when the step failed; <see cref="Error"/> says why.</summary>
public sealed record ImplementBranchResult(PipelineRun Run, string? Branch, string? Error)
{
    public bool Succeeded => Branch is not null;
}

/// <summary>
/// Implement step Branch (task 576, slice 6). Cuts the run's work branch from the base release branch and
/// records the branch name in the run's event log (the note of the move to Implementing). A missing base,
/// or an existing branch that does not contain the base, moves the run to Failed with a clear note.
/// </summary>
public sealed class BuildBranchStep(GitClient git, PipelineRunStore store, string baseBranch, AutopilotConfig? config = null)
{
    private const string Prefix = "branch: ";

    /// <summary>The work branch of a task. The same task always gives the same name.</summary>
    public static string BranchNameFor(string taskId, AutopilotConfig? config = null)
    {
        var safe = new StringBuilder();
        foreach (var c in taskId.Trim())
        {
            safe.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-');
        }

        return safe.Length == 0 ? throw new ArgumentException("The task id is empty.", nameof(taskId)) : NamingTemplates.TaskBranch(config ?? new AutopilotConfig(), safe.ToString());
    }

    public async Task<ImplementBranchResult> RunAsync(string runId, DateTimeOffset at, CancellationToken ct)
    {
        var run = store.Get(runId) ?? throw new KeyNotFoundException($"No pipeline run {runId}.");
        if (run.State == RunState.Building)
        {
            // Running the step again must not log a second branch: return what was recorded.
            var recorded = RecordedBranch(runId);
            return recorded is null
                ? new ImplementBranchResult(run, null, $"Run {runId} is implementing but has no recorded branch.")
                : new ImplementBranchResult(run, recorded, null);
        }

        // Only Triaged may move to Building; any other state throws IllegalTransitionException.
        if (!RunStateMachine.CanMove(run.State, RunState.Building))
        {
            throw new IllegalTransitionException(run.State, RunState.Building);
        }

        var branch = BranchNameFor(run.TaskId, config);
        var baseCommit = string.IsNullOrWhiteSpace(baseBranch) ? null : (await git.ResolveBranchAsync(baseBranch, ct).ConfigureAwait(false))?.Commit;
        if (baseCommit is null)
        {
            return Fail(runId, at, $"The base branch '{baseBranch}' does not exist, so branch {branch} was not created.");
        }

        if (await git.BranchExistsAsync(branch, ct).ConfigureAwait(false))
        {
            // A crash after the branch was cut but before the move is safe to continue; a foreign branch is not.
            var existing = await git.GetCommitAsync(branch, ct).ConfigureAwait(false);
            if (!await git.IsAncestorAsync(baseCommit, existing, ct).ConfigureAwait(false))
            {
                return Fail(runId, at, $"Branch {branch} already exists and does not contain the base branch '{baseBranch}'.");
            }
        }
        else
        {
            await git.CreateBranchAsync(branch, baseCommit, ct).ConfigureAwait(false);
        }

        return new ImplementBranchResult(store.Transition(runId, RunState.Building, at, Prefix + branch), branch, null);
    }

    /// <summary>The branch as the Branch step recorded it, or null when none did.</summary>
    public string? RecordedBranch(string runId)
    {
        var note = store.Events(runId)
            .LastOrDefault(e => e.ToState == RunState.Building && e.Note is not null && e.Note.StartsWith(Prefix, StringComparison.Ordinal))
            ?.Note;
        return note?[Prefix.Length..];
    }

    private ImplementBranchResult Fail(string runId, DateTimeOffset at, string error) =>
        new(store.Transition(runId, RunState.Failed, at, Prefix + error), null, error);
}
