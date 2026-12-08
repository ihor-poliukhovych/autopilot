using System.Globalization;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pool;

/// <summary>
/// The real <see cref="IPoolTasks"/>: reads tasks from the project's work item source, triages through the
/// pipeline, writes answers and bug tasks into the workspace tasks, and merges into the integration branch.
/// Answers go into the text of a workspace task; for a task that lives in a tracker (the pool cannot edit it)
/// they are kept as notes in the workspace and added to the task text when the pipeline reads it. Bug tasks need workspace tasks.
/// </summary>
public sealed class PipelinePoolTasks(
    AutopilotPipeline pipeline,
    IWorkItemSource items,
    TriageStore triage,
    LocalTaskService? tasks,
    GitClient git,
    AutopilotConfig config,
    IntegrationService? integration,
    PoolStateStore? state = null,
    TimeProvider? clock = null,
    string? worktreeRoot = null) : IPoolTasks
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _triageGates = new(StringComparer.Ordinal);

    public async Task<bool> IsGoneAsync(string workItemId, CancellationToken ct)
    {
        var item = await items.GetAsync(workItemId, ct).ConfigureAwait(false);
        return item is null || string.Equals(item.State, "closed", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<PoolTaskInfo?> DescribeAsync(string workItemId, CancellationToken ct)
    {
        var item = await items.GetAsync(workItemId, ct).ConfigureAwait(false);
        if (item is null)
        {
            return null;
        }

        // Paths, most reliable first: a Paths: line a person wrote, then what triage expects, then (unknown) the whole project.
        var record = await triage.LoadRecordAsync(workItemId, ct).ConfigureAwait(false);
        var current = record is not null && record.TextHash == TriageStore.TextHash(item) ? record.Result : null;
        var declared = PoolTaskHints.PathsFrom(item.Body);
        var (paths, source) = declared.Count > 0 ? (declared, PathSource.Declared)
            : current?.WritePaths is { Count: > 0 } expected ? (expected, PathSource.Triage)
            : (config.WritablePaths, PathSource.Project);
        return new PoolTaskInfo(item.Title, item.Body, paths, PoolTaskHints.DependenciesFrom(item.Labels), current?.Topic, source);
    }

    public Task<string?> ReleaseLeftoversAsync(string workItemId, CancellationToken ct) =>
        new RunLeftovers(git, config.BranchPrefix, BaseBranches, config.CommitStyle).ReleaseAsync(workItemId, ct);

    // The branches a task branch may have been merged into: the base branch and the integration branch.
    private IReadOnlyList<string> BaseBranches()
    {
        var names = new List<string> { config.BaseBranch };
        if (integration?.CurrentBranch() is { } branch)
        {
            names.Add(branch);
        }

        return names;
    }

    public async Task<PoolTriage> TriageStateAsync(string workItemId, CancellationToken ct)
    {
        var item = await items.GetAsync(workItemId, ct).ConfigureAwait(false);
        if (item is null)
        {
            return new PoolTriage(PoolTriageState.Missing, $"Work item {workItemId} was not found.");
        }

        var record = await triage.LoadRecordAsync(workItemId, ct).ConfigureAwait(false);
        if (record is null)
        {
            return new PoolTriage(PoolTriageState.Missing, "The task has not been triaged yet.");
        }

        if (record.TextHash != TriageStore.TextHash(item))
        {
            return new PoolTriage(PoolTriageState.Missing, "The text of the task changed since it was triaged.");
        }

        // A needs-human answer often says "this code does not exist yet". When the integration branch has moved
        // since that triage, the code may be there now, so the answer is not current: triage again.
        if (record.Result.Label == TriageLabel.NeedsHuman && git is not null
            && await triage.LoadBaseCommitAsync(workItemId, ct).ConfigureAwait(false) is { Length: > 0 } triagedAt
            && await git.ResolveBranchAsync(integration?.CurrentBranch() ?? config.BaseBranch, ct).ConfigureAwait(false) is { } head
            && !string.Equals(head.Commit, triagedAt, StringComparison.OrdinalIgnoreCase))
        {
            return new PoolTriage(PoolTriageState.Missing, "The integration branch moved since the task was triaged.");
        }

        return new PoolTriage(record.Result.Label == TriageLabel.AgentReady ? PoolTriageState.AgentReady : PoolTriageState.NeedsHuman, record.Result.Reason)
        {
            AlreadyDone = record.Result.AlreadyDone,
            Options = record.Result.Options,
            Recommended = record.Result.Recommended,
        };
    }

    public async Task<ParkEvidence?> ParkEvidenceAsync(string workItemId, CancellationToken ct) =>
        await Evidence().CollectAsync(workItemId, RunFolder(workItemId), ct).ConfigureAwait(false);

    public async Task<DoneQuestion?> DoneQuestionAsync(string workItemId, CancellationToken ct)
    {
        if (await items.GetAsync(workItemId, ct).ConfigureAwait(false) is not { } item
            || await triage.LoadRecordAsync(workItemId, ct).ConfigureAwait(false) is not { } record)
        {
            return null;
        }

        return new DoneQuestion(workItemId, item.Title, item.Body, record.Result.Reason, record.Result.AcceptanceCriteria);
    }

    public async Task<DoneProof?> ProveDoneAsync(string workItemId, IReadOnlyList<string> criteria, DoneCheck check, CancellationToken ct) =>
        await Evidence().ProveDoneAsync(workItemId, criteria, check, ct).ConfigureAwait(false);

    private ParkEvidenceCollector Evidence() =>
        new(git, config, () => integration?.CurrentBranch() ?? config.BaseBranch, worktreeRoot ?? GitClient.DefaultWorktreeRoot(git.RepositoryPath));

    public Task AnswerAsync(string workItemId, string text, CancellationToken ct)
    {
        // A tracker's ids can look like workspace task numbers, so the source decides, not the number.
        if (state is not null && items is not LocalTaskWorkItemSource)
        {
            state.AddNote(workItemId, text, (clock ?? TimeProvider.System).GetUtcNow());
            return Task.CompletedTask;
        }

        if (tasks is null || !LocalTaskService.TryParseNumber(workItemId, out var number) || tasks.Get(number) is not { } task)
        {
            throw new InvalidOperationException($"Task {workItemId} is not a workspace task, so the pool cannot write into it.");
        }

        var body = string.IsNullOrWhiteSpace(task.Body) ? text : task.Body.TrimEnd() + "\n\n" + text;
        tasks.Update(number, null, body, "pool master");
        return Task.CompletedTask;
    }

    public async Task AcceptAssumptionAsync(string workItemId, string reason, CancellationToken ct)
    {
        if (await items.GetAsync(workItemId, ct).ConfigureAwait(false) is not { } item
            || await triage.LoadRecordAsync(workItemId, ct).ConfigureAwait(false) is not { } record)
        {
            return;
        }

        await triage.SaveAsync(item, record.Result with { Label = TriageLabel.AgentReady, Reason = reason }, ct).ConfigureAwait(false);
    }

    public async Task<PoolTriage> RetriageAsync(string workItemId, CancellationToken ct)
    {
        // Triages of different tasks may run at the same time; two triages of one task never do (a per-task gate).
        var gate = _triageGates.GetOrAdd(workItemId, _ => new SemaphoreSlim(1, 1));
        var waited = !gate.Wait(0);
        if (waited)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            // Another triage of this task finished while we waited: use its stored result instead of triaging again.
            if (waited && await TriageStateAsync(workItemId, ct).ConfigureAwait(false) is { State: not PoolTriageState.Missing } stored)
            {
                return stored;
            }

            var results = await pipeline.TriageAsync(workItemId, ct).ConfigureAwait(false);
            if (results.Count == 0 || results[0].Triage is null)
            {
                return new PoolTriage(PoolTriageState.Missing, (results.Count > 0 ? results[0].Error : null) ?? "The triage gave no result.");
            }
        }
        finally
        {
            gate.Release();
        }

        // Read the stored result back: that is what implement will see.
        return await TriageStateAsync(workItemId, ct).ConfigureAwait(false);
    }

    public async Task PrepareRetryAsync(string workItemId, CancellationToken ct)
    {
        var branch = config.BranchPrefix + workItemId;
        if (!await git.BranchExistsAsync(branch, ct).ConfigureAwait(false))
        {
            return;
        }

        for (var attempt = 1; ; attempt++)
        {
            var kept = $"{branch}-attempt-{attempt.ToString(CultureInfo.InvariantCulture)}";
            if (!await git.BranchExistsAsync(kept, ct).ConfigureAwait(false))
            {
                await git.KeepBranchAsync(branch, kept, ct).ConfigureAwait(false);
                return;
            }
        }
    }

    public Task<string> CreateBugAsync(string title, string body, CancellationToken ct)
    {
        if (tasks is null)
        {
            return Task.FromResult("(not created: this project's tasks live in a tracker)");
        }

        var bug = tasks.Add(title, body, ["bug", "from-pool"], "pool master");
        return Task.FromResult("#" + bug.Id);
    }

    public Task<IReadOnlyList<string>?> SplitAsync(string workItemId, IReadOnlyList<BudgetSubtask> subtasks, CancellationToken ct)
    {
        if (WorkspaceTask(workItemId) is not { } parent)
        {
            return Task.FromResult<IReadOnlyList<string>?>(null);
        }

        IReadOnlyList<string> ids = [.. subtasks.Select(t => tasks!.AddChild(parent.Number, t.Title, t.Body, ["from-pool"], "pool master").Id)];
        return Task.FromResult<IReadOnlyList<string>?>(ids);
    }

    public Task<bool> RewriteAsync(string workItemId, string title, string body, CancellationToken ct)
    {
        var rewritten = WorkspaceTask(workItemId) is { } task && tasks!.Update(task.Number, title, body, "pool master");
        if (rewritten)
        {
            // ADR 0059: the new text starts from the base branch; the kept attempts of the old text stay as a reference.
            FreshStart.Mark(RunFolder(workItemId), "The pool master rewrote the task as a simpler one (budget end).");
        }

        return Task.FromResult(rewritten);
    }

    public Task<bool> CloseAsync(string workItemId, string reason, CancellationToken ct)
    {
        if (WorkspaceTask(workItemId) is not { } task)
        {
            return Task.FromResult(false);
        }

        tasks!.Comment(task.Number, "Closed as won't-do by the pool master: " + reason, "pool master");
        return Task.FromResult(tasks.Close(task.Number, "pool master"));
    }

    // The workspace task behind an id, or null when the project's tasks live in a tracker or it does not exist.
    private LocalTask? WorkspaceTask(string workItemId) =>
        items is LocalTaskWorkItemSource && tasks is not null && LocalTaskService.TryParseNumber(workItemId, out var number) ? tasks.Get(number) : null;

    public async Task<IntegrationResult?> IntegrateAsync(ImplementResult result, CancellationToken ct, Action? merging = null)
    {
        var runFolder = RunFolder(result.WorkItemId);
        IntegrationResult? merged = null;
        if (integration is { Enabled: true } && result.BranchName is not null)
        {
            try
            {
                merged = await integration.MergeAsync(result.WorkItemId, result.BranchName, ct,
                    Path.Combine(runFolder, "post-merge-check.log"), merging).ConfigureAwait(false);
            }
            catch (IntegrationBranchBusyException)
            {
                // ADR 0051: the gated head stays, marked so that the next pass only merges it.
                var waiting = result.BranchName;
                await RunCheckpoint.UpdateAsync(runFolder, c => c with { MergeWaiting = waiting }, CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }

        // ADR 0056: a conflict is the note of the next attempt, written next to the gated result; the task text stays.
        // Merged, or refused by the check after the merge: the gated result is used up. No integration branch: it stays.
        if (merged is { Merged: false, ConflictFiles: { } files } && result.BranchName is { } conflicting)
        {
            await NoteConflictAsync(runFolder, conflicting, files, ct).ConfigureAwait(false);
        }
        else if (merged is not null)
        {
            GatedRecord.Delete(runFolder);
        }

        // The run is over, merged or not. A merge that was interrupted threw instead, and keeps the checkpoint.
        RunCheckpoint.Delete(runFolder);
        return merged;
    }

    // The gated result gets its reason only when the branch that conflicted is the head the gate passed. Any other
    // branch never passed the gate as it is, so its next attempt goes the full way.
    private async Task NoteConflictAsync(string runFolder, string branch, IReadOnlyList<string> files, CancellationToken ct)
    {
        if (await GatedRecord.LoadAsync(runFolder, ct).ConfigureAwait(false) is { } gated
            && await git.ResolveBranchAsync(branch, ct).ConfigureAwait(false) is { } head
            && string.Equals(head.Commit, gated.GatedHead, StringComparison.OrdinalIgnoreCase))
        {
            await (gated with { Reason = new DeltaReason(DeltaReason.MergeConflict, files, integration?.CurrentBranch()) }).SaveAsync(runFolder, ct).ConfigureAwait(false);
            return;
        }

        GatedRecord.Delete(runFolder);
    }

    public async Task<ImplementResult?> FinishedEarlierAsync(string workItemId, CancellationToken ct)
    {
        if (integration is not { Enabled: true } || integration.CurrentBranch() is not { } target)
        {
            return null;
        }

        var runFolder = RunFolder(workItemId);
        if (await RunCheckpoint.LoadAsync(runFolder, ct).ConfigureAwait(false) is not { GatedHead: { } gated } checkpoint
            || await items.GetAsync(workItemId, ct).ConfigureAwait(false) is not { } item
            || checkpoint.TextHash != TriageStore.TextHash(item)
            || !await git.IsAncestorAsync(gated, "refs/heads/" + target, ct).ConfigureAwait(false))
        {
            return null;
        }

        var branch = config.BranchPrefix + workItemId;
        await integration.RecordEarlierMergeAsync(workItemId, branch, ct).ConfigureAwait(false);
        RunCheckpoint.Delete(runFolder);
        GatedRecord.Delete(runFolder);
        // The gate decision was not kept with the checkpoint; gate.json in the run folder is what shows it passed with an approving review.
        var decision = Local.GateReport.ReadPassedAndApproved(runFolder) ? new Gate.GateDecision(Gate.GateOutcome.Passed, []) : null;
        return new ImplementResult(workItemId, ImplementOutcome.Published, $"Merged into {target} before the pool stopped.", branch, runFolder, decision);
    }

    public async Task<ImplementResult?> IntegratedAsync(string workItemId, CancellationToken ct)
    {
        var branch = config.BranchPrefix + workItemId;
        if (integration is null || await integration.BranchHoldingTaskAsync(workItemId, branch, ct).ConfigureAwait(false) is not { } target)
        {
            return null;
        }

        var runFolder = RunFolder(workItemId);
        var decision = Local.GateReport.ReadPassedAndApproved(runFolder) ? new Gate.GateDecision(Gate.GateOutcome.Passed, []) : null;
        return new ImplementResult(workItemId, ImplementOutcome.Published, $"Already merged into the integration branch {target}; no agent ran.", branch, Decision: decision);
    }

    public Task AddHistoryAsync(string workItemId, string line, CancellationToken ct)
    {
        if (WorkspaceTask(workItemId) is { } task)
        {
            tasks!.AppendHistory(task.Number, LocalTaskService.HistoryKind.Pool, line);
        }

        return Task.CompletedTask;
    }

    public async Task<ImplementResult?> GatedEarlierAsync(string workItemId, CancellationToken ct)
    {
        if (integration is not { Enabled: true } || integration.CurrentBranch() is not { } target)
        {
            return null;
        }

        // Only the head the gate passed is merged without a new run: the task text is the same and the task branch still points at it.
        var runFolder = RunFolder(workItemId);
        if (await RunCheckpoint.LoadAsync(runFolder, ct).ConfigureAwait(false) is not { GatedHead: { } gated, MergeWaiting: { } branch } checkpoint
            || await items.GetAsync(workItemId, ct).ConfigureAwait(false) is not { } item
            || checkpoint.TextHash != TriageStore.TextHash(item)
            || await git.ResolveBranchAsync(branch, ct).ConfigureAwait(false) is not { } head
            || !string.Equals(head.Commit, gated, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return new ImplementResult(workItemId, ImplementOutcome.Published, $"The gate passed earlier; only the merge into {target} was left.", branch, runFolder);
    }

    // The pipeline keeps its runs under the same data folder as the triage store: <data>/out/triage.
    private string RunFolder(string workItemId) =>
        ProjectPaths.RunFolder(git.RepositoryPath, workItemId, Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(triage.Folder))));
}
