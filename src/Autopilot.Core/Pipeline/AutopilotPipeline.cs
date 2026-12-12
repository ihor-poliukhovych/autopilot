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

/// <summary>Everything the pipeline needs. The CLI builds the real set; tests pass fakes.</summary>
public sealed record AutopilotPipelineOptions
{
    /// <summary>Project root; must be the git repository's top-level folder.</summary>
    public required string ProjectRoot { get; init; }

    /// <summary>Folder with the project's tasks and out/. Null means <c>.autopilot/</c> in the project root.</summary>
    public string? DataFolder { get; init; }

    public required AutopilotConfig Config { get; init; }
    public required IWorkItemSource WorkItems { get; init; }
    public required IAgentRunner Runner { get; init; }
    public required IPublisher Publisher { get; init; }
    public required GitClient Git { get; init; }
    public required IGateFactsCollector Facts { get; init; }

    /// <summary>Folder for agent worktrees, outside the project.</summary>
    public required string WorktreeRoot { get; init; }

    /// <summary>The gate. Defaults to <see cref="MergeGate.Evaluate"/>.</summary>
    public Func<GateInput, AutopilotConfig, GateDecision> EvaluateGate { get; init; } = MergeGate.Evaluate;

    /// <summary>
    /// Runs <c>commands.setup</c> in the worktree: (command, working directory, timeout, token). Null runs the real shell.
    /// Tests replace it so that no process is started.
    /// </summary>
    public Func<string, string, TimeSpan, CancellationToken, Task<Process.ProcessResult>>? RunSetup { get; init; }

    /// <summary>Finds the chosen pipeline definition of a project. Tests replace it to run a custom definition.</summary>
    public Func<AutopilotConfig, PipelineDefinition> ResolvePipeline { get; init; } = PipelineRegistry.Resolve;

    /// <summary>Progress lines for a person. Null for silence.</summary>
    public TextWriter? Log { get; init; }

    /// <summary>
    /// The cap on Fixing → ReVerify → review rounds in one run, counted across the review step and the gate fix round.
    /// The default (<see cref="FixRoundCap.Default"/>) is what the shipped pipelines used before the cap existed.
    /// </summary>
    public int MaxFixRounds { get; init; } = FixRoundCap.Default;

    /// <summary>
    /// The read-only diagnostics MCP server, or null when diagnostics is off. When set, triage and
    /// implementer runs get it as the <c>diagnostics</c> server plus its four tools; the reviewer never does.
    /// </summary>
    public McpServerSpec? DiagnosticsServer { get; init; }

    /// <summary>
    /// How an implementer calls <c>autopilot adr next</c> for its own project to get an ADR or decision number. Null: it cannot,
    /// and takes the next free number it sees.
    /// </summary>
    public AdrNumberCli? AdrNumbers { get; init; }

    /// <summary>The workspace sign-ins taken in turn (ADR 0074). Used to fix the sign-in of a new agent session before it starts, so a resume keeps it. Null: none.</summary>
    public Autopilot.Core.Workspace.ClaudeSignInRotation? SignIns { get; init; }

    /// <summary>
    /// Takes the per-task triage lock (the id of the work item is the argument) and returns the handle that releases it.
    /// Throws <see cref="Pool.TaskLockHeldException"/> when a live process already triages that task. Null means no lock.
    /// </summary>
    public Func<string, IDisposable>? AcquireTriageLock { get; init; }

    /// <summary>
    /// Triage and investigate read the branch of each task's release (<see cref="TaskBaseBranch"/>), for callers whose Build does
    /// the same. Off in a pool run: its base branch is already set to the branch it builds on.
    /// </summary>
    public bool ReadTaskRelease { get; init; }

    /// <summary>
    /// Writes the "## Spec" section (work item id, its content) into the stored task text. Null leaves the task as it is:
    /// the Spec still reaches the implementer of this run. A tracker task is not written.
    /// </summary>
    public Func<string, Spec.SpecContent, CancellationToken, Task>? SaveSpec { get; init; }

    /// <summary>
    /// Writes a line into the history of the task (the work item id, the summary, the detail). The pipeline logs a re-plan of
    /// the slices there. Null logs nothing on the task; the run log has the line either way.
    /// </summary>
    public Func<string, string, string?, CancellationToken, Task>? LogOnTask { get; init; }

    /// <summary>
    /// The questions triage asked on a task, with their answers (<see cref="EarlierAnswers"/>). Triage gets the answered
    /// ones, and a new question that repeats one is not kept: triage is asked once more with the answer. Null for a task
    /// source that keeps no answers.
    /// </summary>
    public Func<string, IReadOnlyList<TaskQuestion>>? EarlierQuestions { get; init; }

    /// <summary>
    /// The comments a person wrote in Autopilot on a tracker item (the tracker does not have them). Triage gets them marked as
    /// local answers, so an answer given with <c>autopilot task comment</c> is not ignored. Null for a task source of local tasks.
    /// </summary>
    public Func<string, IReadOnlyList<string>>? LocalAnswers { get; init; }

    /// <summary>
    /// Prepares the read-only copies of the related projects (<c>related</c> in the config; the argument reports a warning for
    /// the run log). Triage and implementer runs read them and their prompts name them. Null: no related projects.
    /// </summary>
    public Func<Action<string>, CancellationToken, Task<IReadOnlyList<RelatedRepository>>>? PrepareRelated { get; init; }

    /// <summary>
    /// Runs one configured command line (the build, then the tests) in the task's worktree after a slice of a slice
    /// plan; the arguments are the command line and the worktree. Null runs it in the shell.
    /// </summary>
    public Func<string, string, CancellationToken, Task<SliceCommandResult>>? RunSliceCommand { get; init; }

    /// <summary>
    /// Runs the build and the tests for the red check after the red-test step. Null runs the configured commands like
    /// <see cref="RunSliceCommand"/> (the shell by default).
    /// </summary>
    public ITestRunner? TestRunner { get; init; }

    /// <summary>
    /// <c>--model</c> and <c>--effort</c> of the command. They win over the task's labels, the pool and project settings.
    /// Only the implementer runs use them; the other roles keep their own configured model.
    /// </summary>
    public Models.CliModelSelection? ModelSelection { get; init; }

    /// <summary>
    /// The goal checks a person stored on tasks (D-071). A task that has one gets the goal check step after its implementer
    /// run. Null: no task has one.
    /// </summary>
    public Tasks.IGoalCheckSource? GoalChecks { get; init; }

    /// <summary>The clock of the goal check's minutes cap. Null is the system clock; tests give a fake one.</summary>
    public TimeProvider? Clock { get; init; }

    /// <summary>
    /// Fetches the base branch (the arguments are the remote, the branch). Null runs <c>git fetch &lt;remote&gt; &lt;branch&gt;</c>
    /// in the project; a test gives its own so that nothing touches a network.
    /// </summary>
    public Func<string, string, CancellationToken, Task<FetchResult>>? FetchBase { get; init; }
}

/// <summary>
/// Triage, implement, review, gate, publish. The agent never commits, merges, or decides the outcome:
/// the harness commits, the gate decides, and a person merges.
/// </summary>
public sealed partial class AutopilotPipeline(AutopilotPipelineOptions options)
{
    private readonly AutopilotConfig _config = options.Config;
    private IReadOnlyList<RelatedRepository>? _relatedRepositories;
    private readonly GitClient _git = options.Git;
    private readonly TriageStore _triageStore = new(options.ProjectRoot, options.DataFolder);
    private readonly string _projectRoot = Path.GetFullPath(options.ProjectRoot);

    /// <summary>
    /// Told when a gate waited for another task's build and test of the same base: the task, when the waiting began and
    /// how long it took. The pool sets it to store the time, which does not count against the task's hours (ADR 0052).
    /// </summary>
    public Action<string, DateTimeOffset, TimeSpan>? GateWaited { get; set; }

    /// <summary>Told (work item id, stage word) when an implement run enters the reviewer or the gate. The pool runner sets it to write the slot's stage.</summary>
    public Action<string, string>? StageReporter { get; set; }

    /// <summary>When set, every step of a run is stored (role, round, times, tokens, cost). Null stores nothing.</summary>
    public Runs.AgentRunRecorder? AgentRunRecorder { get; set; }

    /// <summary>Told (work item id, step or null) when the gate starts or ends one of its commands. The pool runner sets it to write the slot's step.</summary>
    public Action<string, GateStepNote?>? StepReporter { get; set; }

    private void ReportGateStep(string id, GateStepNote? note)
    {
        try { StepReporter?.Invoke(id, note); }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }

