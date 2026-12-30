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
    string? worktreeRoot = null,
    LocalTaskService? copies = null) : IPoolTasks
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _triageGates = new(StringComparer.Ordinal);

    public async Task<bool> IsGoneAsync(string workItemId, CancellationToken ct)
    {
        var item = await items.GetAsync(workItemId, ct).ConfigureAwait(false);
        return item is null || item.Finished || string.Equals(item.State, "closed", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<string?> PublishedBranchAsync(string workItemId, CancellationToken ct)
    {
        foreach (var name in NamingTemplates.TaskBranchNames(config, workItemId))
        {
            if (await git.BranchExistsAsync(name, ct).ConfigureAwait(false))
            {
                return name;
            }
        }

        return null;
    }

    public async Task<bool> IsBranchMergedAsync(string branch, CancellationToken ct)
    {
        var targets = new List<string> { "refs/heads/" + config.BaseBranch, $"refs/remotes/{config.Remote}/{config.BaseBranch}" };
        if (integration is { Enabled: true } && integration.Info() is { Branch: { Length: > 0 } integrationBranch })
        {
            targets.Add("refs/heads/" + integrationBranch);
        }

        foreach (var target in targets)
        {
            try
            {
                if (await git.IsAncestorAsync("refs/heads/" + branch, target, ct).ConfigureAwait(false))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A branch or remote that does not exist cannot contain the task.
            }
        }

        return false;
    }

    public async Task<bool> IsPersonAsync(string workItemId, CancellationToken ct)
    {
        var item = await items.GetAsync(workItemId, ct).ConfigureAwait(false);
        return item is not null && PersonTasks.HasLabel(item.Labels);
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
        // ADR 0166: a tracker item's depends-on:N label lives on its local copy (found by the external id), N being the tracker id.
        IEnumerable<string> dependencyLabels = item.Labels;
        // In a tracker project the CLI passes the copies through `copies`; `tasks` stays null so no other path treats the tracker as local.
        if (items is not LocalTaskWorkItemSource && (copies ?? tasks)?.FindByExternalId(workItemId) is { } copy)
        {
            dependencyLabels = item.Labels.Concat(copy.Labels);
        }

        DateTimeOffset? decidedAt = null;
        var local = items is LocalTaskWorkItemSource ? tasks : copies ?? tasks;
        var localTask = items is LocalTaskWorkItemSource && LocalTaskService.TryParseNumber(workItemId, out var number) ? local?.Get(number) : local?.FindByExternalId(workItemId);
        if (localTask is not null && local?.Show(localTask.Number) is { } detail)
        {
            decidedAt = EarlierAnswers.PersonDecidedAt(detail.Comments, detail.History);
        }

        // The shared reader gives the id the pool waits under; an id it cannot resolve stays as written (the pool then reports it).
        var dependencyStore = copies ?? tasks;
        var dependencySource = DependencyIds.SourceOf(items);
        var dependencies = PoolTaskHints.DependenciesFrom(dependencyLabels)
            .Select(label => dependencyStore is null ? label : DependencyIds.Resolve(dependencySource, dependencyStore, label) ?? label)
            .Distinct(StringComparer.Ordinal).ToList();
        return new PoolTaskInfo(item.Title, item.Body, paths, dependencies, current?.Topic, source) { Labels = item.Labels, PersonDecidedAt = decidedAt };
    }

    public Task<string?> ReleaseLeftoversAsync(string workItemId, CancellationToken ct) =>
        new RunLeftovers(git, config, BaseBranches, config.CommitStyle).ReleaseAsync(workItemId, ct);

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
            return new PoolTriage(PoolTriageState.Missing, "The text of the task changed since it was triaged.") { Why = "the task text changed" };
        }

        // ADR 0212: a stored needs-human triage waits for a person. A moved base or integration branch alone does not
        // make it stale; changed labels do (a record written before the fingerprint was kept counts as unchanged).
        if (record.Result.Label == TriageLabel.NeedsHuman && record.LabelHash is { } labelHash && labelHash != TriageStore.LabelHash(item))
        {
            return new PoolTriage(PoolTriageState.Missing, TriageStore.LabelsChangedDetail) { Why = TriageStore.LabelsChangedWhy };
        }

        // ADR 0312: a stored agent-ready verdict does not let a labelled task in when nobody answered, whenever the label came.
        if (record.Result.Label == TriageLabel.AgentReady && SecurityTask.IsLabelled(item.Labels)
            && await pipeline.HoldUnansweredSecurityAsync(item, ct).ConfigureAwait(false) is { } held)
        {
            return new PoolTriage(PoolTriageState.NeedsHuman, held);
        }

        return new PoolTriage(record.Result.Label == TriageLabel.AgentReady ? PoolTriageState.AgentReady : PoolTriageState.NeedsHuman, record.Result.Reason)
        {
            AlreadyDone = record.Result.AlreadyDone,
            Options = record.Result.Options,
            Recommended = record.Result.Recommended,
        };
    }

    public async Task<string?> SecurityHoldAsync(string workItemId, CancellationToken ct) =>
        await items.GetAsync(workItemId, ct).ConfigureAwait(false) is { } item && SecurityTask.IsLabelled(item.Labels)
            ? await pipeline.HoldUnansweredSecurityAsync(item, ct).ConfigureAwait(false)
            : null;

    public async Task<ParkEvidence?> ParkEvidenceAsync(string workItemId, CancellationToken ct) =>
        await Evidence().CollectAsync(workItemId, RunFolder(workItemId), ct).ConfigureAwait(false);

    public async Task<DoneQuestion?> DoneQuestionAsync(string workItemId, CancellationToken ct)
    {
        if (await items.GetAsync(workItemId, ct).ConfigureAwait(false) is not { } item
            || await triage.LoadRecordAsync(workItemId, ct).ConfigureAwait(false) is not { } record)
        {
            return null;
        }

        var read = await Evidence().ReadBaseAsync(workItemId, ct).ConfigureAwait(false);
        return new DoneQuestion(workItemId, item.Title, item.Body, record.Result.Reason, record.Result.AcceptanceCriteria, read?.Commit, read?.Ref);
    }

    public async Task<DoneProof?> ProveDoneAsync(string workItemId, IReadOnlyList<string> criteria, DoneCheck check, CancellationToken ct) =>
        await Evidence().ProveDoneAsync(workItemId, criteria, check, ct).ConfigureAwait(false);

    private ParkEvidenceCollector Evidence() =>
        new(git, config, () => integration?.CurrentBranch() ?? config.BaseBranch, worktreeRoot ?? GitClient.DefaultWorktreeRoot(git.RepositoryPath))
        {
            TriageBaseCommit = triage.LoadBaseCommitAsync,
        };

    public Task<IReadOnlyList<ProcessImprovementItem>> ProcessImprovementsAsync(CancellationToken ct)
    {
        if (tasks is null || items is not LocalTaskWorkItemSource)
        {
            return Task.FromResult<IReadOnlyList<ProcessImprovementItem>>([]);
        }

        IReadOnlyList<ProcessImprovementItem> open =
        [
            .. tasks.List(label: Scheduling.ScheduledPromptRunner.ProcessImprovementLabel)
                .Where(t => !t.Closed && !t.Body.Contains(PersonAnswerHeading, StringComparison.Ordinal) && !ProcessImprovementReview.IsPersonLed(t.Labels, t.Body))
                .Select(t => new ProcessImprovementItem(t.Id, t.Title, t.Body,
                    t.Body.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.EndsWith('?')) ?? "Should this process improvement go into the pool?")),
        ];
        return Task.FromResult(open);
    }

    public async Task<IReadOnlyList<WeeklyCheckItem>> WeeklyChecksAsync(CancellationToken ct)
    {
        if (tasks is null || items is not LocalTaskWorkItemSource)
        {
            return [];
        }

        var found = new List<WeeklyCheckItem>();
        foreach (var task in tasks.List())
        {
            var comment = tasks.Show(task.Number)?.Comments.LastOrDefault(c => WeeklyCheckReview.GroupOf(c.Body) is not null)?.Body;
            if (comment is null || WeeklyCheckReview.GroupOf(comment) is not { } group)
            {
                continue;
            }

            var (evidence, missing) = await EvidenceAsync(task, group, comment, ct).ConfigureAwait(false);
            found.Add(new WeeklyCheckItem(task.Id, task.Title, group, comment, task.Labels, evidence, missing));
        }

        return found;
    }

    private async Task<(string? Evidence, string? Missing)> EvidenceAsync(LocalTask task, string group, string comment, CancellationToken ct)
    {
        // A task branch that is not merged may have an open pull request: the task is kept.
        var taskBranch = await NamingTemplates.ExistingTaskBranchAsync(config, task.Id, git.BranchExistsAsync, ct).ConfigureAwait(false);
        if (await git.BranchExistsAsync(taskBranch, ct).ConfigureAwait(false) && !await InMainAsync(taskBranch, ct).ConfigureAwait(false))
        {
            return (null, "the task has a branch that is not merged yet, so a pull request may be open.");
        }

        switch (group)
        {
            case "split":
                var children = tasks!.Children(task.Number);
                return children.Count > 0
                    ? ($"the task has {children.Count} child task(s): {string.Join(", ", children.Select(c => c.Id))}.", null)
                    : (null, "no child task of it exists.");
            case "done":
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(comment, @"\b[0-9a-f]{7,40}\b"))
                {
                    if (await InMainAsync(m.Value, ct).ConfigureAwait(false))
                    {
                        return ($"commit {m.Value} is in main.", null);
                    }
                }

                return (null, "no commit named in the check is in main.");
            default:
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(comment, @"(?:task\s+|#)(\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    if (m.Groups[1].Value != task.Id && tasks!.Get(int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)) is { Closed: false } other)
                    {
                        return ($"task {other.Id} (\"{other.Title}\") is open.", null);
                    }
                }

                return (null, "the other task the check names is not open.");
        }
    }

    private async Task<bool> InMainAsync(string revision, CancellationToken ct)
    {
        foreach (var main in new[] { "origin/main", "main" })
        {
            try
            {
                if (await git.IsAncestorAsync(revision, main, ct).ConfigureAwait(false))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A ref that cannot be read counts as "not in main": the task then goes through the normal check.
            }
        }

        return false;
    }

    public Task CommentAsync(string workItemId, string comment, CancellationToken ct)
    {
        if (tasks is not null && items is LocalTaskWorkItemSource && LocalTaskService.TryParseNumber(workItemId, out var number))
        {
            tasks.Comment(number, comment, "pool master");
        }

        return Task.CompletedTask;
    }

    /// <summary>The heading of a person's answer in a task text (the Inbox writes it).</summary>
    private const string PersonAnswerHeading = "## Answer from a person";

    /// <summary>How the master's note for the next attempt starts.</summary>
    public const string NextAttemptNotePrefix = "Notes for the next attempt (pool master):";

    public async Task AnswerAsync(string workItemId, string text, CancellationToken ct)
    {
        // A test a recorded answer proposes to remove waits in the Inbox for a confirmation (ADR 0257): no note asks for it.
        if (text.StartsWith(NextAttemptNotePrefix, StringComparison.Ordinal)
            && await AcceptanceRemoval.NoteAsksForProposedAsync(items, triage, workItemId, text, ct).ConfigureAwait(false))
        {
            return;
        }

        Answer(workItemId, text);
    }

    private void Answer(string workItemId, string text)
    {
        // A tracker's ids can look like workspace task numbers, so the source decides, not the number.
        if (state is not null && items is not LocalTaskWorkItemSource)
        {
            state.AddNote(workItemId, text, (clock ?? TimeProvider.System).GetUtcNow());
            return;
        }

        if (tasks is null || !LocalTaskService.TryParseNumber(workItemId, out var number) || tasks.Get(number) is not { } task)
        {
            throw new InvalidOperationException($"Task {workItemId} is not a workspace task, so the pool cannot write into it.");
        }

        var body = string.IsNullOrWhiteSpace(task.Body) ? text : task.Body.TrimEnd() + "\n\n" + text;
        tasks.Update(number, null, body, "pool master");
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

            // ADR 0212: tell the pool why the triage runs again; it records a Retriage run event (never a task note,
            // which agents read). A stored needs-human result that is still current means a person or an answer asked for
            // it; a stale one carries its own reason (text or labels).
            string? why = null;
            if (await TriageStateAsync(workItemId, ct).ConfigureAwait(false) is { State: not PoolTriageState.AgentReady } before)
            {
                why = before.Why ?? (before.State == PoolTriageState.NeedsHuman ? "a person or an answer asked for it" : null);
            }

            var results = await pipeline.TriageAsync(workItemId, ct).ConfigureAwait(false);
            if (results.Count == 0 || results[0].Triage is null)
            {
                return new PoolTriage(PoolTriageState.Missing, (results.Count > 0 ? results[0].Error : null) ?? "The triage gave no result.");
            }

            // Read the stored result back: that is what implement will see.
            return (await TriageStateAsync(workItemId, ct).ConfigureAwait(false)) with { RetriageReason = why };
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task PrepareRetryAsync(string workItemId, CancellationToken ct)
    {
        var branch = await NamingTemplates.ExistingTaskBranchAsync(config, workItemId, git.BranchExistsAsync, ct).ConfigureAwait(false);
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

    public async Task<string> CreateBugAsync(string sourceId, string title, string body, CancellationToken ct)
    {
        if (tasks is null)
        {
            return "(not created: this project's tasks live in a tracker)";
        }

        // The bug is made from the task that failed (ADR 0312).
        var source = LocalTaskService.TryParseNumber(sourceId, out var number) ? tasks.Get(number) : null;
        // ADR 0261: with the HTTP task source the bug is raised in the source; a source without that call refuses, and the pool goes on.
        if (Autopilot.Core.Intake.SourceTaskCreator.ActiveFor(tasks) is { } http)
        {
            if (DerivedSecurityLabel.SourceRefusal(source) is { } refusal)
            {
                return "(not created: " + refusal + ")";
            }

            try
            {
                var made = await Autopilot.Core.Intake.SourceTaskCreator.CreateAsync(http, Autopilot.Core.Intake.SourceTaskCreator.NewTask(title, body, null, "Raised by the pool master."), ct).ConfigureAwait(false);
                return "(created in the task source" + (string.IsNullOrWhiteSpace(made.Url) ? string.Empty : ": " + made.Url) + ")";
            }
            catch (Autopilot.Core.Workspace.WorkspaceException ex)
            {
                return "(not created: " + ex.Message + ")";
            }
        }

        string[] marks = ["bug", "from-pool"];
        var bug = tasks.Add(title, body, DerivedSecurityLabel.For(source?.Labels, marks), "pool master");
        return "#" + bug.Id;
    }

    public Task<IReadOnlyList<string>?> SplitAsync(string workItemId, IReadOnlyList<BudgetSubtask> subtasks, CancellationToken ct)
    {
        if (WorkspaceTask(workItemId) is not { } parent)
        {
            return Task.FromResult<IReadOnlyList<string>?>(null);
        }

        // ADR 0261: no task exists only in Autopilot. The pool needs the local ids of the subtasks to queue them, which a task made in
        // the source does not have yet, so with the HTTP source the split is refused (the task is left to a person) and the comment names the source.
        if (Autopilot.Core.Intake.SourceTaskCreator.ActiveFor(tasks!) is { } http)
        {
            tasks!.Comment(parent.Number, $"Not split: the tasks of this project live in the task source at {http.Url!.Trim()}, and a task made only in Autopilot would not exist there. Split it in the source.", "pool master");
            return Task.FromResult<IReadOnlyList<string>?>(null);
        }

        // The expected files only order the subtasks: a Paths: line would also limit what each one may change (ADR 0061).
        // A Paths line in a subtask text is rewritten as real globs, so the gate can match the files it allows.
        var order = SplitOrder.Dependencies(subtasks);
        var ids = new List<string>();
        for (var i = 0; i < subtasks.Count; i++)
        {
            string[] labels = ["from-pool", .. order[i].Select(earlier => "depends-on:" + ids[earlier])];
            ids.Add(tasks!.AddChild(parent.Number, subtasks[i].Title, TaskPaths.Normalize(subtasks[i].Body), labels, "pool master").Id);
        }

        return Task.FromResult<IReadOnlyList<string>?>(ids);
    }

    public Task<bool> RewriteAsync(string workItemId, string title, string body, CancellationToken ct)
    {
        var rewritten = WorkspaceTask(workItemId) is { } task && tasks!.Update(task.Number, title, body, EarlierAnswers.MasterRewriteAuthor);
        if (rewritten)
        {
            // ADR 0086: the new text starts from the base branch; the kept attempts of the old text stay as a reference.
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

    public async Task<CitedWork?> CheckCitedWorkAsync(string reason, CancellationToken ct) =>
        await DoneCitation.CheckAsync(git, config.BaseBranch, reason, ct).ConfigureAwait(false);

    public Task RemovePersonLabelAsync(string workItemId, CancellationToken ct)
    {
        if (WorkspaceTask(workItemId) is { } task)
        {
            tasks!.ChangeLabels(task.Number, null, [PersonTasks.Label]);
        }

        return Task.CompletedTask;
    }

    public Task<bool> CloseDoneAsync(string workItemId, string evidence, CancellationToken ct)
    {
        if (WorkspaceTask(workItemId) is not { } task)
        {
            return Task.FromResult(false);
        }

        tasks!.Comment(task.Number, $"Closed by the pool master: the work is already in {config.BaseBranch}, and the check proved it.\n{evidence}", "pool master");
        return Task.FromResult(tasks.Close(task.Number, "pool master"));
    }

    // The workspace task behind an id, or null when the project's tasks live in a tracker or it does not exist.
    private LocalTask? WorkspaceTask(string workItemId) =>
        items is LocalTaskWorkItemSource && tasks is not null && LocalTaskService.TryParseNumber(workItemId, out var number) ? tasks.Get(number) : null;

    public async Task<IntegrationResult?> IntegrateAsync(ImplementResult result, CancellationToken ct, Action? merging = null, Action? verifying = null)
    {
        var runFolder = RunFolder(result.WorkItemId);
        IntegrationResult? merged = null;
        if (integration is { Enabled: true } && result.BranchName is not null)
        {
            try
            {
                merged = await integration.MergeAsync(result.WorkItemId, result.BranchName, ct,
                    Path.Combine(runFolder, "post-merge-check.log"), merging, verifying).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IntegrationBranchBusyException or CiNotGreenException or MergeClaimUnconfirmedException)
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

        var branch = await NamingTemplates.ExistingTaskBranchAsync(config, workItemId, git.BranchExistsAsync, ct).ConfigureAwait(false);
        await integration.RecordEarlierMergeAsync(workItemId, branch, ct).ConfigureAwait(false);
        RunCheckpoint.Delete(runFolder);
        GatedRecord.Delete(runFolder);
        // The gate decision was not kept with the checkpoint; gate.json in the run folder is what shows it passed with an approving review.
        var decision = Local.GateReport.ReadPassedAndApproved(runFolder) ? new Gate.GateDecision(Gate.GateOutcome.Passed, []) : null;
        return new ImplementResult(workItemId, ImplementOutcome.Published, $"Merged into {target} before the pool stopped.", branch, runFolder, decision);
    }

    public async Task<ImplementResult?> IntegratedAsync(string workItemId, CancellationToken ct)
    {
        var branch = await NamingTemplates.ExistingTaskBranchAsync(config, workItemId, git.BranchExistsAsync, ct).ConfigureAwait(false);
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

    public async Task<bool> ApprovedAssertionHoldAsync(string workItemId, CancellationToken ct)
    {
        // Only the head the gate held (a person approved) or was cut off on is taken back to the gate: the text is
        // the same, the review approved, and the branch still points at it.
        if (await RunCheckpoint.LoadAsync(RunFolder(workItemId), ct).ConfigureAwait(false) is not { Review.Verdict: ReviewVerdict.Approve } checkpoint
            || checkpoint.GatedHead is not null || checkpoint.MergeWaiting is not null
            || (checkpoint.AssertionHold is not null && !RunCheckpoint.HoldApproved(pipeline?.ApprovalStore, workItemId))
            || (checkpoint.AssertionHold is null && checkpoint.GateResumes > 0)
            || (checkpoint.AssertionHold ?? checkpoint.GateStartedHead) is not { } held
            || await items.GetAsync(workItemId, ct).ConfigureAwait(false) is not { } item
            || checkpoint.TextHash != TriageStore.TextHash(item)
            || (checkpoint.AssertionHold is null && pipeline?.HasPersonNotes(item) == true))
        {
            return false;
        }

        var branch = await NamingTemplates.ExistingTaskBranchAsync(config, workItemId, git.BranchExistsAsync, ct).ConfigureAwait(false);
        return await git.ResolveBranchAsync(branch, ct).ConfigureAwait(false) is { } head
            && string.Equals(head.Commit, held, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<bool> CheckpointMatchesTaskAsync(string workItemId, CancellationToken ct) =>
        await RunCheckpoint.LoadAsync(RunFolder(workItemId), ct).ConfigureAwait(false) is { } checkpoint
        && await items.GetAsync(workItemId, ct).ConfigureAwait(false) is { } item
        && checkpoint.TextHash == TriageStore.TextHash(item);

    public Task DiscardCheckpointAsync(string workItemId, CancellationToken ct)
    {
        var runFolder = RunFolder(workItemId);
        RunCheckpoint.Delete(runFolder);
        GatedRecord.Delete(runFolder);
        return Task.CompletedTask;
    }

    // The pipeline keeps its runs under the same data folder as the triage store: <data>/out/triage.
    private string RunFolder(string workItemId) =>
        ProjectPaths.RunFolder(git.RepositoryPath, workItemId, Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(triage.Folder))));
}
