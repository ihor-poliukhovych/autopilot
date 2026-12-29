using Autopilot.Core.Config;
using Autopilot.Core.Investigate;
using Autopilot.Core.Local;

namespace Autopilot.Core.Pipeline;

/// <summary>What an investigation gave: the stored report and the triage result it led to, or the reason it did not run.</summary>
public sealed record InvestigateItemResult(string WorkItemId, string Title, InvestigationReport? Report, TriageResult? Triage, string? Error)
{
    public bool Succeeded => Report is not null && Triage is not null;
}

public sealed partial class AutopilotPipeline
{
    /// <summary>Worktree for an investigation. '@' cannot appear in an id, so no agent worktree can have this name.</summary>
    public const string InvestigateWorktreeName = "@investigate";

    /// <summary>
    /// Investigates a task that is a question (ADR 0133): a read-only agent reads the code and the git history and calls the
    /// project's allowed read-only tools, then writes a report. The report is stored with the task and its outcome replaces the
    /// triage result: a decision for a person, a close, or an agent-ready task for the implementer. Anything the agent changed in
    /// the worktree is reverted and fails the run; nothing is written to the repository or to the tracker.
    /// </summary>
    public async Task<InvestigateItemResult> InvestigateAsync(string workItemId, CancellationToken ct)
    {
        if (!ProjectPaths.IsValidId(workItemId))
        {
            return Failed(workItemId, string.Empty, ProjectPaths.InvalidIdMessage(workItemId));
        }

        if (!_config.Investigate.Enabled)
        {
            return Failed(workItemId, string.Empty, "Investigations are turned off for this project (investigate.enabled is false).");
        }

        var item = await options.WorkItems.GetAsync(workItemId, ct).ConfigureAwait(false);
        if (item is null)
        {
            return Failed(workItemId, string.Empty, $"Work item {workItemId} was not found.");
        }

        if (item.Finished)
        {
            return Failed(item.Id, item.Title, $"Work item {item.Id} is finished in the tracker (state {item.State}); it is not investigated.");
        }

        IDisposable? taskLock = null;
        try
        {
            try
            {
                taskLock = options.AcquireTriageLock?.Invoke(item.Id);
            }
            catch (Pool.TaskLockHeldException ex)
            {
                return Failed(item.Id, item.Title, $"Not investigated: {ex.Message}");
            }

            return await InvestigateLockedAsync(item, ct).ConfigureAwait(false);
        }
        finally
        {
            taskLock?.Dispose();
        }
    }

    private async Task<InvestigateItemResult> InvestigateLockedAsync(WorkItem item, CancellationToken ct)
    {
        var branch = ReadBranchOf(item);
        var baseCommit = await ResolveBaseAsync(branch, ct).ConfigureAwait(false);
        if (baseCommit is null)
        {
            return Failed(item.Id, item.Title, BaseMissingMessage(branch));
        }

        var context = await LoadContextAsync(baseCommit, ct).ConfigureAwait(false);
        if (context.Missing.Count > 0)
        {
            return Failed(item.Id, item.Title, ContextMissingMessage(context));
        }

        item = await WithTrackerImagesAsync(item, item.Id, ct).ConfigureAwait(false);
        var triage = await _triageStore.LoadAsync(item.Id, ct).ConfigureAwait(false);
        var access = InvestigateAccess.Resolve(_config.Investigate, _projectRoot, _config.Mcp, options.DataFolder);
        var prompt = Prompts.PromptLibrary.InvestigatePrompt(item, access.PromptSection(), context, triage?.Kind == TaskKind.Investigate ? triage.Reason : null);
        var worktree = Path.Combine(options.WorktreeRoot, $"{InvestigateWorktreeName}-{ProjectPaths.SafeId(item.Id)}");
        await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
        await _git.AddDetachedWorktreeAsync(worktree, baseCommit, ct).ConfigureAwait(false);
        try
        {
            Write($"{item.Id}: investigate reads {branch} at {Git.CommitId.Short(baseCommit, 12)}");
            ReportStage(item.Id, Pool.PoolStages.Investigate);
            var run = await RunAgentAsync(item.Id, AgentRole.Investigate, worktree, prompt, [], ct, Runs.AgentRunRoles.Investigate,
                images: item.Images, postCheck: () => InvestigateWriteCheckAsync(worktree, ct)).ConfigureAwait(false);
            if (!run.Succeeded)
            {
                return Failed(item.Id, item.Title, $"The investigation failed: {run.Error}");
            }

            if (!InvestigationReport.TryParse(run.StructuredOutput, out var report, out var error) || report is null)
            {
                return Failed(item.Id, item.Title, $"Could not read the investigation: {error}");
            }

            await InvestigationStore.SaveAsync(_projectRoot, item, report, options.DataFolder, ct).ConfigureAwait(false);
            var result = InvestigationTransitions.Apply(report) with { ReadBranch = branch, ReadCommit = baseCommit };
            // ADR 0312: the outcome of an investigation is a model's too.
            if (UnansweredSecurityTask.Check(item, options) is { } hold)
            {
                result = UnansweredSecurityTask.Apply(result, hold);
            }

            await _triageStore.SaveAsync(item, result, ct).ConfigureAwait(false);
            await options.WorkItems.RecordTriageAsync(item.Id, result, ct).ConfigureAwait(false);
            await _triageStore.SaveBaseCommitAsync(item.Id, baseCommit, ct).ConfigureAwait(false);
            Write($"{item.Id}: investigated, outcome {report.Outcome}");
            return new InvestigateItemResult(item.Id, item.Title, report, result, null);
        }
        finally
        {
            await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The investigation may change nothing. Its role has no write tool; this check is the second wall: a file that differs in the
    /// worktree after the run is put back and the run fails.
    /// </summary>
    private static async Task<string?> InvestigateWriteCheckAsync(string worktree, CancellationToken ct)
    {
        var changed = await ChangedFilesAsync(worktree, ct).ConfigureAwait(false);
        if (changed.Count == 0)
        {
            return null;
        }

        await RevertFilesAsync(worktree, changed, ct).ConfigureAwait(false);
        return $"The investigation changed files: {string.Join(", ", changed)}. It may change nothing. Those files were reverted.";
    }

    private static InvestigateItemResult Failed(string id, string title, string error) => new(id, title, null, null, error);
}