    private void ReportStage(string id, string stage)
    {
        try { StageReporter?.Invoke(id, stage); }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
    }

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
                Write($"{item.Id}: triage reads {branchWork?.Branch ?? branch} at {Short(branchWork?.Commit ?? baseCommit)}");
                results.Add(await TriageOneAsync(item, worktree, branch, baseCommit, context, ct, branchWork).ConfigureAwait(false));
            }
        }
        finally
        {
            await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The review points of a rework instruction: its bullet lines (each comment prefixed with file:line), or the whole text
    /// as one point when it has none. They reach the implementer like the findings of REJECTED.md.
    /// </summary>
    public static IReadOnlyList<string> ReworkFindings(string instruction)
    {
        var bullets = instruction.ReplaceLineEndings("\n").Split('\n')
            .Where(l => l.StartsWith("- ", StringComparison.Ordinal) && l.Length > 2)
            .Select(l => l[2..])
            .ToList();
        return bullets.Count > 0 ? bullets : [instruction.Trim()];
    }

    /// <summary>
    /// Runs the pipeline for one item. With <paramref name="reworkInstruction"/> it continues on the task's existing branch
    /// (no 'branch already exists' failure, no clean start) and the instruction is what the implementer must fix.
    /// </summary>
    public Task<ImplementResult> ImplementAsync(string workItemId, CancellationToken ct) => ImplementAsync(workItemId, ct, null);

    public async Task<ImplementResult> ImplementAsync(string workItemId, CancellationToken ct, string? reworkInstruction)
    {
        if (!ProjectPaths.IsValidId(workItemId))
        {
            return new ImplementResult(workItemId, ImplementOutcome.Failed, ProjectPaths.InvalidIdMessage(workItemId));
        }

        var item = await options.WorkItems.GetAsync(workItemId, ct).ConfigureAwait(false);
        if (item is null)
        {
            return new ImplementResult(workItemId, ImplementOutcome.NotFound, $"Work item {workItemId} was not found.");
        }

        if (!ProjectPaths.IsValidId(item.Id))
        {
            return new ImplementResult(item.Id, ImplementOutcome.Failed, ProjectPaths.InvalidIdMessage(item.Id));
        }

        // A task whose investigation derived an agent-ready change gets that brief added to the text it implements (ADR 0133).
        item = InvestigationStore.WithBrief(item, await InvestigationStore.LoadAsync(_projectRoot, item.Id, options.DataFolder, ct).ConfigureAwait(false));
        var id = item.Id;
        item = await WithTrackerImagesAsync(item, id, ct).ConfigureAwait(false);

        // The steps of the project's chosen pipeline; only that definition is checked.
        List<(IPipelineStep Step, PipelineStep Definition)> steps;
        try
        {
            steps = LoadSteps(options.ResolvePipeline(_config));
        }
        catch (Exception ex) when (ex is PipelineDefinitionException or ArgumentException)
        {
            return new ImplementResult(id, ImplementOutcome.Failed, ex.Message);
        }

        var run = new StepRun(item);

        // Steps that need no worktree (the triage check) run first, in the order of the definition.
        var before = steps.TakeWhile(s => !s.Step.NeedsWorktree).ToList();
        foreach (var (step, definition) in before)
        {
            if (await step.RunAsync(run, definition, ct).ConfigureAwait(false) is { } stopped)
            {
                return stopped;
            }
        }

        var repoRoot = await _git.GetRepositoryRootAsync(ct).ConfigureAwait(false);
        if (!SamePath(repoRoot, _projectRoot))
        {
            return new ImplementResult(id, ImplementOutcome.Failed, $"The project folder must be the git repository root ({repoRoot}).");
        }

        var branch = await NamingTemplates.ExistingTaskBranchAsync(_config, id, _git.BranchExistsAsync, ct).ConfigureAwait(false);
        var rework = !string.IsNullOrWhiteSpace(reworkInstruction);
        var branchExists = await _git.BranchExistsAsync(branch, ct).ConfigureAwait(false);
        if (rework && !branchExists)
        {
            return new ImplementResult(id, ImplementOutcome.Failed, $"A rework needs the existing branch {branch}, and it does not exist.", branch);
        }

        if (!rework && branchExists)
        {
            return new ImplementResult(id, ImplementOutcome.Failed,
                $"Branch {branch} already exists from an earlier run. Review it, then delete it with 'git branch -D {branch}' to try again.", branch);
        }

        var baseCommit = await ResolveBaseAsync(_config.BaseBranch, ct).ConfigureAwait(false);
        if (baseCommit is null)
        {
            return new ImplementResult(id, ImplementOutcome.Failed, BaseMissingMessage(_config.BaseBranch));
        }

        var context = await LoadContextAsync(baseCommit, ct).ConfigureAwait(false);
        if (context.Missing.Count > 0)
        {
            return new ImplementResult(id, ImplementOutcome.Failed, ContextMissingMessage(context));
        }

        var runFolder = ProjectPaths.RunFolder(_projectRoot, id, options.DataFolder);
        Directory.CreateDirectory(runFolder);
        // How far an earlier run that did not finish got. It counts only for the same task text, and only when a retry continues.
        var textHash = TriageStore.TextHash(item);
        var stored = await RunCheckpoint.LoadAsync(runFolder, ct).ConfigureAwait(false);
        var saved = _config.Pool.Retry.Continue ? stored : null;
        if (saved?.TextHash != textHash)
        {
            saved = null;
        }

        // ADR 0086: the pool master rewrote the task as a simpler one with a fresh budget, and the text differs from the one
        // the last attempt worked on (or no checkpoint is left): the new attempt starts from the base branch.
        var freshStart = FreshStart.IsMarked(runFolder) && stored?.TextHash != textHash;
        if (!freshStart)
        {
            FreshStart.Clear(runFolder);
        }

        // The text the kept attempt was made for (ADR 0060); unknown for runs from before it.
        var attemptTextHash = ReadAttemptTextHash(runFolder);
        var previousFindings = ReadPreviousFindings(Path.Combine(runFolder, "REJECTED.md"));
        if (previousFindings.Count == 0 && saved is not null)
        {
            previousFindings = [.. saved.Findings];
        }

        await File.WriteAllTextAsync(Path.Combine(runFolder, BaseFileName), $"{_config.BaseBranch} {baseCommit}", ct).ConfigureAwait(false);

        // ADR 0056: a head that passed the gate and now gets a small new part (a merge conflict, a small edit of the text).
        var delta = rework ? null : await DeltaOfAsync(run, branch, runFolder, textHash, ct).ConfigureAwait(false);
        if (delta is { Reason.Kind: DeltaReason.TextEdit })
        {
            previousFindings = [.. previousFindings, PromptLibrary.TextEditedNote(delta.Record.GatedHead)];
        }
        else if (delta is { AtGatedHead: true } && saved is null && previousFindings.Count == 0)
        {
            // Nothing came after the gate: the change on the kept branch is the finished one, so only the merge is new.
            saved = new RunCheckpoint(textHash) { ImplementedHead = delta.Record.GatedHead, SelfReview = delta.Record.SelfReview, ReviewRound = delta.Record.ReviewRound + 1 };
        }

        if (freshStart && delta is null)
        {
            // The findings of the old text's attempts do not belong to the rewritten task.
            previousFindings = [];
        }

        var worktree = Path.Combine(options.WorktreeRoot, id);
        await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
        CreatedWorktree created;
        if (rework)
        {
            // The earlier checkpoint belongs to the finished run; the comments are the only open points.
            saved = null;
            Write($"{id}: rework: continuing on the existing branch {branch}");
            await _git.AddWorktreeOnBranchAsync(worktree, branch, ct).ConfigureAwait(false);
            previousFindings = [.. ReworkFindings(reworkInstruction!)];
            created = new CreatedWorktree(new PromptLibrary.RetryContinuation(1, previousFindings), null);
        }
        else
        {
            // A delta attempt (ADR 0056) keeps its kept branch: the gated head is on it.
            created = await CreateWorktreeAsync(run, branch, baseCommit, worktree, runFolder, context, previousFindings, saved, ct, delta, freshStart && delta is null, attemptTextHash is not null && attemptTextHash != textHash).ConfigureAwait(false);
            if (created.Failure is null)
            {
                FreshStart.Clear(runFolder);
            }
        }

        if (delta is not null && created.Retry is null)
        {
            // The run did not continue the kept branch (a failed run, or a conflict nobody resolved): without the gated
            // head under it there is no delta. A run that starts clean also loses the gated result.
            if (created.Failure is null)
            {
                Write($"{id}: the attempt could not start on the gated head, so it goes the full way");
                GatedRecord.Delete(runFolder);
            }

            delta = null;
        }

        if (created.Failure is not null)
        {
            return new ImplementResult(id, ImplementOutcome.Failed, created.Failure, branch, runFolder) { BaseRedReason = created.BaseRed ? created.Failure : null };
        }

        DeleteIfExists(Path.Combine(runFolder, "REJECTED.md"));
        DeleteIfExists(Path.Combine(runFolder, "PULL_REQUEST.md"));
        var retry = delta is null ? created.Retry : created.Retry! with { ApprovedHead = Short(delta.Record.GatedHead) };
        saved = created.Saved;
        // The count of cut-off gate runs is kept: the run that follows one must not get a second free stop (ADR 0052).
        var checkpoint = new RunCheckpoint(textHash) { Findings = retry?.Findings ?? previousFindings, Session = saved?.Session, SliceReview = saved?.SliceReview, GateCutOffs = saved?.GateCutOffs ?? 0 };
        if (retry is not null && !created.CheckFailed && !created.FromGreen && saved?.ImplementedHead is { } finished
            && await _git.GetCommitAsync($"{branch}-attempt-{retry.Attempt}", ct).ConfigureAwait(false) == finished)
        {
            // The change on the kept branch is the finished one: the implementer, and a finished review, are not run again.
            checkpoint = checkpoint with
            {
                Session = null,
                ImplementedHead = await _git.GetCommitAsync(branch, ct).ConfigureAwait(false),
                SelfReview = saved.SelfReview,
                ReviewRound = saved.ReviewRound,
                // A resolved conflict changed the code, so the reviewer reads it again.
                Review = created.Resolved ? null : saved.Review,
            };
            run.Resumed = checkpoint;
        }

        // ADR 0153: only a run that continues an unfinished one reads just the fix. A new attempt, and a delta attempt
        // (which may need the whole change, ADR 0056), start their review over.
        if (saved is null || delta is not null)
        {
            Autopilot.Core.Review.ReviewedHead.Delete(runFolder);
        }

        await checkpoint.SaveAsync(runFolder, ct).ConfigureAwait(false);
        await File.WriteAllTextAsync(Path.Combine(runFolder, AttemptTextFileName), textHash, ct).ConfigureAwait(false);
        run.Branch = branch;
        run.BaseCommit = baseCommit;
        run.Worktree = worktree;
        run.RunFolder = runFolder;
        run.Context = context;
        run.Retry = retry;
        run.Delta = delta;
        if (delta is not null)
        {
            Write($"{id}: delta attempt on the gated head {Short(delta.Record.GatedHead)}: {delta.Reason.Sentence}. The earlier approval stays, the reviewer reads only the new part");
        }

        var keepWorktree = false;
        try
        {
            foreach (var (step, definition) in steps.Skip(before.Count))
            {
                if (await step.RunAsync(run, definition, ct).ConfigureAwait(false) is { } result)
                {
                    // A rejected change was judged: the next attempt works on the findings. Without a review nothing
                    // judged it, so the finished steps stay finished.
                    if (result.Outcome == ImplementOutcome.Rejected && !run.ReviewerFailed)
                    {
                        RunCheckpoint.Delete(runFolder);
                    }

                    return result;
                }
            }

            return new ImplementResult(id, ImplementOutcome.Failed, "The pipeline ended without a result: it has no publish step.", branch, runFolder);
        }
        catch (OperationCanceledException)
        {
            // Stopped from outside (Ctrl+C, a cancelled job): what the agent had not committed is kept.
            keepWorktree = !await TrySaveUnfinishedAsync(id, worktree).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            keepWorktree = !await TrySaveUnfinishedAsync(id, worktree).ConfigureAwait(false);
            await WriteRejectedAsync(runFolder, item, branch, $"The run stopped with an error: {ex.Message}", [], null).ConfigureAwait(false);
            return new ImplementResult(id, ImplementOutcome.Failed, ex.Message, branch, runFolder);
        }
        finally
        {
            if (!keepWorktree)
            {
                await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
            }
        }
    }

    // Commits what the agent had not committed. False when that failed: then the worktree must stay, and the pool's
    // cleanup of leftovers tries again before it removes it.
    private async Task<bool> TrySaveUnfinishedAsync(string id, string worktree)
    {
        try
        {
            var (commit, error) = await _git.TrySaveUnfinishedWorkAsync(worktree, CommitMessages.Unfinished(_config.CommitStyle, id), CancellationToken.None,
                warning => Write($"{id}: {warning}")).ConfigureAwait(false);
            if (commit is not null)
            {
                Write($"{id}: the unfinished work was committed on the task branch");
            }

            // False keeps the folder.
            return error is null;
        }
        catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException)
        {
            Write($"{id}: the unfinished work could not be committed, the folder {worktree} is kept: {ex.Message}");
            return false;
        }
    }

    /// <summary>File in the run folder with the last commit of the task branch whose build and tests passed.</summary>
    public const string GreenCommitFileName = "green-commit.txt";

    // The last green commit: a slice that is done (its build and tests passed), or a head the gate built and tested on a clean
    // checkout. A new attempt after a failure starts from it, so a broken change that came after it is not carried on.
    private async Task SaveGreenCommitAsync(string runFolder, string commit, CancellationToken ct)
    {
        try
        {
            await File.WriteAllTextAsync(Path.Combine(runFolder, GreenCommitFileName), commit, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only an optimisation of the next attempt: without it that attempt starts from the kept branch.
        }
    }

    // A run that ran out of its time left work that is not finished but good: the next attempt continues from it, so it counts as
    // the commit to start from (an attempt that failed for another reason starts from the last green commit instead).
    internal async Task KeepTimedOutWorkAsync(string? error, string branch, string runFolder, CancellationToken ct)
    {
        if (Pool.AgentTimeout.IsTimeout(error))
        {
            await SaveGreenCommitAsync(runFolder, await _git.GetCommitAsync(branch, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        }
    }

    public const string AttemptTextFileName = "attempt-text.txt";

    private static string? ReadAttemptTextHash(string runFolder)
    {
        var path = Path.Combine(runFolder, AttemptTextFileName);
        return File.Exists(path) ? File.ReadAllText(path).Trim() is { Length: > 0 } hash ? hash : null : null;
    }

    private Task<bool> KeptAttemptExistsAsync(string branch, CancellationToken ct) => _git.BranchExistsAsync($"{branch}-attempt-1", ct);

    private static string? ReadGreenCommit(string runFolder)
    {
        var path = Path.Combine(runFolder, GreenCommitFileName);
        try
        {
            var text = File.Exists(path) ? File.ReadAllText(path).Trim() : null;
            return string.IsNullOrEmpty(text) ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>File in the run folder with the last head a check failed on (the gate, the green test, the check after a merge).</summary>
    public const string RedCommitFileName = "red-commit.txt";

    private async Task SaveRedCommitAsync(string runFolder, string commit, CancellationToken ct)
    {
        try
        {
            await File.WriteAllTextAsync(Path.Combine(runFolder, RedCommitFileName), commit, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without it the next attempt continues from the kept head.
        }
    }

    private static string? ReadRedCommit(string runFolder)
    {
        var path = Path.Combine(runFolder, RedCommitFileName);
        try
        {
            var text = File.Exists(path) ? File.ReadAllText(path).Trim() : null;
            return string.IsNullOrEmpty(text) ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The commit a continued attempt starts from. The last green commit only when a check failed on a commit after it
    /// (the red commit is a descendant of green and an ancestor of the kept head, or the head itself); else the kept head,
    /// which may hold a resolved merge of the base branch and saved unfinished work that no check has judged bad.
    /// </summary>
    private async Task<(string Start, bool FromGreen)> ChooseContinueStartAsync(string id, string kept, string runFolder, CancellationToken ct)
    {
        if (ReadGreenCommit(runFolder) is not { } green
            || await _git.TryGetCommitAsync(kept, ct).ConfigureAwait(false) is not { } keptHead
            || string.Equals(keptHead, green, StringComparison.OrdinalIgnoreCase)
            || !await _git.IsAncestorAsync(green, kept, ct).ConfigureAwait(false))
        {
            return (kept, false);
        }

        if (ReadRedCommit(runFolder) is { } red
            && !string.Equals(red, green, StringComparison.OrdinalIgnoreCase)
            && await _git.TryGetCommitAsync(red, ct).ConfigureAwait(false) is not null
            && await _git.IsAncestorAsync(green, red, ct).ConfigureAwait(false)
            && await _git.IsAncestorAsync(red, kept, ct).ConfigureAwait(false))
        {
            Write($"{id}: starting from the last green commit {Short(green)} of {kept}; a check failed on {Short(red)} after it, and the later commits stay on {kept}");
            return (green, true);
        }

        Write($"{id}: continuing from {kept} at {Short(keptHead)}: no check failed after the green commit {Short(green)}");
        return (kept, false);
    }

    private static string Short(string commit) => commit[..Math.Min(12, commit.Length)];

    /// <summary>
    /// The delta attempt this run is (ADR 0056), or null for the full flow. It needs all of: a gated record with a reason
    /// (a merge conflict noted by the pool, or a text that triage tied to the gated one), earlier review rounds that are
    /// all approvals, and a kept attempt branch that holds the gated head. A record that cannot be used is removed.
    /// </summary>
    private async Task<DeltaRun?> DeltaOfAsync(StepRun run, string branch, string runFolder, string textHash, CancellationToken ct)
    {
        if (await GatedRecord.LoadAsync(runFolder, ct).ConfigureAwait(false) is not { } record)
        {
            return null;
        }

        var reason = record.TextHash == textHash ? record.Reason
            : string.Equals(run.Triage?.SameScopeAs, record.TextHash, StringComparison.Ordinal) ? new DeltaReason(DeltaReason.TextEdit, [])
            : null;
        var attempt = 0;
        while (await _git.BranchExistsAsync($"{branch}-attempt-{attempt + 1}", ct).ConfigureAwait(false))
        {
            attempt++;
        }

        var keptHead = attempt > 0 ? await _git.TryGetCommitAsync($"{branch}-attempt-{attempt}", ct).ConfigureAwait(false) : null;
        if (reason is null || !record.AllApproved || keptHead is null
            || await _git.TryGetCommitAsync(record.GatedHead, ct).ConfigureAwait(false) is null
            || !await _git.IsAncestorAsync(record.GatedHead, keptHead, ct).ConfigureAwait(false))
        {
            if (reason is not null)
            {
                Write($"{run.Id}: the gated head {Short(record.GatedHead)} cannot carry a delta attempt (no kept branch holds it, or its review is not an approval), so the task goes the full way");
            }

            GatedRecord.Delete(runFolder);
            return null;
        }

        return new DeltaRun(record, reason, string.Equals(keptHead, record.GatedHead, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// What the review of a delta attempt reads (ADR 0056): the files that conflicted and changed since the gated head,
    /// and every file that differs both from the gated head and from the merged base (a file other tasks changed and this
    /// task never touched equals the base, and is left out). One of them on a risk path or a protected path, or a
    /// conflict resolved by keeping only this task's version: the whole change.
    /// </summary>
    private async Task<DeltaRead> DeltaScopeAsync(DeltaRun delta, string baseCommit, string head, CancellationToken ct)
    {
        static HashSet<string> Paths(IReadOnlyList<FileChange> changes) =>
            new(changes.SelectMany(c => c.OldPath is { Length: > 0 } old ? new[] { c.Path, old } : [c.Path]), StringComparer.Ordinal);

        var sinceGated = Paths(await _git.GetChangesAsync(delta.Record.GatedHead, head, ct).ConfigureAwait(false));
        var againstBase = Paths(await _git.GetChangesAsync(baseCommit, head, ct).ConfigureAwait(false));
        var files = sinceGated
            .Where(f => againstBase.Contains(f) || delta.ConflictFiles.Contains(f))
            .Order(StringComparer.Ordinal)
            .ToList();
        // A conflicting file that is as it was at the gated head, and differs from the base, was resolved by dropping
        // what the other tasks changed in it. The part since the gated head would not show that, so the whole change is read.
        if (delta.ConflictFiles.FirstOrDefault(f => !sinceGated.Contains(f) && againstBase.Contains(f)) is { } ours)
        {
            return new DeltaRead(true, files, $"the conflict in {ours} was resolved by keeping only this task's version");
        }

        var guarded = _config.RiskPaths.Concat(BlockedPaths()).ToList();
        return files.FirstOrDefault(f => Autopilot.Core.Paths.GlobMatcher.IsMatch(f, guarded)) is { } risky
            ? new DeltaRead(true, files, $"the new part touches {risky}, a risk path or a protected path")
            : new DeltaRead(false, files);
    }

    // The acceptance test statuses of a delta review: the earlier review's, with what the delta review itself gave on top.
    private static IReadOnlyList<AtResult>? MergeAcceptance(IReadOnlyList<AtResult>? earlier, IReadOnlyList<AtResult>? now)
    {
        if (earlier is not { Count: > 0 })
        {
            return now;
        }

        if (now is not { Count: > 0 })
        {
            return earlier;
        }

        var merged = earlier.Select(e => now.FirstOrDefault(n => string.Equals(n.AcceptanceTest, e.AcceptanceTest, StringComparison.Ordinal)) ?? e).ToList();
        merged.AddRange(now.Where(n => !earlier.Any(e => string.Equals(e.AcceptanceTest, n.AcceptanceTest, StringComparison.Ordinal))));
        return merged;
    }

    private async Task MarkImplementedAsync(string branch, string runFolder, SelfReview? selfReview, int reviewRound, CancellationToken ct)
    {
        var head = await _git.GetCommitAsync(branch, ct).ConfigureAwait(false);
        await RunCheckpoint.UpdateAsync(runFolder,
            c => c with { Session = null, ImplementedHead = head, SelfReview = selfReview, ReviewRound = reviewRound, Review = null }, ct).ConfigureAwait(false);
    }

    // Retry: what the prompt needs when the run continued a kept branch. Saved: the checkpoint of the unfinished run.
    // Resolved: an agent resolved a conflict with the base; CheckFailed: the build failed after that.
    // Failure: the agent could not run, so the run ends and the kept branch waits for the next one.
    private sealed record CreatedWorktree(
        PromptLibrary.RetryContinuation? Retry, RunCheckpoint? Saved, bool Resolved = false, bool CheckFailed = false, string? Failure = null, bool FromGreen = false, bool BaseRed = false);

    /// <summary>
    /// Creates the worktree and the attempt branch. A retry (pool.retry.continue, a kept attempt branch)
    /// starts from the latest kept branch merged with the base. When that merge conflicts, an implementer run resolves
    /// it, and a build checks the result; what then fails goes to the next implementer round as a finding. Only
    /// a conflict that stays unresolved falls back to a clean start, which drops the checkpoint and keeps the kept branch.
    /// </summary>
    private async Task<CreatedWorktree> CreateWorktreeAsync(
        StepRun run, string branch, string baseCommit, string worktree, string runFolder, ProjectContext context,
        IReadOnlyList<string> findings, RunCheckpoint? saved, CancellationToken ct, DeltaRun? delta = null, bool freshStart = false, bool textChanged = false)
    {
        var id = run.Id;
        if (saved is { RedTestUnfinished: true })
        {
            // Half-written red tests must not pass for the red tests: the red-test step runs again on a clean start.
            saved = null;
        }
        else if (freshStart)
        {
            // ADR 0086: the task was rewritten with a fresh budget. The kept attempt branches belong to the old text; they stay
            // unchanged as a reference and the new attempt starts from the base branch.
            saved = null;
            DeleteIfExists(Path.Combine(runFolder, GreenCommitFileName));
            var latest = 0;
            while (await _git.BranchExistsAsync($"{branch}-attempt-{latest + 1}", ct).ConfigureAwait(false))
            {
                latest++;
            }

            Write(latest > 0
                ? $"{id}: the task was rewritten as a simpler one with a fresh budget: the attempt starts from {_config.BaseBranch}, not from {branch}-attempt-{latest}; the attempt branches of the old text stay unchanged as a reference"
                : $"{id}: the task was rewritten as a simpler one with a fresh budget: the attempt starts from {_config.BaseBranch}");
        }
        else if ((_config.Pool.Retry.Continue || delta is not null) && !(textChanged && delta is null && await KeptAttemptExistsAsync(branch, ct).ConfigureAwait(false)))
        {
            // A delta attempt always continues the kept branch: the gated head is on it (ADR 0056).
            var attempt = 0;
            while (await _git.BranchExistsAsync($"{branch}-attempt-{attempt + 1}", ct).ConfigureAwait(false))
            {
                attempt++;
            }

            if (attempt > 0)
            {
                var kept = $"{branch}-attempt-{attempt}";
                // The new attempt starts from the last green commit of the kept branch (not from its broken head, and not from base).
                var (start, fromGreen) = await ChooseContinueStartAsync(id, kept, runFolder, ct).ConfigureAwait(false);

                // ADR 0086: a kept branch that changed files outside the task's paths is not merged with the base: it is rebuilt.
                if (delta is null
                    && await RebuildWithoutOutsideFilesAsync(run, branch, kept, start, attempt, baseCommit, worktree, runFolder, findings, ct).ConfigureAwait(false) is { } rebuilt)
                {
                    return rebuilt;
                }

                await _git.AddWorktreeAsync(worktree, branch, start, ct).ConfigureAwait(false);
                var message = $"Merge {_config.BaseBranch} into {branch}";
                var (head, conflicts) = await _git.StartMergeAsync(worktree, baseCommit, message, ct).ConfigureAwait(false);
                var resolved = false;
                if (head is null && conflicts.Count > 0)
                {
                    delta?.ConflictFiles.UnionWith(conflicts);
                    var resolve = await ResolveConflictsAsync(run.Item, run.Triage, worktree, conflicts, context, ct, delta?.Record.GatedHead).ConfigureAwait(false);
                    if (!resolve.Succeeded && Evals.InfrastructureErrors.ClassifyRun(resolve) is not null)
                    {
                        // The agent could not run, which says nothing about the conflict. The branch holds nothing new.
                        await _git.AbortMergeAsync(worktree, ct).ConfigureAwait(false);
                        await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
                        await _git.DeleteBranchAsync(branch, ct).ConfigureAwait(false);
                        return new CreatedWorktree(null, saved, Failure: $"The implementer run failed: {resolve.Error}");
                    }

                    if (resolve.Succeeded && !HasConflictMarkers(worktree, conflicts))
                    {
                        await _git.CommitAllOrEmptyAsync(worktree, message, ct, dropRunOutput: true).ConfigureAwait(false);
                        resolved = await _git.IsAncestorAsync(baseCommit, branch, ct).ConfigureAwait(false);
                    }
                }

                if (head is not null || resolved)
                {
                    Write($"{id}: continued from attempt {attempt} ({kept}), merged with {_config.BaseBranch}");
                    await RepairAdrNumbersAsync(id, worktree, start, baseCommit, ct).ConfigureAwait(false);
                    // Setup runs on the merged tree, so the cache key and the installed packages match what the agent works on.
                    if (await RunWorktreeSetupAsync(id, worktree, runFolder, ct).ConfigureAwait(false) is { } setupFailure)
                    {
                        await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
                        await _git.DeleteBranchAsync(branch, ct).ConfigureAwait(false);
                        return new CreatedWorktree(null, saved, Failure: setupFailure);
                    }

                    var failed = resolved ? await CheckAfterMergeAsync(id, worktree, runFolder, ct).ConfigureAwait(false) : null;
                    if (failed is not null)
                    {
                        await SaveRedCommitAsync(runFolder, await _git.GetCommitAsync(branch, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                    }
                    IReadOnlyList<string> open = failed is null ? findings : [.. findings, failed];
                    return new CreatedWorktree(new PromptLibrary.RetryContinuation(attempt, open, Interrupted: saved is not null), saved, resolved, failed is not null, FromGreen: fromGreen);
                }

                await _git.AbortMergeAsync(worktree, ct).ConfigureAwait(false);
                Write($"{id}: could not continue from attempt {attempt} ({kept}): merging {_config.BaseBranch} conflicts and the conflicts were not resolved. Starting clean instead; {kept} keeps the earlier work.");
                await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
                await _git.DeleteBranchAsync(branch, ct).ConfigureAwait(false);
                saved = null;
            }
        }

        if (textChanged && delta is null && _config.Pool.Retry.Continue && await KeptAttemptExistsAsync(branch, ct).ConfigureAwait(false))
        {
            // The kept work was made for another text: it can hold what the new text rules out (ADR 0060).
            var number = 0;
            while (await _git.BranchExistsAsync($"{branch}-attempt-{number + 1}", ct).ConfigureAwait(false))
            {
                number++;
            }

            Write($"{id}: the task text changed since attempt {number}; starting clean from {_config.BaseBranch}; {branch}-attempt-{number} keeps the earlier work.");
            saved = null;
        }

        // Without a kept branch the unfinished run had committed nothing; its conversation can still be resumed.
        Write($"{id}: creating worktree on {branch} from {_config.BaseBranch}");
        await _git.AddWorktreeAsync(worktree, branch, baseCommit, ct).ConfigureAwait(false);
        if (await RunWorktreeSetupAsync(id, worktree, runFolder, ct).ConfigureAwait(false) is { } failure)
        {
            await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
            await _git.DeleteBranchAsync(branch, ct).ConfigureAwait(false);
            return new CreatedWorktree(null, saved, Failure: failure);
        }

        return new CreatedWorktree(null, saved);
    }

    // The paths the task may change: the Paths a person declared in the text, else what triage expects. Empty when neither is known.
    private static IReadOnlyList<string> AllowedPaths(StepRun run)
    {
        var declared = Pool.PoolTaskHints.PathsFrom(run.Item.Body);
        return declared.Count > 0 ? declared : run.Triage?.WritePaths ?? [];
    }

    /// <summary>
    /// ADR 0086. When the kept branch's diff against its merge base with the base touches files outside the task's paths,
    /// the base is not merged into it (the old code of the 13-file attempt kept conflicting, task 685). The branch is
    /// rebuilt: a worktree from the base commit with only the changes to allowed files taken over from the kept branch.
    /// Null when nothing is outside the paths, the paths are unknown, or the rebuild could not be done (the normal merge then runs).
    /// </summary>
    private async Task<CreatedWorktree?> RebuildWithoutOutsideFilesAsync(
        StepRun run, string branch, string kept, string start, int attempt, string baseCommit, string worktree, string runFolder,
        IReadOnlyList<string> findings, CancellationToken ct)
    {
        var id = run.Id;
        var allowed = AllowedPaths(run);
        if (allowed.Count == 0 || await _git.MergeBaseAsync(start, baseCommit, ct).ConfigureAwait(false) is not { } mergeBase)
        {
            return null;
        }

        var changes = await _git.GetChangesAsync(mergeBase, start, ct).ConfigureAwait(false);
        // The mockup the Spec step committed for this task is the harness's own file and is always kept (task 856). It is
        // compared as an exact path, never as a glob, so another task's mockup is still dropped.
        var ownMockup = Spec.SpecSection.MockupPath(id);
        bool Allowed(string path) =>
            Autopilot.Core.Paths.GlobMatcher.IsMatch(path, allowed)
            || string.Equals(Autopilot.Core.Paths.GlobMatcher.Normalize(path), ownMockup, StringComparison.OrdinalIgnoreCase);
        var dropped = changes
            .SelectMany(c => c.OldPath is { Length: > 0 } old ? new[] { c.Path, old } : [c.Path])
            .Where(p => !Allowed(p)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (dropped.Count == 0)
        {
            return null;
        }

        try
        {
            await _git.AddWorktreeAsync(worktree, branch, baseCommit, ct).ConfigureAwait(false);
            foreach (var change in changes.Where(c => Allowed(c.Path)))
            {
                var args = change.Kind == Gate.FileChangeKind.Deleted
                    ? new[] { "rm", "-q", "--ignore-unmatch", "--", change.Path }
                    : ["checkout", start, "--", change.Path];
                if (!(await GitClient.RunAsync(worktree, args, ct).ConfigureAwait(false)).Succeeded)
                {
                    throw new GitException($"git {args[0]} of {change.Path} failed while rebuilding {branch}");
                }

                if (change.Kind == Gate.FileChangeKind.Renamed && change.OldPath is { Length: > 0 } old && Allowed(old))
                {
                    await GitClient.RunAsync(worktree, ["rm", "-q", "--ignore-unmatch", "--", old], ct).ConfigureAwait(false);
                }
            }

            await _git.CommitAllOrEmptyAsync(worktree, $"Rebuild {branch} from {_config.BaseBranch}: only the changes to the task's paths of {kept}", ct, dropRunOutput: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is GitException or IOException)
        {
            Write($"{id}: the rebuild of {branch} without the files outside the task's paths failed ({ex.Message}); the base is merged as usual");
            await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
            await _git.DeleteBranchAsync(branch, ct).ConfigureAwait(false);
            return null;
        }

        var list = string.Join(", ", dropped);
        Write($"{id}: {kept} changed files outside the task's paths, so {_config.BaseBranch} is not merged into it: {branch} is rebuilt from {_config.BaseBranch} with only the changes to allowed files. Dropped: {list}. {kept} keeps the earlier work unchanged");
        if (await RunWorktreeSetupAsync(id, worktree, runFolder, ct).ConfigureAwait(false) is { } setupFailure)
        {
            await RemoveWorktreeIfPresentAsync(worktree).ConfigureAwait(false);
            await _git.DeleteBranchAsync(branch, ct).ConfigureAwait(false);
            return new CreatedWorktree(null, null, Failure: setupFailure);
        }

        IReadOnlyList<string> open = [.. findings, $"The earlier attempt changed files outside this task's paths; they were dropped and only the changes to allowed files were kept: {list}. Do not change those files."];
        return new CreatedWorktree(new PromptLibrary.RetryContinuation(attempt, open), null);
    }

    /// <summary>File in the run folder with the output of <c>commands.setup</c> run in the worktree.</summary>
    public const string SetupOutputFileName = "setup.txt";

    /// <summary>Longest time <c>commands.setup</c> may take in the worktree, as in the gate.</summary>
    public static readonly TimeSpan SetupTimeout = TimeSpan.FromMinutes(30);

    // commands.setup in the new worktree, before any agent turn, with the lockfile-keyed cache of the gate.
    // Null when it passed, was skipped or is not configured; else the failure message (an infrastructure error).
    private async Task<string?> RunWorktreeSetupAsync(string id, string worktree, string runFolder, CancellationToken ct)
    {
        var command = _config.Commands?.Setup;
        if (string.IsNullOrWhiteSpace(command))
        {
            return null;
        }

        Write($"{id}: setup: {command.Trim()}");
        var step = AgentRunRecorder?.Begin(id, Runs.AgentRunRoles.Setup);
        SetupOutcome outcome;
        try
        {
            outcome = await SetupStep.RunAsync(command, worktree, ProjectPaths.SetupCacheFolder(_projectRoot, options.DataFolder),
                SetupTimeout, GateFactsCollector.CommandEnvironment, _config.PassEnvironment, ct, options.RunSetup).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            step?.Stop();
            throw;
        }
        catch (Exception ex)
        {
            Write($"{id}: setup failed: {ex.Message}");
            step?.End(false, $"setup could not be run: {ex.Message}");
            return $"{Evals.InfrastructureErrors.SetupFailedMarker}: the command \"{command.Trim()}\" could not be run ({ex.Message}), so no agent was run.";
        }

        if (outcome.Skipped)
        {
            Write($"{id}: setup skipped (cache hit, key {outcome.Key})");
            step?.Skip($"cache hit (key {outcome.Key})");
            return null;
        }

        var output = outcome.Result is { } r ? $"{r.StandardOutput}\n{r.StandardError}".Trim() : string.Empty;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(runFolder, SetupOutputFileName), output, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The output file is only a record.
        }

        if (outcome.Ok)
        {
            Write($"{id}: setup ran (output in {SetupOutputFileName})");
            step?.End(true, null);
            return null;
        }

        Write($"{id}: setup failed (output in {SetupOutputFileName})");
        step?.End(false, $"setup {(outcome.Result?.TimedOut == true ? "timed out" : "did not succeed")}; output in {Path.Combine(runFolder, SetupOutputFileName)}");
        var tail = output.Length > 2000 ? output[^2000..] : output;
        return $"{Evals.InfrastructureErrors.SetupFailedMarker}: the command \"{command.Trim()}\" {(outcome.Result?.TimedOut == true ? "timed out" : "did not succeed")}, so no agent was run.\n{tail}".Trim();
    }

    /// <summary>One implementer run that resolves, in place, the conflicts of a merge of the base branch.</summary>
    private Task<AgentRunResult> ResolveConflictsAsync(
        WorkItem item, TriageResult triage, string worktree, IReadOnlyList<string> conflicts, ProjectContext context, CancellationToken ct, string? approvedHead = null)
    {
        Write($"{item.Id}: the merge conflicts in {(conflicts.Count > 0 ? string.Join(", ", conflicts) : "unknown files")}; the implementer resolves them");
        var writable = _config.WritablePaths;
        return RunAgentAsync(item.Id, AgentRole.Implementer, worktree,
            PromptLibrary.ImplementerPrompt(item, triage, writable, _config.Commands, blockedPaths: BlockedPaths(), context: context,
                conflicts: new PromptLibrary.MergeConflicts(_config.BaseBranch, conflicts) { ApprovedHead = approvedHead is null ? null : Short(approvedHead) }), writable, ct, Runs.AgentRunRoles.Conflicts, images: item.Images);
    }

    // The build after a resolved conflict. Null when it passes, else the finding for the next implementer round: the work
    // may have been unfinished before the merge, so a red result is no reason to throw it away. The tests are left to the
    // gate, which runs them on this tree anyway and sends a failure back to the implementer (ADR 0069).
    private async Task<string?> CheckAfterMergeAsync(string id, string worktree, string runFolder, CancellationToken ct)
    {
        if (_config.Commands?.Build?.Trim() is not { Length: > 0 } command)
        {
            return null;
        }

        Write($"{id}: after the merge: build ({command})");
        var result = await RunCommandAsync(command, worktree, ct).ConfigureAwait(false);
        if (result.Succeeded)
        {
            return null;
        }

        var file = Path.Combine(runFolder, "merge-build.txt");
        await File.WriteAllTextAsync(file, result.Output, ct).ConfigureAwait(false);
        var finding = $"After a merge conflict with {_config.BaseBranch} was resolved, the build command failed. Fix it (output in {file}).";
        Write($"{id}: {finding}");
        return finding;
    }

    // The bullet lines under "## Findings" and "## Reviewer findings" of a rejected run's REJECTED.md.
    private static List<string> ReadPreviousFindings(string rejectedFile)
    {
        var found = new List<string>();
        if (!File.Exists(rejectedFile))
        {
            return found;
        }

        var inFindings = false;
        foreach (var line in File.ReadAllLines(rejectedFile))
        {
            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                inFindings = line is "## Findings" or "## Reviewer findings";
            }
            else if (inFindings && line.StartsWith("- ", StringComparison.Ordinal))
            {
                found.Add(line[2..]);
            }
        }

        return found;
    }

    public async Task<RunSummary> RunAsync(int? limit, CancellationToken ct)
    {
        var triage = await TriageAsync(null, ct).ConfigureAwait(false);
        var implemented = new List<ImplementResult>();
        var skipped = new List<string>();
        foreach (var entry in triage.Where(t => t.Triage?.Label == TriageLabel.AgentReady))
        {
            if (limit is { } max && implemented.Count >= max)
            {
                skipped.Add($"{entry.WorkItemId}: not started, the limit of {max} was reached.");
                continue;
            }

            var branch = await NamingTemplates.ExistingTaskBranchAsync(_config, entry.WorkItemId, _git.BranchExistsAsync, ct).ConfigureAwait(false);
            if (await _git.BranchExistsAsync(branch, ct).ConfigureAwait(false))
            {
                skipped.Add($"{entry.WorkItemId}: branch {branch} already exists from an earlier run.");
                continue;
            }

            implemented.Add(await ImplementAsync(entry.WorkItemId, ct).ConfigureAwait(false));
        }

        return new RunSummary(triage, implemented, skipped);
    }

    // The images of a tracker item, saved in the run folder of the task whose agents open them.
    // It also marks a UI task (the Spec rule), so the implementer is asked for proof of the change (ADR 0159).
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
        foreach (var id in Pool.PoolTaskHints.DependenciesFrom(item.Labels).Distinct(StringComparer.Ordinal))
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
        var answered = EarlierAnswers.Answered(ReadEarlierQuestions(item.Id));
        // ADR 0056: a change for an earlier text of this item passed the gate. Triage is shown that text and says whether
        // this one asks for the same scope; only then the next attempt is a delta attempt on the gated head.
        var gated = await GatedRecord.LoadAsync(ProjectPaths.RunFolder(_projectRoot, item.Id, options.DataFolder), ct).ConfigureAwait(false);
        if (gated is not null && gated.TextHash == TriageStore.TextHash(item))
        {
            gated = null;
        }

        var prompt = PromptLibrary.TriagePrompt(item, _config.RiskPaths, BlockedPaths(), context, dependencies, answered, _config.Gate, branchWork,
            gated is null ? null : new PromptLibrary.GatedText(gated.Title, gated.Body), ReadLocalAnswers(item.Id));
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
        }

        if (!parsed || triage is null)
        {
            return new TriageItemResult(item.Id, item.Title, null, $"Could not read the triage answer: {error}");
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
        };
        if (gated is not null)
        {
            Write($"{item.Id}: triage says the edited text has {(sameScope ? "the same scope as the text that passed the gate: a delta attempt" : "another scope than the text that passed the gate: the full flow")}");
        }

        await _triageStore.SaveAsync(item, triage, ct).ConfigureAwait(false);
        await options.WorkItems.RecordTriageAsync(item.Id, triage, ct).ConfigureAwait(false);
        await _triageStore.SaveBaseCommitAsync(item.Id, baseCommit, ct).ConfigureAwait(false);
        return new TriageItemResult(item.Id, item.Title, triage, null);
    }

    /// <summary>The paths the tool policy blocks for every run: the always-protected ones and the project's context files.</summary>
    internal IReadOnlyList<string> BlockedPaths() => MergeGate.ProtectedPaths.Concat(ContextPaths.ProtectedPatterns(_config.Context)).ToList();

    private sealed record SlicedRun(ImplementResult? Failure, SelfReview? SelfReview, int NextReviewRound);

    /// <summary>The commit line that marks a slice as done (built and tested) on the task branch.</summary>
    public static string SliceMarker(string id, int number, int count) => $"Autopilot-Slice: {id} {number}/{count}";

    /// <summary>
    /// The first slice that is not done yet. Only a retry that continued from a kept attempt branch can have done
    /// slices: those whose marker commit is on the branch, counted from slice 1 without a gap.
    /// </summary>
    private async Task<int> FirstOpenSliceAsync(string id, string branch, int count, PromptLibrary.RetryContinuation? retry, bool replanned, CancellationToken ct)
    {
        var number = 1;
        // A re-planned plan has another number of slices than the one the first slices were marked with.
        while (retry is not null && number <= count
            && await _git.HasCommitMessageAsync(branch, "^" + (replanned ? Regex.Escape(SliceMarker(id, number, 0))[..^1] + @"\d+" : Regex.Escape(SliceMarker(id, number, count))) + "$", ct).ConfigureAwait(false))
        {
            number++;
        }

        return number;
    }

    /// <summary>
    /// Works a slice plan in order from <paramref name="first"/>: for each slice one implementer round, the build and
    /// the tests in the worktree, and one commit that marks the slice done. A slice that fails stops the run; the done
    /// slices stay committed, so the retry starts at the failed one. With <c>reviewEachSlice</c> every slice but the
    /// last gets a review (and one fix round, kept only when the build and tests still pass); the last slice is
    /// reviewed with the whole change by the caller.
    /// </summary>
    private async Task<SlicedRun> ImplementSlicesAsync(
        WorkItem item, TriageResult triage, IReadOnlyList<TriageSlice> initialPlan, int first, string branch, string baseCommit, string worktree,
        string runFolder, ProjectContext context, PromptLibrary.RetryContinuation? retry, CancellationToken ct)
    {
        var id = item.Id;
        var writable = _config.WritablePaths;
        // A slice that is too big may be split by the implementer (a re-plan): the plan then changes while it is worked.
        var plan = initialPlan;
        var replans = 0;
        string? replanReason = null;
        SelfReview? selfReview = null;
        if (first > 1)
        {
            Write($"{id}: slices 1 to {first - 1} of {plan.Count} are already committed, starting at slice {first}");
        }

        // The review of an earlier slice that a stopped run left open. Without an answer the reviewer reads that slice
        // again now; findings it had given go to the next slice, which must fix them.
        var pending = (await RunCheckpoint.LoadAsync(runFolder, ct).ConfigureAwait(false))?.SliceReview;
        if (pending is { Findings: null } && triage.ReviewEachSlice && pending.Slice == first - 1)
        {
            var again = await ReviewSliceAsync(item, triage, new PromptLibrary.SliceStep(pending.Slice, plan), baseCommit, branch, worktree, runFolder, context, ct).ConfigureAwait(false);
            if (again.Failure is not null)
            {
                return new SlicedRun(again.Failure, null, 0);
            }

            selfReview = again.SelfReview ?? selfReview;
            pending = (await RunCheckpoint.LoadAsync(runFolder, ct).ConfigureAwait(false))?.SliceReview;
        }

        var carried = pending is not null && pending.Slice < first ? pending.Findings : null;
        for (var number = first; number <= plan.Count; number++)
        {
            var step = new PromptLibrary.SliceStep(number, plan) { ReplanReason = replanReason };
            replanReason = null;
            ReportStage(id, Pool.PoolStages.Slice(step.Label));
            Write($"{id}: implementer, {step.Label}");
            var run = await RunAgentAsync(id, AgentRole.Implementer, worktree,
                PromptLibrary.ImplementerPrompt(item, triage, writable, _config.Commands, carried, context, number == first ? retry : null, slice: step, blockedPaths: BlockedPaths()),
                writable, ct, round: number, session: $"slice {number}/{plan.Count}", images: item.Images, slice: number).ConfigureAwait(false);
            if (!run.Succeeded)
            {
                await _git.CommitAllAsync(worktree, SliceCommitMessage(item, step, done: false), ct, dropRunOutput: true).ConfigureAwait(false);
                await KeepTimedOutWorkAsync(run.Error, branch, runFolder, ct).ConfigureAwait(false);
                return new SlicedRun(await RejectSliceAsync(item, branch, runFolder, step, ImplementOutcome.Failed, $"the implementer run failed: {run.Error}", carried, run.Kind).ConfigureAwait(false), null, 0);
            }

            if (OutputParser.TryParseSelfReview(run, out var sliceReview, out _))
            {
                selfReview = sliceReview;
            }

            // What the implementer says when it changes nothing: its claim that the goal is met, else its own summary. Advice only.
            var claim = OutputParser.TryParseAlreadyDone(run, out var alreadyDone) ? alreadyDone : null;
            var noChangeReason = NoChangeReason(claim, sliceReview);

            // The slice is too big: instead of failing it, the implementer split it. The plan is replaced from this slice on, the
            // work of this round stays in the worktree for the smaller slice, and the round runs again. Logged on the task.
            if (replans < ReplannedSlices.MaxReplans && OutputParser.TryParseReplan(run, out var replan))
            {
                var (newPlan, problem) = ReplannedSlices.Apply(plan, number, replan);
                if (newPlan is null)
                {
                    Write($"{id}: {step.Label}: the re-plan was refused ({problem}); the slice goes on as it is");
                }
                else
                {
                    replans++;
                    var detail = string.Join("\n", newPlan.Select((s, i) => $"{i + 1}. {s.Title}"));
                    var summary = $"Slice plan re-planned at slice {number}: {step.Label} was too big ({(replan.Reason.Length > 0 ? replan.Reason : "no reason given")}). The plan now has {newPlan.Count} slices.";
                    Write($"{id}: {summary}");
                    await new ReplannedSlices(TriageStore.TextHash(item), newPlan).SaveAsync(runFolder, ct).ConfigureAwait(false);
                    await LogOnTaskAsync(id, summary, detail, ct).ConfigureAwait(false);
                    plan = newPlan;
                    replanReason = replan.Reason.Length > 0 ? replan.Reason : "too big for one round";
                    number--;
                    continue;
                }
            }

            var notes = new List<string>();
            var checks = await RunSliceChecksAsync(id, step, worktree, runFolder, baseCommit, ct, notes).ConfigureAwait(false);
            if (checks is not null)
            {
                // The build or the tests failed although the agent reported the slice done: it gets the failing output and
                // one more round in this slice. The round is an ordinary implementer run, so the role's own limits apply to it.
                Write($"{id}: {step.Label}: {checks.Summary}; the implementer gets the output and one more round");
                var again = await RunAgentAsync(id, AgentRole.Implementer, worktree,
                    PromptLibrary.ImplementerPrompt(item, triage, writable, _config.Commands, carried, context, slice: step, blockedPaths: BlockedPaths(),
                        checkFailure: new PromptLibrary.CheckFailure(checks.Name, TailOf(checks.Output))),
                    writable, ct, round: number, images: item.Images, slice: number).ConfigureAwait(false);
                if (!again.Succeeded)
                {
                    await _git.CommitAllAsync(worktree, SliceCommitMessage(item, step, done: false), ct, dropRunOutput: true).ConfigureAwait(false);
                    return new SlicedRun(await RejectSliceAsync(item, branch, runFolder, step, ImplementOutcome.Failed, $"the implementer run failed: {again.Error}", carried, again.Kind).ConfigureAwait(false), null, 0);
                }

                if (OutputParser.TryParseSelfReview(again, out var fixedReview, out _))
                {
                    selfReview = fixedReview;
                }

                checks = await RunSliceChecksAsync(id, step, worktree, runFolder, baseCommit, ct, notes).ConfigureAwait(false);
                if (checks is not null)
                {
                    await _git.CommitAllAsync(worktree, SliceCommitMessage(item, step, done: false), ct, dropRunOutput: true).ConfigureAwait(false);
                    await SaveRedCommitAsync(runFolder, await _git.GetCommitAsync(branch, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
                    return new SlicedRun(await RejectSliceAsync(item, branch, runFolder, step, ImplementOutcome.Rejected, checks.Summary + " (also after one more round)" + (claim is null ? string.Empty : $"; the implementer had said the slice was already done: {noChangeReason}"), carried).ConfigureAwait(false), null, 0);
                }
            }

            var commit = await _git.CommitAllAsync(worktree, SliceCommitMessage(item, step, done: true), ct, dropRunOutput: true).ConfigureAwait(false);
            await DiffScopes.RecordAsync(runFolder, DiffScopes.Implement, commit, ct).ConfigureAwait(false);
            if (commit is null)
            {
                // Work an earlier attempt left on the branch (a "not finished" commit of this slice) counts when the build and tests above pass (D-069).
                var onBranch = (number == first && retry is not null)
                    || await _git.HasCommitMessageAsync(branch, "^" + Regex.Escape(NamingTemplates.OneLine(step.Label)) + @" \(not finished", ct).ConfigureAwait(false);
                if (!onBranch)
                {
                    // Nothing left to do is not a failure when the implementer says so with evidence that code re-checks, and the
                    // build and tests above passed. Anything else is today's failure, now with the implementer's reason (D-079).
                    var problem = claim is null ? "no claim" : VerifyEvidence(worktree, claim.Evidence);
                    if (claim is null || problem is not null)
                    {
                        var what = claim is null
                            ? "the implementer made no changes"
                            : $"the implementer made no changes and said the slice was already done, but its evidence did not check out ({problem})";
                        return new SlicedRun(await RejectSliceAsync(item, branch, runFolder, step, ImplementOutcome.Rejected, what + (noChangeReason is null ? string.Empty : $"; its reason: {noChangeReason}"), carried).ConfigureAwait(false), null, 0);
                    }

                    await _git.CommitAllOrEmptyAsync(worktree, SliceCommitMessage(item, step, done: true, claim), ct, dropRunOutput: true).ConfigureAwait(false);
                    var found = string.Join(", ", claim.Evidence.Take(MaxEvidenceShown).Select(e => $"{e.File}:{e.Line}"));
                    Write($"{id}: {step.Label} was already done by an earlier slice: no changes ({claim.Reason}; {found})");
                    await LogOnTaskAsync(id, $"Slice {number} of {plan.Count} done without changes: already done by an earlier slice.", $"{claim.Reason}\n{found}", ct).ConfigureAwait(false);
                }
                else
                {
                    // The kept branch already held the whole slice: the marker still has to be on the branch, or the next run does the slice again.
                    await _git.CommitAllOrEmptyAsync(worktree, SliceCommitMessage(item, step, done: true), ct, dropRunOutput: true).ConfigureAwait(false);
                }
            }

            // With no test over a changed project the line does not claim tests (ADR 0108); the slice still passes.
            Write(notes.Count > 0
                ? $"{id}: {step.Label} committed, build passes; {string.Join("; ", notes)}"
                : $"{id}: {step.Label} committed, build and tests pass");
            await SaveGreenCommitAsync(runFolder, await _git.GetCommitAsync(branch, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
            // What was carried into this slice is part of it now. Its own review is open until it is worked off.
            carried = null;
            var reviewed = triage.ReviewEachSlice && number < plan.Count;
            await SaveSliceReviewAsync(runFolder, reviewed ? new PendingSliceReview(number) : null, ct).ConfigureAwait(false);
            if (reviewed)
            {
                var done = await ReviewSliceAsync(item, triage, step, baseCommit, branch, worktree, runFolder, context, ct).ConfigureAwait(false);
                if (done.Failure is not null)
                {
                    return new SlicedRun(done.Failure, null, 0);
                }

                selfReview = done.SelfReview ?? selfReview;
            }
        }

        return new SlicedRun(null, selfReview, triage.ReviewEachSlice ? plan.Count : 1);
    }

    private const int MaxEvidenceShown = 5;
    private const int MaxReasonChars = 400;

    /// <summary>Why the implementer changed nothing, for the park reason: its claim, else its summary and doubts. Null when it said nothing.</summary>
    internal static string? NoChangeReason(SliceAlreadyDone? claim, SelfReview? review)
    {
        var text = claim is not null
            ? claim.Reason
            : review is null ? string.Empty : string.Join(" ", new[] { review.Summary }.Concat(review.Doubts));
        text = Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length == 0 ? null : text.Length <= MaxReasonChars ? text : text[..MaxReasonChars] + "...";
    }

    /// <summary>
    /// Re-checks the evidence of an "already done" claim against the worktree: every file exists inside it (and is not in .git)
    /// and has the named line. Null when all of it checks out, else what did not.
    /// </summary>
    internal static string? VerifyEvidence(string worktree, IReadOnlyList<AlreadyDoneEvidence> evidence)
    {
        var root = Path.GetFullPath(worktree).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        foreach (var e in evidence)
        {
            var full = Path.GetFullPath(Path.Combine(root, e.File));
            var relative = full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full[root.Length..] : null;
            if (relative is null || relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0] == ".git")
            {
                return $"{e.File} is not a file of the repository";
            }

            if (!File.Exists(full))
            {
                return $"{e.File} does not exist";
            }

            if (File.ReadLines(full).Skip(e.Line - 1).FirstOrDefault() is null)
            {
                return $"{e.File} has no line {e.Line}";
            }
        }

        return null;
    }

    // A failing write of the task's history never stops a run.
    private async Task LogOnTaskAsync(string id, string summary, string? detail, CancellationToken ct)
    {
        try
        {
            if (options.LogOnTask is { } log)
            {
                await log(id, summary, detail, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Write($"{id}: the history of the task could not be written: {ex.Message}");
        }
    }

    private static Task SaveSliceReviewAsync(string runFolder, PendingSliceReview? pending, CancellationToken ct) =>
        RunCheckpoint.UpdateAsync(runFolder, c => c with { SliceReview = pending }, ct);

    // SelfReview: of a kept fix round. Failure: the agent could not run, so the run ends with the review still open.
    private sealed record SliceReviewDone(SelfReview? SelfReview = null, ImplementResult? Failure = null);

    // The review of one slice (not the last) and, when it asks for changes, one fix round that is kept only when the
    // build and the tests still pass.
    private async Task<SliceReviewDone> ReviewSliceAsync(
        WorkItem item, TriageResult triage, PromptLibrary.SliceStep step, string baseCommit, string branch, string worktree, string runFolder, ProjectContext context, CancellationToken ct)
    {
        var id = item.Id;
        var review = await ReviewAsync(item, triage, baseCommit, branch, worktree, context, step.Number, ct).ConfigureAwait(false);
        if (review is not { Verdict: ReviewVerdict.RequestChanges })
        {
            // Without an answer the review stays open until the next slice is committed.
            if (review is not null)
            {
                await SaveSliceReviewAsync(runFolder, null, ct).ConfigureAwait(false);
            }

            return new SliceReviewDone();
        }

        await SaveSliceReviewAsync(runFolder, new PendingSliceReview(step.Number, review.Findings), ct).ConfigureAwait(false);
        Write($"{id}: reviewer asked for changes to {step.Label}");
        var head = await _git.GetCommitAsync(branch, ct).ConfigureAwait(false);
        var writable = _config.WritablePaths;
        var fix = await RunAgentAsync(id, AgentRole.Implementer, worktree,
            PromptLibrary.ImplementerPrompt(item, triage, writable, _config.Commands, review.Findings, context, slice: step, blockedPaths: BlockedPaths()), writable, ct, round: step.Number, images: item.Images, slice: step.Number).ConfigureAwait(false);
        if (!fix.Succeeded && Evals.InfrastructureErrors.ClassifyRun(fix) is not null)
        {
            await TrySaveUnfinishedAsync(id, worktree).ConfigureAwait(false);
            return new SliceReviewDone(Failure: await RejectAsync(item, branch, runFolder, ImplementOutcome.Failed, $"The implementer run failed: {fix.Error}", fix.Kind).ConfigureAwait(false));
        }

        if (fix.Succeeded && await RunSliceChecksAsync(id, step, worktree, runFolder, baseCommit, ct).ConfigureAwait(false) is null)
        {
            var sliceFix = await _git.CommitAllAsync(worktree, NamingTemplates.Commit(_config, item, 2), ct, dropRunOutput: true).ConfigureAwait(false);
            await DiffScopes.RecordAsync(runFolder, DiffScopes.SelfReview, sliceFix, ct).ConfigureAwait(false);
            await SaveSliceReviewAsync(runFolder, null, ct).ConfigureAwait(false);
            return new SliceReviewDone(OutputParser.TryParseSelfReview(fix, out var fixReview, out _) ? fixReview : null);
        }

        Write($"{id}: the fix of {step.Label} did not pass, it was undone");
        await _git.ResetHardAsync(worktree, head, ct).ConfigureAwait(false);
        await SaveSliceReviewAsync(runFolder, null, ct).ConfigureAwait(false);
        return new SliceReviewDone();
    }

    // What failed after a slice: Summary for the log and the rejection, Name ("build" or "test") and the whole Output for the agent.
    private sealed record SliceCheckFailure(string Summary, string Name, string Output);

    private const int MaxFailureOutputChars = 8000;

    /// <summary>The end of a command's output, where the errors are, cut to what fits a prompt.</summary>
    internal static string TailOf(string output)
    {
        output ??= string.Empty;
        if (output.Length <= MaxFailureOutputChars)
        {
            return output;
        }

        var cut = output[^MaxFailureOutputChars..];
        var newline = cut.IndexOf((char)10);
        return "... (the start of the output is cut)" + Environment.NewLine + (newline >= 0 ? cut[(newline + 1)..] : cut);
    }

    /// <summary>Runs the configured build and test commands in the worktree. Null when both pass, else what failed.</summary>
    private async Task<SliceCheckFailure?> RunSliceChecksAsync(string id, PromptLibrary.SliceStep step, string worktree, string runFolder, string baseCommit, CancellationToken ct, List<string>? notes = null)
    {
        notes?.Clear();
        var plan = await PlanSliceChecksAsync(worktree, baseCommit, ct).ConfigureAwait(false);
        if (plan?.NoTestNote is { } note)
        {
            notes?.Add(note);
        }

        foreach (var (name, command) in new[] { ("build", _config.Commands?.Build), ("test", _config.Commands?.Test) })
        {
            if (string.IsNullOrWhiteSpace(command))
            {
                continue;
            }

            Write($"{id}: {step.Label}: {name} ({command.Trim()})");
            var outputBase = Path.Combine(runFolder, $"slice-{step.Number}-{name}");
            var result = name == "test"
                ? await RunScopedTestAsync(id, step.Label, command.Trim(), worktree, plan, outputBase, ct).ConfigureAwait(false)
                : await RunCheckAsync(id, step.Label, name, command.Trim(), worktree, outputBase, ct).ConfigureAwait(false);
            if (result.Succeeded && name == "build" && plan is { ExtraBuilds.Count: > 0 })
            {
                result = await RunExtraBuildsAsync(id, step.Label, command.Trim(), worktree, plan, ct).ConfigureAwait(false);
            }

            if (!result.Succeeded)
            {
                var file = $"slice-{step.Number}-{name}.txt";
                await File.WriteAllTextAsync(Path.Combine(runFolder, file), result.Output, ct).ConfigureAwait(false);
                return new SliceCheckFailure($"the {name} command failed after the slice (output in {file})", name, result.Output);
            }
        }

        return null;
    }

    // With gate.scope "affected": the plan of the branch's changes against the merge base (ADR 0071), shared by the build and the
    // test step. Null for scope full. The plan also says which changed projects the configured build does not cover and which no test covers (ADR 0108).
    private async Task<TestPlan?> PlanSliceChecksAsync(string worktree, string baseCommit, CancellationToken ct)
    {
        if (!string.Equals(_config.Gate?.Scope, GateScopes.Affected, StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            var changes = await _git.GetWorktreeChangesAsync(worktree, baseCommit, ct).ConfigureAwait(false);
            return new GateFactsCollector(_git, _config, options.WorktreeRoot).PlanForCheck(worktree, changes);
        }
        catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException)
        {
            return TestPlan.FullByFallback($"the changes could not be read: {ex.Message}");
        }
    }

    // Each changed project the configured build does not build is built on its own (ADR 0108).
    private async Task<SliceCommandResult> RunExtraBuildsAsync(string id, string label, string buildCommand, string worktree, TestPlan plan, CancellationToken ct)
    {
        var output = new StringBuilder();
        foreach (var project in plan.ExtraBuilds)
        {
            var command = BuildCoverage.BuildCommandFor(buildCommand, project);
            Write($"{id}: {label}: build ({command}); the configured build does not cover {project}");
            var result = await RunCommandAsync(command, worktree, ct).ConfigureAwait(false);
            output.AppendLine($"== {command}").AppendLine(result.Output);
            if (!result.Succeeded)
            {
                return new SliceCommandResult(false, output.ToString());
            }
        }

        return new SliceCommandResult(true, output.ToString());
    }

    // The test step after a slice or a resolved conflict (ADR 0071). With gate.scope "affected" it runs what the gate would for the
    // branch's changes against the merge base: only the picked test projects, or nothing for a docs-only change. A full or fallback
    // plan runs the configured command as before. Each test run keeps the flaky rule of RunCheckAsync.
    private async Task<SliceCommandResult> RunScopedTestAsync(string id, string label, string command, string worktree, TestPlan? plan, string outputBase, CancellationToken ct)
    {
        if (plan is null)
        {
            return await RunCheckAsync(id, label, "test", command, worktree, outputBase, ct).ConfigureAwait(false);
        }

        Write($"{id}: {label}: {plan.Description}");
        if (plan.BuildOnly)
        {
            return new SliceCommandResult(true, plan.Description);
        }

        if (!plan.IsAffected)
        {
            return await RunCheckAsync(id, label, "test", command, worktree, outputBase, ct).ConfigureAwait(false);
        }

        var output = new StringBuilder().AppendLine(plan.Description);
        var index = 0;
        foreach (var project in plan.TestProjects)
        {
            var projectCommand = GateFactsCollector.AffectedTestCommand(command, project);
            Write($"{id}: {label}: test ({projectCommand})");
            var result = await RunCheckAsync(id, label, "test", command, worktree, outputBase + $"-p{index++}", ct, projectCommand).ConfigureAwait(false);
            output.AppendLine($"== {projectCommand}").AppendLine(result.Output);
            if (!result.Succeeded)
            {
                return new SliceCommandResult(false, output.ToString());
            }
        }

        return new SliceCommandResult(true, output.ToString());
    }

    // One build or test command of the checks after a slice or a fix. The test command gets the gate's rule for flaky
    // tests (D-029): few failed tests are run once more alone. What was flaky is logged and kept in <outputBase>-flaky.txt.
    private async Task<SliceCommandResult> RunCheckAsync(string id, string label, string name, string command, string worktree, string outputBase, CancellationToken ct, string? testCommand = null)
    {
        if (name != "test")
        {
            return await RunCommandAsync(command, worktree, ct).ConfigureAwait(false);
        }

        Func<string, CancellationToken, Task<Process.ProcessResult>>? shell = options.RunSliceCommand is null
            ? null
            : async (line, token) =>
            {
                var ran = await RunCommandAsync(line, worktree, token).ConfigureAwait(false);
                return new Process.ProcessResult(ran.Succeeded ? 0 : 1, ran.Output, string.Empty, ran.Output, false, TimeSpan.Zero);
            };
        var tests = await new GateFactsCollector(_git, _config, options.WorktreeRoot).RunTestsAsync(id, label, worktree, shell, ct, testCommand).ConfigureAwait(false);
        if (tests.FlakyTests.Count > 0)
        {
            Write($"{id}: {label}: flaky, passed when run again alone: {string.Join(", ", tests.FlakyTests)}");
            await File.WriteAllTextAsync(outputBase + "-flaky.txt", tests.Output, ct).ConfigureAwait(false);
        }

        return new SliceCommandResult(tests.Succeeded, tests.Output);
    }

    /// <summary>The configured build and test commands, run through <see cref="RunCommandAsync"/>.</summary>
    private sealed class ConfiguredTestRunner(AutopilotPipeline p) : ITestRunner
    {
        public Task<SliceCommandResult?> BuildAsync(string worktree, CancellationToken ct) => RunAsync(p._config.Commands?.Build, worktree, ct);

        public Task<SliceCommandResult?> TestAsync(string worktree, CancellationToken ct) => RunAsync(p._config.Commands?.Test, worktree, ct);

        private async Task<SliceCommandResult?> RunAsync(string? command, string worktree, CancellationToken ct) =>
            string.IsNullOrWhiteSpace(command) ? null : await p.RunCommandAsync(command.Trim(), worktree, ct).ConfigureAwait(false);
    }

    private ITestRunner TestRunner => options.TestRunner ?? new ConfiguredTestRunner(this);

    private Task<SliceCommandResult> RunCommandAsync(string command, string worktree, CancellationToken ct) =>
        options.RunSliceCommand is { } run ? run(command, worktree, ct) : RunShellAsync(command, worktree, ct);

    private async Task<SliceCommandResult> RunShellAsync(string command, string worktree, CancellationToken ct)
    {
        var result = await Process.ShellRunner.RunAsync(command, worktree, _config.Gate.CommandTimeout(), GateFactsCollector.CommandEnvironment, ct, _config.PassEnvironment).ConfigureAwait(false);
        return new SliceCommandResult(result.Succeeded, result.Output);
    }

    private async Task<ImplementResult> RejectSliceAsync(
        WorkItem item, string branch, string runFolder, PromptLibrary.SliceStep step, ImplementOutcome outcome, string what, IReadOnlyList<string>? openReviewFindings, AgentFailureKind? kind = null)
    {
        var kept = step.Number > 1 ? $" Slices 1 to {step.Number - 1} are done and stay committed on {branch}; the retry starts at slice {step.Number}." : string.Empty;
        var reason = $"The slice plan stopped at {step.Label}: {what}.{kept}";
        Write($"{item.Id}: {reason}");
        // A rejection drops the checkpoint, so open review findings travel in the file the next attempt reads.
        await WriteRejectedAsync(runFolder, item, branch, reason, [new GateFinding("slice.failed", $"{step.Label}: {what}")], null, reviewerFindings: openReviewFindings).ConfigureAwait(false);
        return new ImplementResult(item.Id, outcome, reason, branch, runFolder, Kind: kind);
    }

    /// <summary>
    /// The commit of one slice: the first line from the slice title, the task title and the slice label in the body and,
    /// when the slice is done (its build and tests pass), the <see cref="SliceMarker"/> line a retry looks for.
    /// </summary>
    private string SliceCommitMessage(WorkItem item, PromptLibrary.SliceStep step, bool done, SliceAlreadyDone? alreadyDone = null)
    {
        var message = NamingTemplates.SliceCommit(_config, item, step.Plan[step.Number - 1].Title);
        var split = message.IndexOf("\n\n", StringComparison.Ordinal);
        var header = split >= 0 ? message[..split] : message;
        var footer = split >= 0 ? message[(split + 2)..] + "\n" : string.Empty;
        // One line each: a retry searches for the label at the start of a line.
        var label = NamingTemplates.OneLine(step.Label);
        var body = $"Task: {NamingTemplates.OneLine(item.Title)}\n\n{label}{(done ? string.Empty : " (not finished: the run or its build and tests failed)")}";
        if (alreadyDone is not null)
        {
            body += $"\n\nAlready done by an earlier slice, no changes: {string.Join(", ", alreadyDone.Evidence.Take(MaxEvidenceShown).Select(e => $"{e.File}:{e.Line}"))}";
        }

        return $"{header}\n\n{body}\n\n{footer}{(done ? SliceMarker(item.Id, step.Number, step.Plan.Count) : string.Empty)}".TrimEnd();
    }

    /// <summary>
    /// Merges the current head of the base branch into the task branch when it moved since the task started. When the
    /// merge conflicts, one implementer run resolves the conflicts in place. Returns the base the gate compares with:
    /// the new head when the branch now contains it, otherwise the old base (the merge was undone).
    /// </summary>
    private async Task<string> CatchUpAsync(WorkItem item, TriageResult triage, string branch, string baseCommit, string worktree, ProjectContext context, CancellationToken ct)
    {
        var id = item.Id;
        var current = (await _git.ResolveBaseAsync(_config.BaseBranch, _config.Remote, ct).ConfigureAwait(false))?.Branch.Commit;
        if (current is null || current == baseCommit)
        {
            return baseCommit;
        }

        if (await _git.IsAncestorAsync(current, branch, ct).ConfigureAwait(false))
        {
            return current;
        }

        var message = $"Merge {_config.BaseBranch} into {branch}";
        Write($"{id}: {_config.BaseBranch} moved since the task started, merging its head before the gate");
        var (head, conflicts) = await _git.StartMergeAsync(worktree, current, message, ct).ConfigureAwait(false);
        if (head is not null)
        {
            return current;
        }

        var resolve = await ResolveConflictsAsync(item, triage, worktree, conflicts, context, ct).ConfigureAwait(false);
        if (resolve.Succeeded && conflicts.Count > 0 && !HasConflictMarkers(worktree, conflicts))
        {
            await _git.CommitAllAsync(worktree, message, ct, dropRunOutput: true).ConfigureAwait(false);
            if (await _git.IsAncestorAsync(current, branch, ct).ConfigureAwait(false))
            {
                return current;
            }
        }

        // Not resolved: the branch stays on the old base, and the merge into the base branch shows the conflict later.
        await _git.AbortMergeAsync(worktree, ct).ConfigureAwait(false);
        Write($"{id}: the conflicts were not resolved, the merge was undone");
        return baseCommit;
    }

    /// <summary>
    /// After the base branch was merged into the task branch: when a record the task added in <c>adr.path</c> has a
    /// number that a record of the base branch also has, the task's record gets the next free number, in code and
    /// in its own commit (ADR 0053). A failure is written to the log and the run goes on; the gate then shows the clash.
    /// </summary>
    private async Task RepairAdrNumbersAsync(string id, string worktree, string taskRevision, string baseCommit, CancellationToken ct)
    {
        try
        {
            foreach (var moved in await AdrNumberRepair.RunAsync(_git, worktree, _config.Adr.Path, taskRevision, baseCommit, ct).ConfigureAwait(false))
            {
                Write($"{id}: {_config.BaseBranch} already has an ADR numbered {moved.OldNumber}; this task's record is now {moved.To}");
            }
        }
        catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException)
        {
            Write($"{id}: the ADR numbers could not be repaired after the merge: {ex.Message}");
        }
    }

    /// <summary>
    /// The gate's findings and, when the reviewer asked for changes, what it asked for: the pool master reads this
    /// message to classify the failure and write the notes for the next attempt (D-037).
    /// </summary>
    public static string RejectedMessage(GateDecision decision, IReadOnlyList<string>? reviewFindings, IReadOnlyList<DroppedFinding>? droppedFindings = null)
    {
        ArgumentNullException.ThrowIfNull(decision);
        var text = new StringBuilder($"The merge gate rejected the change ({decision.Findings.Count} finding(s)):");
        foreach (var finding in decision.Findings)
        {
            text.Append($"\n- [{finding.RuleId}] {finding.Message}");
        }

        if (reviewFindings is { Count: > 0 } && decision.Findings.Any(f => f.RuleId == "evidence.review"))
        {
            text.Append("\nThe reviewer asked for:");
            foreach (var finding in reviewFindings)
            {
                text.Append($"\n- {finding}");
            }
        }

        // The reviewer said request-changes but code dropped all its findings (no evidence, style, a guess): the gate still rejects,
        // and the dropped findings show why, so the rejection can be understood.
        if (droppedFindings is { Count: > 0 } && decision.Findings.Any(f => f.RuleId == "evidence.review"))
        {
            text.Append("\nThe reviewer's findings that code dropped:");
            foreach (var dropped in droppedFindings)
            {
                text.Append($"\n- {dropped.Finding} (dropped: {dropped.Reason})");
            }
        }

        return text.ToString();
    }

    private static bool HasConflictMarkers(string worktree, IReadOnlyList<string> files) =>
        files.Any(file =>
        {
            var path = Path.Combine(worktree, file);
            return File.Exists(path) && File.ReadLines(path).Any(line =>
                line.StartsWith("<<<<<<< ", StringComparison.Ordinal) || line.StartsWith(">>>>>>> ", StringComparison.Ordinal) || line == "=======");
        });

    /// <summary>
    /// One review round. For a delta attempt (<paramref name="delta"/>, ADR 0056) the reviewer gets only the part since
    /// the gated head, unless that part touches a risk path or a protected path; what it read is left in
    /// <see cref="DeltaRun.Read"/>. With nothing new since the gated head no reviewer runs and the earlier approval is the verdict.
    /// </summary>
    private async Task<ReviewResult?> ReviewAsync(WorkItem item, TriageResult triage, string baseCommit, string branch, string worktree, ProjectContext context, int round, CancellationToken ct, string depth = "standard", DeltaRun? delta = null, string? runFolder = null)
    {
        ReportStage(item.Id, Pool.PoolStages.Review(round));
        // From the second round on the reviewer sees the findings still open from earlier rounds, with their ids, and gives each a status.
        IReadOnlyList<Autopilot.Core.Review.ReviewRoundFinding> earlier = runFolder is null
            ? []
            : Autopilot.Core.Review.ReviewRoundHistory.OpenFindings(await Autopilot.Core.Review.ReviewRoundHistory.ReadAsync(runFolder, ct).ConfigureAwait(false));
        var earlierIds = earlier.Select(f => f.Id).ToList();
        string? prompt = null;
        if (delta is not null)
        {
            var head = await _git.GetCommitAsync(branch, ct).ConfigureAwait(false);
            var read = delta.Read = await DeltaScopeAsync(delta, baseCommit, head, ct).ConfigureAwait(false);
            if (read.FullReview)
            {
                Write($"{item.Id}: {read.Why}, so the reviewer reads the whole change");
            }
            else if (read.Files.Count == 0)
            {
                Write($"{item.Id}: reviewer not needed: nothing of this task changed since the gated head {Short(delta.Record.GatedHead)}");
                return delta.Record.Approved[^1].Review;
            }
            else
            {
                Write($"{item.Id}: reviewer (only the part since the gated head {Short(delta.Record.GatedHead)}: {string.Join(", ", read.Files)})");
                var part = await _git.GetDiffAsync(delta.Record.GatedHead, head, read.Files, ct).ConfigureAwait(false);
                prompt = PromptLibrary.DeltaReviewerPrompt(item, triage, part, Short(delta.Record.GatedHead), delta.Reason, read.Files, context, depth);
            }
        }

        var partOnly = prompt is not null;
        if (prompt is null)
        {
            // From round 2 on the reviewer reads only the fix made since the head the previous round read (ADR 0153).
            var reviewedHead = await _git.GetCommitAsync(branch, ct).ConfigureAwait(false);
            var previousHead = runFolder is null ? null : await Autopilot.Core.Review.ReviewedHead.ReadAsync(runFolder, ct).ConfigureAwait(false);
            string? fixSince = null;
            string diff;
            if (previousHead is not null && previousHead != reviewedHead && await _git.TryGetCommitAsync(previousHead, ct).ConfigureAwait(false) is not null)
            {
                diff = await _git.GetDiffAsync(previousHead, reviewedHead, ct).ConfigureAwait(false);
                fixSince = Short(previousHead);
            }
            else
            {
                diff = await _git.GetDiffAsync(baseCommit, branch, ct).ConfigureAwait(false);
            }

            Write(fixSince is null ? $"{item.Id}: reviewer" : $"{item.Id}: reviewer (only the fix since {fixSince})");
            prompt = PromptLibrary.ReviewerPrompt(item, triage, diff, context, depth, earlier, fixSince);
            if (runFolder is not null)
            {
                await Autopilot.Core.Review.ReviewedHead.WriteAsync(runFolder, reviewedHead, ct).ConfigureAwait(false);
            }
        }

        var seen = _reviewKeys.GetOrAdd(item.Id, _ => new HashSet<string>(StringComparer.Ordinal));
        var run = await RunAgentAsync(item.Id, AgentRole.Reviewer, worktree, prompt, [], ct, round: round, images: item.Images).ConfigureAwait(false);
        // A delta review does not judge the acceptance tests again: their statuses are the earlier review's, unless it gave its own.
        ReviewResult? Whole(ReviewResult? given) => partOnly && given is not null
            ? given with { AcceptanceTestResults = MergeAcceptance(delta!.Record.Approved[^1].Review.AcceptanceTestResults, given.AcceptanceTestResults) }
            : given;
        if (OutputParser.TryParseReview(run, out var review, out var error, seen, earlierIds))
        {
            return Whole(review);
        }

        // The answer did not match the schema (a finding as plain text, an unknown severity): ask once more, then give up.
        // No verdict is not an approval: the gate rejects a change without one.
        if (!run.Succeeded)
        {
            return null;
        }

        Write($"{item.Id}: the reviewer's answer was not valid ({error}), asking once more");
        var again = await RunAgentAsync(item.Id, AgentRole.Reviewer, worktree,
            $"{prompt}\n\nYour previous answer was rejected: {error}. Answer again with the JSON object the schema asks for, every finding with severity, file, line, text, scenario or ruleId, and fix.",
            [], ct, round: round, images: item.Images).ConfigureAwait(false);
        return OutputParser.TryParseReview(again, out review, out _, seen, earlierIds) ? Whole(review) : null;
    }

    // Keys of the findings kept in earlier review rounds of a task, so a finding that comes again is merged (ReviewFindingFilter).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, HashSet<string>> _reviewKeys = new(StringComparer.Ordinal);

    /// <summary>The file in the run folder that holds the second opinion.</summary>
    public const string SecondOpinionFileName = "second-opinion.json";

    /// <summary>
    /// The optional second opinion (<see cref="SecondOpinionConfig"/>): a read-only agent on a different model reads the diff and lists
    /// findings with cited lines. It runs once per run, only when it is enabled and the task's triage risk is at least the configured one.
    /// It is advice: the result goes to the draft and to <c>second-opinion.json</c>, never to the verdict, and an error is logged and skipped.
    /// </summary>
    private async Task RunSecondOpinionAsync(StepRun run, CancellationToken ct)
    {
        var setting = _config.SecondOpinion;
        if (setting is not { Enabled: true } || string.IsNullOrWhiteSpace(setting.Model) || run.SecondOpinion is not null || run.Triage.Risk < setting.MinRisk)
        {
            return;
        }

        var id = run.Id;
        var model = setting.Model.Trim();
        try
        {
            ReportStage(id, Pool.PoolStages.Review(run.ReviewRound));
            Write($"{id}: second opinion ({model}), risk {run.Triage.Risk}");
            var diff = await _git.GetDiffAsync(run.BaseCommit, run.Branch, ct).ConfigureAwait(false);
            var readOnly = new RoleConfig { MaxToolCalls = RoleConfig.ReviewerDefault.MaxToolCalls, AllowedTools = ["Read", "Grep", "Glob"], TimeoutMinutes = _config.Roles.Reviewer.TimeoutMinutes };
            var overrides = new AgentOverrides("secondopinion", model, PromptLibrary.SecondOpinionSystemPrompt(), PromptLibrary.SecondOpinionSchema(), readOnly);
            var result = await RunAgentOnceAsync(id, AgentRole.Reviewer, run.Worktree, PromptLibrary.SecondOpinionPrompt(run.Item, run.Triage, diff), [], ct,
                Runs.AgentRunRoles.SecondOpinion, run.ReviewRound, null, null, false, null, overrides).ConfigureAwait(false);
            if (!OutputParser.TryParseSecondOpinion(result, model, out var opinion, out var error))
            {
                Write($"{id}: second opinion skipped: {error}");
                return;
            }

            run.SecondOpinion = opinion;
            await File.WriteAllTextAsync(Path.Combine(run.RunFolder, SecondOpinionFileName),
                System.Text.Json.JsonSerializer.Serialize(opinion, ConfigLoader.JsonOptions), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Write($"{id}: second opinion skipped: {ex.Message}");
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<string>> _labels = new(StringComparer.Ordinal);

    private async Task<IReadOnlyList<string>> LabelsAsync(string id, CancellationToken ct)
    {
        if (_labels.TryGetValue(id, out var known))
        {
            return known;
        }

        try
        {
            var item = await options.WorkItems.GetAsync(id, ct).ConfigureAwait(false);
            return _labels[id] = item?.Labels ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    private async Task<AgentRunResult> RunAgentAsync(
        string id, AgentRole role, string workingDirectory, string prompt, IReadOnlyList<string> writablePaths, CancellationToken ct,
        string? recordAs = null, int? round = null, Func<Task<string?>>? postCheck = null, string? session = null, IReadOnlyList<WorkItemImage>? images = null,
        int? slice = null)
    {
        var runFolder = ProjectPaths.RunFolder(_projectRoot, id, options.DataFolder);
        if (session is null || _config.Pool.Retry is not { Continue: true, ResumeSession: true } || !options.Runner.Capabilities.HasFlag(AgentCapabilities.Resume))
        {
            return await RunAgentOnceAsync(id, role, workingDirectory, prompt, writablePaths, ct, recordAs, round, postCheck, null, false, images, slice: slice).ConfigureAwait(false);
        }

        // The id is stored before the agent starts, so it is known however the run ends.
        var pending = (await RunCheckpoint.LoadAsync(runFolder, ct).ConfigureAwait(false))?.Session;
        var resume = pending?.Step == session;
        var sessionId = resume ? pending!.Id : Guid.NewGuid().ToString();
        // A resumed session keeps the sign-in that started it (its files are in that sign-in's config folder); a session written before sign-ins existed ran on the default one. A new session takes the next sign-in in turn (ADR 0074).
        var signIn = options.SignIns is null ? null : resume ? pending!.SignIn ?? Workspace.ClaudeSignIn.DefaultName : options.SignIns.Next().Name;
        await RunCheckpoint.UpdateAsync(runFolder, c => c with { Session = new AgentSession(session, sessionId, signIn) }, ct).ConfigureAwait(false);
        if (resume)
        {
            Write($"{id}: resuming the interrupted {role.ToString().ToLowerInvariant()} session");
        }

        var result = await RunAgentOnceAsync(id, role, workingDirectory, resume ? PromptLibrary.ResumedPrompt(prompt) : prompt,
            writablePaths, ct, recordAs, round, postCheck, sessionId, resume, images, slice: slice, signIn: signIn).ConfigureAwait(false);

        // A conversation that cannot be resumed (never written, deleted) fails before its first turn: start a new one.
        // A usage limit or a lost sign-in fails that way too; with no other sign-in to take the run the conversation is kept
        // for later, otherwise (ADR 0074) the run starts a new session on another sign-in at once, as the old one cannot be read there.
        // A timeout also reports 0 turns, but the session was resumed and worked: a second run now would only take the time again.
        var accountProblem = resume && !result.Succeeded && Evals.InfrastructureErrors.IsAccountProblem(Evals.InfrastructureErrors.ClassifyRun(result));
        var otherSignIn = accountProblem && options.SignIns is { HasConfigured: true } rotation && rotation.AnyAvailable();
        if (resume && !result.Succeeded && !Pool.AgentTimeout.IsTimeout(result.Error)
            && (otherSignIn || (result.Turns == 0 && Evals.InfrastructureErrors.ClassifyRun(result) is null)))
        {
            Write(otherSignIn
                ? $"{id}: the sign-in \"{signIn}\" cannot run the session now, starting a new session on another sign-in: {result.Error}"
                : $"{id}: the session could not be resumed, starting a new one: {result.Error}");
            sessionId = Guid.NewGuid().ToString();
            signIn = options.SignIns?.Next().Name;
            await RunCheckpoint.UpdateAsync(runFolder, c => c with { Session = new AgentSession(session, sessionId, signIn) }, ct).ConfigureAwait(false);
            result = await RunAgentOnceAsync(id, role, workingDirectory, prompt, writablePaths, ct, recordAs, round, postCheck, sessionId, false, images, slice: slice, signIn: signIn).ConfigureAwait(false);
        }

        if (result.Succeeded)
        {
            await RunCheckpoint.UpdateAsync(runFolder, c => c with { Session = null }, ct).ConfigureAwait(false);
        }
        else if (options.SignIns is not null && result.SignIn is { } ranOn && ranOn != signIn)
        {
            // The runner moved a new session to another sign-in after a limit or a lost login: a later resume must look there.
            await RunCheckpoint.UpdateAsync(runFolder, c => c with { Session = new AgentSession(session, sessionId, ranOn) }, ct).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>What a run of a role changes: the second opinion reuses the reviewer's role but has its own model, prompt, schema and read-only tools.</summary>
    private sealed record AgentOverrides(string Name, string Model, string SystemPrompt, string OutputSchema, RoleConfig RoleConfig);

    private async Task<AgentRunResult> RunAgentOnceAsync(
        string id, AgentRole role, string workingDirectory, string prompt, IReadOnlyList<string> writablePaths, CancellationToken ct,
        string? recordAs, int? round, Func<Task<string?>>? postCheck, string? sessionId, bool resumeSession, IReadOnlyList<WorkItemImage>? images,
        AgentOverrides? overrides = null, int? slice = null, string? signIn = null)
    {
        var runFolder = ProjectPaths.RunFolder(_projectRoot, id, options.DataFolder);
        var number = NextRunNumber(runFolder);
        var roleName = overrides?.Name ?? role.ToString().ToLowerInvariant();
        var runDirectory = Path.Combine(runFolder, $"{number}-{roleName}");
        Directory.CreateDirectory(runDirectory);

        var roleConfig = overrides?.RoleConfig ?? _config.Roles.For(role);
        IReadOnlyDictionary<string, McpServerSpec>? mcpServers = null;
        if (overrides is null && options.DiagnosticsServer is { } diagnostics && DiagnosticsMcp.RoleUsesDiagnostics(role))
        {
            roleConfig = DiagnosticsMcp.WithDiagnosticsTools(roleConfig);
            mcpServers = new Dictionary<string, McpServerSpec> { [DiagnosticsMcp.ServerName] = diagnostics };
        }

        // The investigation has no write tool; it gets the project's allowed MCP tools and nothing else outside the repository (ADR 0133).
        if (overrides is null && role == AgentRole.Investigate)
        {
            var access = InvestigateAccess.Resolve(_config.Investigate, _projectRoot);
            roleConfig = access.Role(roleConfig, _config.Investigate);
            mcpServers = access.Servers.Count == 0 ? null : access.Servers;
        }

        // Every role that has the shell may read the history: the read-only git commands are always allowed.
        if (overrides is null && roleConfig.AllowedTools.Contains("Bash", StringComparer.Ordinal))
        {
            roleConfig = roleConfig with
            {
                AllowedCommands = roleConfig.AllowedCommands.Concat(Policy.ToolPolicyEvaluator.ReadOnlyGitCommands).Distinct(StringComparer.Ordinal).ToList(),
            };
        }

        // The implementer and the reviewer may always run the project's own commands (setup, build, test), exactly as configured,
        // whatever the language of the project.
        IReadOnlyList<string>? configuredCommands = null;
        if (overrides is null && role is AgentRole.Implementer or AgentRole.RedTest or AgentRole.Reviewer)
        {
            configuredCommands = ConfiguredCommands(_config);
            roleConfig = roleConfig with
            {
                AllowedCommands = roleConfig.AllowedCommands.Concat(configuredCommands).Distinct(StringComparer.Ordinal).ToList(),
            };
        }

        var writesCode = overrides is null && role is AgentRole.Implementer or AgentRole.RedTest;
        var gateOnly = overrides is null && _config.Commands is { FullTestsInGateOnly: true }
            && role is AgentRole.Implementer or AgentRole.RedTest or AgentRole.Reviewer;
        if (writesCode && File.Exists(Path.Combine(runFolder, TimeoutReport.TestLoopFileName)))
        {
            prompt = $"{prompt.TrimEnd()}\n\n{PromptLibrary.FilteredTestsNote}\n";
        }

        // The implementer gets its ADR and decision numbers from the workspace counter, never by guessing (ADR 0064).
        AgentEnvironment? environment = null;
        if (overrides is null && role == AgentRole.Implementer && options.AdrNumbers is { } numbers && roleConfig.AllowedTools.Contains("Bash", StringComparer.Ordinal))
        {
            roleConfig = roleConfig with { AllowedCommands = roleConfig.AllowedCommands.Concat(numbers.Commands).Distinct(StringComparer.Ordinal).ToList() };
            environment = numbers.Environment;
            prompt += numbers.PromptNote;
        }

        // Triage and the implementer may read the related projects (their prompts name the folders); the reviewer and the rest never do.
        IReadOnlyList<string>? readOnlyFolders = null;
        if (overrides is null && role is AgentRole.Triage or AgentRole.Implementer && options.PrepareRelated is { } prepareRelated)
        {
            // Fetched and moved once per pipeline: a run of several steps does not fetch before each one.
            var related = _relatedRepositories ??= await prepareRelated(line => Write($"{id}: {line}"), ct).ConfigureAwait(false);
            if (related.Count > 0)
            {
                readOnlyFolders = related.Select(r => r.Folder).ToList();
                prompt += RelatedRepositories.Section(related);
            }
        }

        string? model = null;
        string? effort = null;
        if (role == AgentRole.Implementer)
        {
            // The task's own model: and effort: labels decide here, unless a flag of the command wins.
            var resolved = Models.ModelResolver.Resolve(_config, Models.ModelRole.Implementer, await LabelsAsync(id, ct).ConfigureAwait(false), cli: options.ModelSelection);
            model = resolved.Model;
            effort = resolved.Effort;
        }
        else if (role == AgentRole.ReviewGuide)
        {
            var guideDefault = Models.KnownModels.Default.ReviewGuideDefault;
            model = roleConfig.Model ?? _config.Model ?? guideDefault?.Model;
            effort = _config.Effort ?? guideDefault?.Effort;
        }

        if (overrides is not null)
        {
            model = overrides.Model;
        }

        var request = new AgentRunRequest(
            role,
            workingDirectory,
            overrides?.SystemPrompt ?? PromptLibrary.SystemPrompt(role),
            prompt,
            roleConfig,
            writablePaths,
            overrides?.OutputSchema ?? PromptLibrary.OutputSchema(role),
            runDirectory,
            _config.RiskPaths.Concat(ContextPaths.ProtectedPatterns(_config.Context)).Distinct(StringComparer.Ordinal).ToList(),
            mcpServers,
            configuredCommands,
            model,
            effort,
            sessionId,
            resumeSession,
            images?.Select(i => i.Path).Distinct(StringComparer.Ordinal).ToList(),
            Environment: environment,
            ReadOnlyFolders: readOnlyFolders,
            GateOnlyTestCommand: gateOnly ? _config.Commands!.Test : null,
            GuardedTestCommand: writesCode ? _config.Commands?.Test : null,
            SignIn: signIn,
            MaxCostUsd: overrides is null && role == AgentRole.Investigate ? _config.Investigate.MaxCostUsd : null);

        AgentRunResult result;
        var step = AgentRunRecorder?.Begin(id, recordAs ?? roleName, round, slice);
        try
        {
            result = await options.Runner.RunAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = new AgentRunResult(false, string.Empty, null, 0, TokenUsage.Zero, TimeSpan.Zero, null, ex.Message);
        }
        catch (OperationCanceledException)
        {
            step?.Stop();
            throw;
        }

        // A timeout says what the run was doing; a test loop also changes the prompt of the next run.
        result = await TimeoutReport.DescribeAsync(result, runDirectory, workingDirectory, _config.Commands?.Test ?? string.Empty, ct).ConfigureAwait(false);
        if (result.Kind == AgentFailureKind.TestLoop)
        {
            Write($"{id}: the {roleName} run was stopped by its time limit while it repeated the test suite; the next prompt asks for filtered tests only");
            await File.WriteAllTextAsync(Path.Combine(runFolder, TimeoutReport.TestLoopFileName), result.Error, ct).ConfigureAwait(false);
        }

        // The harness checks what the agent did (the red-test step may only write tests); a problem fails the run.
        if (postCheck is not null && result.Succeeded && await postCheck().ConfigureAwait(false) is { } problem)
        {
            result = result with { Succeeded = false, Error = problem };
        }

        step?.End(result);

        await AppendRunLogAsync(runFolder, number, role, result, ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>The files changed in a worktree (modified, added, deleted, renamed from and to, untracked), relative to its root.</summary>
    private static async Task<IReadOnlyList<string>> ChangedFilesAsync(string worktree, CancellationToken ct)
    {
        var status = await Process.ProcessRunner.RunAsync(
            "git", ["-c", "core.quotepath=false", "status", "--porcelain", "-z", "--untracked-files=all"], worktree, ct: ct).ConfigureAwait(false);
        if (!status.Succeeded)
        {
            throw new InvalidOperationException($"git status failed in the worktree: {status.Output}");
        }

        var files = new List<string>();
        var entries = status.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.Length < 4)
            {
                continue;
            }

            files.Add(entry[3..]);

            // A rename or copy lists its old path as the next entry.
            if (entry[0] is 'R' or 'C' && i + 1 < entries.Length)
            {
                files.Add(entries[++i]);
            }
        }

        return files;
    }

    /// <summary>
    /// Puts the given worktree files back as they are at HEAD: a tracked file is restored (also its index entry), a file HEAD does not
    /// have is deleted. The paths are relative to the worktree root.
    /// </summary>
    private static async Task RevertFilesAsync(string worktree, IReadOnlyList<string> files, CancellationToken ct)
    {
        var root = Path.GetFullPath(worktree);
        foreach (var file in files)
        {
            var full = Path.GetFullPath(Path.Combine(root, file));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var inHead = await Process.ProcessRunner.RunAsync("git", ["cat-file", "-e", $"HEAD:{file.Replace('\\', '/')}"], worktree, ct: ct).ConfigureAwait(false);
            if (inHead.Succeeded)
            {
                await Process.ProcessRunner.RunAsync("git", ["checkout", "HEAD", "--", file], worktree, ct: ct).ConfigureAwait(false);
            }
            else
            {
                await Process.ProcessRunner.RunAsync("git", ["rm", "--cached", "--ignore-unmatch", "-q", "--", file], worktree, ct: ct).ConfigureAwait(false);
                if (File.Exists(full))
                {
                    File.Delete(full);
                }
            }
        }
    }

    /// <summary>The configured setup, build and test command lines, trimmed, without empty or repeated ones.</summary>
    public static IReadOnlyList<string> ConfiguredCommands(AutopilotConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new[] { config.Commands?.Setup, config.Commands?.Build, config.Commands?.Test }
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c!.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static string BaseMissingMessage(string branch) =>
        $"Base branch \"{branch}\" does not exist, locally or as a remote-tracking branch. Create it, run 'git fetch', or set baseBranch in .autopilot/autopilot.json.";

    /// <summary>File in the run folder with the base branch and the full commit the run was built on.</summary>
    public const string BaseFileName = "base.txt";

    private bool _baseNoteWritten;

    /// <summary>
    /// Fetches the base branch from the project's remote before triage and implement (<c>fetchBeforeRun</c>). A failure
    /// is a warning in the run log and never stops the run.
    /// </summary>
    private async Task FetchBaseAsync(string branch, CancellationToken ct)
    {
        var warning = await BaseFetch.RunAsync(_config with { BaseBranch = branch }, _git, options.FetchBase, ct).ConfigureAwait(false);
        if (warning is not null)
        {
            Write("Warning: " + warning);
        }
    }

    private ProjectContext? _context;

    /// <summary>
    /// The base commit: the local branch, or origin/&lt;base&gt; when the local branch is behind it and has no commit of
    /// its own, else a remote-tracking branch (each with a note in the log).
    /// </summary>
    private async Task<string?> ResolveBaseAsync(string branch, CancellationToken ct)
    {
        await FetchBaseAsync(branch, ct).ConfigureAwait(false);
        var resolution = await _git.ResolveBaseAsync(branch, _config.Remote, ct).ConfigureAwait(false);
        var resolved = resolution?.Branch;
        if (resolved?.RemoteNote is { } note && !resolution!.UsesOrigin && !_baseNoteWritten)
        {
            _baseNoteWritten = true;
            Write("Note: base " + note);
        }

        if (resolved is not null)
        {
            Write($"Base: {branch} ({Short(resolved.Commit)})");
            if (resolution!.UsesOrigin)
            {
                Write("Note: " + resolution.Note + ".");
            }
            else if (resolution.StaleLocal)
            {
                Write($"Warning: {resolution.Note}. Push or merge the local commits so the branch contains {_config.Remote}/{_config.BaseBranch}, to build on the newer code.");
            }
        }

        return resolved?.Commit;
    }

    /// <summary>The context files and the knowledge base entries at the base commit, read once per commit.</summary>
    private async Task<ProjectContext> LoadContextAsync(string baseCommit, CancellationToken ct)
    {
        if (_context is { } cached && _contextCommit == baseCommit)
        {
            return cached;
        }

        var context = ProjectContext.Empty;
        if (_config.Context.Count > 0)
        {
            context = await ProjectContext.LoadAsync(_git, baseCommit, _config.Context, ct).ConfigureAwait(false);
            if (context.Files.Count > 0)
            {
                Write($"Project context: {context.Files.Count} file(s), {context.TotalChars} characters from {baseCommit[..Math.Min(12, baseCommit.Length)]}{(context.Truncated ? " (cut at the size limit)" : string.Empty)}");
            }
        }

        IReadOnlyList<Knowledge.KbEntry> knowledge = [];
        try
        {
            knowledge = await KbPromptSection.LoadAsync(_git, baseCommit, _projectRoot, _config.RepoAssets, ct, KbStorage.RootFor(_config, options.DataFolder), _config.RepoAssetFiles, Knowledge.HomeKnowledge.Resolve(_config), warn: message => Write($"Warning: {message}")).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Write($"Warning: the knowledge base could not be read, the prompts go without it: {ex.Message}");
        }

        if (knowledge.Count > 0)
        {
            context = context with { Knowledge = knowledge };
            var covered = context.Files.Count(f => context.IsCoveredByKnowledge(f.Path));
            Write($"Knowledge base: {knowledge.Count} entr{(knowledge.Count == 1 ? "y" : "ies")}{(covered > 0 ? $", {covered} context file(s) already in it" : string.Empty)}");
        }

        _context = context;
        _contextCommit = baseCommit;
        return context;
    }

    private string? _contextCommit;

    private string ContextMissingMessage(ProjectContext context) =>
        $"These \"context\" paths do not exist in the base commit of \"{_config.BaseBranch}\": {string.Join(", ", context.Missing)}. " +
        "Context is read from the base commit, so commit the files there, or fix \"context\" in .autopilot/autopilot.json.";

    private static int NextRunNumber(string runFolder)
    {
        if (!Directory.Exists(runFolder))
        {
            return 1;
        }

        var numbers = Directory.EnumerateDirectories(runFolder)
            .Select(d => RunNumber().Match(Path.GetFileName(d)))
            .Where(m => m.Success)
            .Select(m => int.Parse(m.Groups[1].Value));
        return numbers.DefaultIfEmpty(0).Max() + 1;
    }

    private static async Task AppendRunLogAsync(string runFolder, int number, AgentRole role, AgentRunResult result, CancellationToken ct)
    {
        var entry = new
        {
            timestamp = DateTimeOffset.UtcNow,
            run = number,
            role = role.ToString().ToLowerInvariant(),
            succeeded = result.Succeeded,
            turns = result.Turns,
            usage = result.Usage,
            durationMs = (long)result.Duration.TotalMilliseconds,
            model = result.Model,
            error = result.Error,
            kind = result.Kind?.ToString(),
        };
        var line = JsonSerializer.Serialize(entry, RunLogOptions) + "\n";
        await File.AppendAllTextAsync(Path.Combine(runFolder, "runs.jsonl"), line, ct).ConfigureAwait(false);
    }

    private static readonly JsonSerializerOptions RunLogOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private async Task<ImplementResult> RejectAsync(WorkItem item, string branch, string runFolder, ImplementOutcome outcome, string reason, AgentFailureKind? kind = null)
    {
        await WriteRejectedAsync(runFolder, item, branch, reason, [], null).ConfigureAwait(false);
        return new ImplementResult(item.Id, outcome, reason, branch, runFolder, Kind: kind);
    }

    private static async Task WriteRejectedAsync(
        string runFolder, WorkItem item, string branch, string reason, IReadOnlyList<GateFinding> findings, GateDecision? decision, GateReport? report = null, IReadOnlyList<string>? reviewerFindings = null,
        IReadOnlyList<DroppedFinding>? droppedFindings = null, string? targetWarning = null)
    {
        var text = new StringBuilder();
        text.AppendLine($"# Rejected: {item.Id} {item.Title}");
        text.AppendLine();
        text.AppendLine(reason);
        text.AppendLine();
        if (findings.Count > 0)
        {
            text.AppendLine("## Findings");
            text.AppendLine();
            foreach (var finding in findings)
            {
                text.AppendLine($"- [{finding.RuleId}] {finding.Message}{(finding.HighRisk ? " (high risk)" : string.Empty)}");
            }

            text.AppendLine();
        }

        if (reviewerFindings is { Count: > 0 })
        {
            text.AppendLine("## Reviewer findings");
            text.AppendLine();
            foreach (var finding in reviewerFindings)
            {
                text.AppendLine($"- {finding}");
            }

            text.AppendLine();
        }

        if (droppedFindings is { Count: > 0 })
        {
            // Not "## Reviewer findings": these are not asked of the implementer. They explain a rejection whose findings were all dropped.
            text.AppendLine("## Reviewer findings dropped by code");
            text.AppendLine();
            foreach (var dropped in droppedFindings)
            {
                text.AppendLine($"- {dropped.Finding} (dropped: {dropped.Reason})");
            }

            text.AppendLine();
        }

        if (decision?.HighRisk == true)
        {
            text.AppendLine("The change touches a risk path, so a person must look at it in any case.");
            text.AppendLine();
        }

        if (targetWarning is not null)
        {
            // Its own section: it is not a finding, so a new attempt is not asked to fix it.
            text.AppendLine("## Gate warning");
            text.AppendLine();
            text.AppendLine(targetWarning);
            text.AppendLine();
        }

        if (report is not null)
        {
            text.AppendLine("## Gate facts");
            text.AppendLine();
            text.Append(report.FactsTable());
        }

        text.AppendLine("## What a person can do");
        text.AppendLine();
        text.AppendLine($"- The branch `{branch}` is kept. Look at it with `git log {branch}` and `git diff {branch}~..{branch}`.");
        text.AppendLine("- The agent run logs are in the numbered folders next to this file, and `runs.jsonl` lists every run.");
        text.AppendLine($"- To try again, delete the branch (`git branch -D {branch}`), improve the task file, and run `autopilot implement {item.Id}`.");
        Directory.CreateDirectory(runFolder);
        await File.WriteAllTextAsync(Path.Combine(runFolder, "REJECTED.md"), text.ToString()).ConfigureAwait(false);
    }

    private async Task RemoveWorktreeIfPresentAsync(string path)
    {
        if (Directory.Exists(path))
        {
            await _git.RemoveWorktreeAsync(path, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static bool SamePath(string a, string b) => Paths.SamePathComparer.Same(a, b);

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private void Write(string line) => options.Log?.WriteLine(line);

    [GeneratedRegex(@"^(\d+)-")]
    private static partial Regex RunNumber();
}
