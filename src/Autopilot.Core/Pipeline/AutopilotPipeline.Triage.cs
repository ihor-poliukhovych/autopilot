using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Diagnostics;
using Autopilot.Core.Diff;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Investigate;
using Autopilot.Core.Local;
using Autopilot.Core.Prompts;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pipeline;

public sealed partial class AutopilotPipeline
{
    /// <summary>Worktree for triage. '@' cannot appear in an id, so no agent worktree can have this name.</summary>
    public const string TriageWorktreeName = "@triage";

    /// <summary>
    /// Triages one item or every open one. An item triage calls a question (<see cref="TaskKind.Investigate"/>) is investigated
    /// right after, when the project has investigations on and the task has no report for its current text (ADR 0133).
    /// </summary>
    public async Task<IReadOnlyList<TriageItemResult>> TriageAsync(string? workItemId, CancellationToken ct)
    {
        var results = await TriageCoreAsync(workItemId, ct).ConfigureAwait(false);
        if (!_config.Investigate.Enabled || results.All(r => r.Triage is not { Kind: TaskKind.Investigate }))
        {
            return results;
        }

        var after = new List<TriageItemResult>();
        foreach (var entry in results)
        {
            after.Add(entry.Triage is { Kind: TaskKind.Investigate } question && await InvestigationDueAsync(question, entry.WorkItemId, ct).ConfigureAwait(false)
                ? await InvestigateAfterTriageAsync(entry, ct).ConfigureAwait(false)
                : entry);
        }

        return after;
    }

    private async Task<bool> InvestigationDueAsync(TriageResult triage, string id, CancellationToken ct)
    {
        var item = await options.WorkItems.GetAsync(id, ct).ConfigureAwait(false);
        if (item is null || item.Finished)
        {
            return false;
        }

        var record = await InvestigationStore.LoadAsync(_projectRoot, id, options.DataFolder, ct).ConfigureAwait(false);
        return InvestigationTransitions.IsDue(_config.Investigate.Enabled, triage.Kind, record?.TextHash, TriageStore.TextHash(item));
    }

    // The investigation replaces the question's triage result with its outcome; when it cannot run, the question stays as it was and the reason is reported.
    private async Task<TriageItemResult> InvestigateAfterTriageAsync(TriageItemResult entry, CancellationToken ct)
    {
        var investigated = await InvestigateAsync(entry.WorkItemId, ct).ConfigureAwait(false);
        if (investigated.Succeeded)
        {
            return new TriageItemResult(entry.WorkItemId, entry.Title, investigated.Triage, null);
        }

        Write($"{entry.WorkItemId}: the investigation did not run: {investigated.Error}");
        return entry;
    }

    private async Task<IReadOnlyList<TriageItemResult>> TriageCoreAsync(string? workItemId, CancellationToken ct)
    {
        if (workItemId is not null && !ProjectPaths.IsValidId(workItemId))
        {
            return [new TriageItemResult(workItemId, string.Empty, null, ProjectPaths.InvalidIdMessage(workItemId))];
        }

        IReadOnlyList<WorkItem> items;
        if (workItemId is null)
        {
            items = await options.WorkItems.ListOpenAsync(ct).ConfigureAwait(false);
        }
        else
        {
            var item = await options.WorkItems.GetAsync(workItemId, ct).ConfigureAwait(false);
            if (item is null)
            {
                return [new TriageItemResult(workItemId, string.Empty, null, $"Work item {workItemId} was not found.")];
            }

            // The list of open items leaves a finished item out; asking for it by id gets the same answer (ADR 0078).
            if (item.Finished)
            {
                return [new TriageItemResult(item.Id, item.Title, null, $"Work item {item.Id} is finished in the tracker (state {item.State}); it is not triaged.")];
            }

            items = [item];
        }

        // Every id is checked before any work starts; a bad one is reported and skipped, not fatal.
        var results = items
            .Where(i => !ProjectPaths.IsValidId(i.Id))
            .Select(i => new TriageItemResult(i.Id, i.Title, null, ProjectPaths.InvalidIdMessage(i.Id)))
            .ToList();
        items = items.Where(i => ProjectPaths.IsValidId(i.Id)).ToList();
        if (items.Count == 0)
        {
            return results;
        }

        // One triage per task at a time, across processes (the web UI and the pool): the second one is refused.
        var taskLocks = new List<IDisposable>();
        try
        {
            if (options.AcquireTriageLock is { } acquire)
            {
                var free = new List<WorkItem>();
                foreach (var item in items)
                {
                    try
                    {
                        taskLocks.Add(acquire(item.Id));
                        free.Add(item);
                    }
                    catch (Pool.TaskLockHeldException ex)
                    {
                        results.Add(new TriageItemResult(item.Id, item.Title, null, $"Not triaged: {ex.Message}"));
                    }
                }

                items = free;
                if (items.Count == 0)
                {
                    return results;
                }
            }

            await TriageLockedAsync(workItemId, items, results, ct).ConfigureAwait(false);
            return results;
        }
        finally
        {
            foreach (var taskLock in taskLocks)
            {
                taskLock.Dispose();
            }
        }
    }

    private async Task TriageLockedAsync(string? workItemId, IReadOnlyList<WorkItem> items, List<TriageItemResult> results, CancellationToken ct)
    {
        // Each task is read on the branch it will be built on, so items of different releases get their own checkout.
        foreach (var group in items.GroupBy(ReadBranchOf, StringComparer.Ordinal).ToList())
        {
            await TriageBranchAsync(workItemId, group.Key, group.ToList(), results, ct).ConfigureAwait(false);
        }
    }

    private string ReadBranchOf(WorkItem item) => options.ReadTaskRelease ? TaskBaseBranch.Of(_config, _projectRoot, item) : _config.BaseBranch;

    private async Task TriageBranchAsync(string? workItemId, string branch, IReadOnlyList<WorkItem> items, List<TriageItemResult> results, CancellationToken ct)
    {
        var baseCommit = await ResolveBaseAsync(branch, ct).ConfigureAwait(false);
        if (baseCommit is null)
        {
            results.AddRange(items.Select(i => new TriageItemResult(i.Id, i.Title, null, BaseMissingMessage(branch))));
            return;
        }

        var context = await LoadContextAsync(baseCommit, ct).ConfigureAwait(false);
        if (context.Missing.Count > 0)
        {
            results.AddRange(items.Select(i => new TriageItemResult(i.Id, i.Title, null, ContextMissingMessage(context))));
            return;
        }

        // Triage reads the code at that branch, in a worktree outside the project. One item whose task branch already
        // has commits of its own is read at that branch instead, so triage sees the work an earlier run did.
        // One item gets its own folder, so two triages of different items (a pool with several agents, a person
        // in the web UI) do not remove each other's worktree.
        var branchWork = workItemId is null ? null : await TaskBranchWorkAsync(workItemId, baseCommit, ct).ConfigureAwait(false);
        var worktree = Path.Combine(options.WorktreeRoot, workItemId is null ? TriageWorktreeName : $"{TriageWorktreeName}-{ProjectPaths.SafeId(workItemId)}");
        await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
        await _git.AddDetachedWorktreeAsync(worktree, branchWork?.Commit ?? baseCommit, ct).ConfigureAwait(false);
        try
        {
            foreach (var item in items)
            {
                Write($"{item.Id}: triage reads {branchWork?.Branch ?? branch} at {CommitId.Short(branchWork?.Commit ?? baseCommit, 12)}");
                results.Add(await TriageOneAsync(item, worktree, branch, baseCommit, context, ct, branchWork).ConfigureAwait(false));
            }
        }
        finally
        {
            await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
        }
    }

    private async Task<WorkItem> WithTrackerImagesAsync(WorkItem item, string runId, CancellationToken ct)
    {
        var filled = await TrackerItemImages.FillAsync(item, options.WorkItems,
            Path.Combine(ProjectPaths.RunFolder(_projectRoot, runId, options.DataFolder), TrackerItemImages.FolderName), ct).ConfigureAwait(false);
        return Spec.UiTaskDetector.IsUiTask(_config.Spec, filled.Title, filled.Body, filled.Labels) ? filled with { ProofRequested = true } : filled;
    }

    // The depends-on labels of the item (the same reading the pool uses) and whether each task is already in the base commit:
    // its task branch is an ancestor of it, or a merge commit for the task is in its history.
    private async Task<IReadOnlyList<PromptLibrary.TriageDependency>> ReadDependenciesAsync(WorkItem item, string baseCommit, CancellationToken ct)
    {
        var found = new List<PromptLibrary.TriageDependency>();
        foreach (var id in Pool.PoolTaskHints.DependenciesFrom(item.Labels)
            .Select(label => options.DependencyTasks is { } store ? Pool.DependencyIds.Resolve(Pool.DependencyIds.SourceOf(options.WorkItems), store, label) ?? label : label)
            .Distinct(StringComparer.Ordinal))
        {
            var depBranch = await NamingTemplates.ExistingTaskBranchAsync(_config, id, _git.BranchExistsAsync, ct).ConfigureAwait(false);
            var merged = ProjectPaths.IsValidId(id)
                && ((await _git.BranchExistsAsync(depBranch, ct).ConfigureAwait(false)
                    && await _git.IsAncestorAsync(depBranch, baseCommit, ct).ConfigureAwait(false))
                    || await _git.HasCommitMessageAsync(baseCommit, $"merge task {Regex.Escape(id)}([^0-9A-Za-z]|$)", ct).ConfigureAwait(false));
            WorkItem? dependency = null;
            if (!merged && ProjectPaths.IsValidId(id))
            {
                try
                {
                    dependency = await options.WorkItems.GetAsync(id, ct).ConfigureAwait(false);
                    dependency = dependency is null ? null : await WithTrackerImagesAsync(dependency, item.Id, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A task that cannot be read is listed without its text.
                }
            }

            found.Add(new PromptLibrary.TriageDependency(id, merged, dependency?.Title, dependency?.Body, dependency?.Images, dependency?.UnreadImages));
        }

        return found;
    }

    // A failing read of the answers never stops a triage: it then runs as before.
    private IReadOnlyList<TaskQuestion> ReadEarlierQuestions(string id)
    {
        try { return options.EarlierQuestions?.Invoke(id) ?? []; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return []; }
    }

    private IReadOnlyList<string> ReadLocalAnswers(string id)
    {
        try { return options.LocalAnswers?.Invoke(id) ?? []; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return []; }
    }

    /// <summary>
    /// ADR 0312, for a way to an agent that does not triage first: null when the item may go on, else why it waits. A stored
    /// verdict that is not needs-human is replaced, so the question is in the history and a person's answer to it counts.
    /// </summary>
    internal async Task<string?> HoldUnansweredSecurityAsync(WorkItem item, CancellationToken ct)
    {
        if (UnansweredSecurityTask.Check(item, options) is not { } hold)
        {
            return null;
        }

        if (hold.HistoryRead && (await _triageStore.LoadAsync(item.Id, ct).ConfigureAwait(false))?.Label != TriageLabel.NeedsHuman)
        {
            var held = new TriageResult(TriageLabel.NeedsHuman, hold.Reason, [], RiskLevel.High);
            await _triageStore.SaveAsync(item, held, ct).ConfigureAwait(false);
            await options.WorkItems.RecordTriageAsync(item.Id, held, ct).ConfigureAwait(false);
        }

        return hold.Reason;
    }

    // For the hold of a security task (ADR 0307): any answer or comment of a person. A failed read is not caught here.
    private bool PersonSpoke(string id) =>
        PersonAnswers.HasRealAnswer(options.EarlierQuestions?.Invoke(id) ?? [], [])
        || options.LocalAnswers?.Invoke(id) is { Count: > 0 }
        || (options.PersonCommented ?? throw new InvalidOperationException("The comments of this task source are not wired.")).Invoke(id);

    // The task branch's own work: null when there is no branch, or it has no commit that the base lacks.
    private async Task<PromptLibrary.TaskBranchWork?> TaskBranchWorkAsync(string workItemId, string baseCommit, CancellationToken ct)
    {
        var branch = await NamingTemplates.ExistingTaskBranchAsync(_config, workItemId, _git.BranchExistsAsync, ct).ConfigureAwait(false);
        if (!await _git.BranchExistsAsync(branch, ct).ConfigureAwait(false)
            || await _git.ResolveBranchAsync(branch, ct).ConfigureAwait(false) is not { } resolved
            || await _git.IsAncestorAsync(resolved.Commit, baseCommit, ct).ConfigureAwait(false))
        {
            return null;
        }

        // Against the merge base, so base commits the branch has not merged yet do not show as the branch's work.
        var since = await _git.MergeBaseAsync(baseCommit, resolved.Commit, ct).ConfigureAwait(false) ?? baseCommit;
        var files = (await _git.GetChangesAsync(since, resolved.Commit, ct).ConfigureAwait(false)).Select(c => c.Path).ToList();
        return files.Count == 0 ? null : new PromptLibrary.TaskBranchWork(branch, resolved.Commit, files);
    }

    private async Task<TriageItemResult> TriageOneAsync(WorkItem item, string worktree, string branch, string baseCommit, ProjectContext context, CancellationToken ct, PromptLibrary.TaskBranchWork? branchWork = null)
    {
        Write($"{item.Id}: triage");
        WarnCutComments(item);
        var tests = Autopilot.Core.Tasks.AcceptanceTestsSection.Parse(item.Body).Items;
        var dependencies = await ReadDependenciesAsync(item, baseCommit, ct).ConfigureAwait(false);
        // A task whose Paths include a path the tool policy blocks needs a person for that path: say so now, not after two failed runs (D-069).
        if (Autopilot.Core.Pool.PoolTaskHints.PathsFrom(item.Body).FirstOrDefault(path => Autopilot.Core.Paths.GlobMatcher.IsMatch(path, BlockedPaths())) is { } blocked)
        {
            var needs = new TriageResult(TriageLabel.NeedsHuman, $"Needs a person for {blocked}: the tool policy blocks that path, so no agent can change it.", [], RiskLevel.High);
            await _triageStore.SaveAsync(item, needs, ct).ConfigureAwait(false);
            await options.WorkItems.RecordTriageAsync(item.Id, needs, ct).ConfigureAwait(false);
            return new TriageItemResult(item.Id, item.Title, needs, null);
        }

        item = await WithTrackerImagesAsync(item, item.Id, ct).ConfigureAwait(false);
        // ADR 0275: a link to a site nobody trusted yet is a question for a person, asked before anything is opened.
        var linkReads = new List<Autopilot.Core.Net.LinkRead>();
        if (await AskAboutLinksAsync(item, ct).ConfigureAwait(false) is { } linkQuestion)
        {
            await _triageStore.SaveAsync(item, linkQuestion, ct).ConfigureAwait(false);
            await options.WorkItems.RecordTriageAsync(item.Id, linkQuestion, ct).ConfigureAwait(false);
            Write($"{item.Id}: waits for a person: {linkQuestion.Reason.Split('\n')[0]}");
            return new TriageItemResult(item.Id, item.Title, linkQuestion, null);
        }

        linkReads.AddRange(await ReadTrustedLinksAsync(item, ct).ConfigureAwait(false));
        var answered = EarlierAnswers.Answered(ReadEarlierQuestions(item.Id));
        var localAnswers = ReadLocalAnswers(item.Id);
        int? localAnswerCount = options.LocalAnswers is null ? null : Math.Max(localAnswers.Count, answered.Count);
        // ADR 0056: a change for an earlier text of this item passed the gate. Triage is shown that text and says whether
        // this one asks for the same scope; only then the next attempt is a delta attempt on the gated head.
        var gated = await GatedRecord.LoadAsync(ProjectPaths.RunFolder(_projectRoot, item.Id, options.DataFolder), ct).ConfigureAwait(false);
        if (gated is not null && gated.TextHash == TriageStore.TextHash(item))
        {
            gated = null;
        }

        var prompt = PromptLibrary.TriagePrompt(item, _config.RiskPaths, BlockedPaths().Except(_config.RiskPaths, StringComparer.Ordinal).ToList(), context, dependencies, answered, _config.Gate, branchWork,
            gated is null ? null : new PromptLibrary.GatedText(gated.Title, gated.Body), localAnswers, _config.WritablePaths,
            options.AutopilotMode?.Invoke() == true ? await RecentBaseCommitsAsync(ct).ConfigureAwait(false) : null,
            ImplementerCommands());
        if (linkReads.Count > 0)
        {
            prompt += "\n\n" + Autopilot.Core.Net.LinkTrust.PromptSection(linkReads);
        }

        var images = (item.Images ?? []).Concat(dependencies.SelectMany(d => d.Images ?? [])).ToList();
        var run = await RunAgentAsync(item.Id, AgentRole.Triage, worktree, prompt, [], ct, images: images).ConfigureAwait(false);
        if (!run.Succeeded)
        {
            return new TriageItemResult(item.Id, item.Title, null, $"The triage agent failed: {run.Error}");
        }

        // A plan the merge gate could not hold is refused here, in code, before any agent time is spent on it (ADR 0136).
        var maxSlices = Math.Min(OutputParser.MaxSlices, Math.Max(1, _config.Gate.MaxSliceMultiplier));
        var parsed = OutputParser.TryParseTriage(run, out var triage, out var error, tests, maxSlices);
        if (!parsed && error.StartsWith(OutputParser.SlicePlanRefused, StringComparison.Ordinal))
        {
            // A plan of layers (or too many slices) is refused once with the reason; triage answers again.
            Write($"{item.Id}: {error}; asking triage once more");
            run = await RunAgentAsync(item.Id, AgentRole.Triage, worktree, prompt + "\n\n" + PromptLibrary.SlicePlanRefusedNote(error, maxSlices), [], ct, images: images).ConfigureAwait(false);
            if (!run.Succeeded)
            {
                return new TriageItemResult(item.Id, item.Title, null, $"The triage agent failed: {run.Error}");
            }

            parsed = OutputParser.TryParseTriage(run, out triage, out error, tests, maxSlices);
        }

        var askedAgain = false;
        // A question a person already answered is not asked again: triage gets the answer and judges the item once more.
        // When it asks the same thing again, the question stays and the UI shows it as asked again.
        if (parsed && triage is { Label: TriageLabel.NeedsHuman } asked
            && EarlierAnswers.Match(asked.Reason, asked.Options, answered) is { } repeated)
        {
            Write($"{item.Id}: the question was answered already; applying the answer");
            var again = await RunAgentAsync(item.Id, AgentRole.Triage, worktree, prompt + "\n\n" + PromptLibrary.AskedAgainNote(repeated), [], ct, images: images).ConfigureAwait(false);
            if (again.Succeeded && OutputParser.TryParseTriage(again, out var applied, out _, tests) && applied is not null)
            {
                triage = applied;
                run = again;
            }

            askedAgain = triage is { Label: TriageLabel.NeedsHuman } stillAsked
                && EarlierAnswers.Match(stillAsked.Reason, stillAsked.Options, answered) is not null;
        }

        if (!parsed || triage is null)
        {
            return new TriageItemResult(item.Id, item.Title, null, $"Could not read the triage answer: {error}");
        }

        // Limits and exceptions come last: a cut newest comment is never judged agent-ready, whatever the agent answered (ADR 0215).
        if (item.CutComments?.FirstOrDefault(c => c.Newest) is { } cutNewest)
        {
            // The agent's own question, options and plan answer another question; none of them may survive.
            triage = triage with
            {
                Label = TriageLabel.NeedsHuman,
                Reason = cutNewest.NeedsHumanReason,
                Options = null,
                Recommended = null,
                OptionActions = null,
                OptionProjects = null,
                Topic = null,
                AlreadyDone = false,
                Slices = null,
                TaskPaths = null,
            };
        }

        // ADR 0208: an agent-ready answer that needs a path the tool policy blocks is not agent-ready, whatever a person's answer allowed.
        if (triage is { Label: TriageLabel.AgentReady } && BlockedPathNeeded(triage) is { } needed)
        {
            Write($"{item.Id}: triage said agent-ready, but the change needs {needed}, which the tool policy blocks: needs a person");
            triage = new TriageResult(TriageLabel.NeedsHuman,
                $"Needs a person for {needed}: the tool policy blocks that path (a risk path or a protected path), so no agent can change it, even when an answer allowed it. A person must make that change.",
                [], RiskLevel.High);
        }

        // ADR 0312: whether a person answered comes from the task history, never from the model.
        if (UnansweredSecurityTask.Check(item, options) is { } hold)
        {
            Write($"{item.Id}: triage said {TriageStore.Label(triage.Label)}, but the security task waits for a person");
            triage = UnansweredSecurityTask.Apply(triage, hold);
        }

        // Code ties the answer to the text it was asked about: the hash of the gated text, never a value from the model.
        var sameScope = gated is not null && triage.Label == TriageLabel.AgentReady
            && run.StructuredOutput is { ValueKind: System.Text.Json.JsonValueKind.Object } answer
            && answer.TryGetProperty("sameScope", out var same) && same.ValueKind == System.Text.Json.JsonValueKind.True;
        triage = triage with
        {
            SameScopeAs = sameScope ? gated!.TextHash : null,
            ReadBranch = branchWork?.Branch ?? branch,
            ReadCommit = branchWork?.Commit ?? baseCommit,
            RatedForHold = prompt.Contains(PromptLibrary.AnsweredSecurityRule, StringComparison.Ordinal),
        };
        // Code, not the model, says which links were not read and why.
        if (Autopilot.Core.Net.LinkTrust.NotReadNote(linkReads) is { } notRead)
        {
            triage = triage with { Reason = triage.Reason.TrimEnd() + "\n\n" + notRead };
        }

        if (gated is not null)
        {
            Write($"{item.Id}: triage says the edited text has {(sameScope ? "the same scope as the text that passed the gate: a delta attempt" : "another scope than the text that passed the gate: the full flow")}");
        }

        await _triageStore.SaveAsync(item, triage, ct).ConfigureAwait(false);
        await options.WorkItems.RecordTriageAsync(item.Id, triage, ct).ConfigureAwait(false);
        await _triageStore.SaveBaseCommitAsync(item.Id, baseCommit, ct).ConfigureAwait(false);
        return new TriageItemResult(item.Id, item.Title, triage, null) { LocalAnswerCount = localAnswerCount, AskedAgain = askedAgain };
    }

    // A comment of the tracker item that was cut is named in the log (ADR 0215).
    private void WarnCutComments(WorkItem item)
    {
        foreach (var cut in item.CutComments ?? [])
        {
            Write(cut.Warning(item.Id));
        }
    }

    // The first path the tool policy blocks that the triage plan (write paths, task paths) says the agent will write; null when none.
    // Answers are read by the triage prompt, not here: an answer may name a path a person already changed or that must stay untouched.
    private string? BlockedPathNeeded(TriageResult triage)
    {
        var blocked = BlockedPaths();
        // An entry that starts with "!" names what the task leaves out, never a path the change needs.
        return (triage.WritePaths ?? []).Concat(triage.TaskPaths ?? [])
            .Where(path => !path.TrimStart().StartsWith('!'))
            .FirstOrDefault(path => Autopilot.Core.Paths.GlobMatcher.IsMatch(path, blocked));
    }

    // The latest commits of the base, so an "already done" triage can cite one (ADR 0207).
    private async Task<IReadOnlyList<string>> RecentBaseCommitsAsync(CancellationToken ct)
    {
        var log = await GitClient.RunAsync(_git.RepositoryPath, ["log", "-n", "60", "--format=%h %s", _config.BaseBranch, "--"], ct).ConfigureAwait(false);
        return log.Succeeded ? log.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
    }
}
