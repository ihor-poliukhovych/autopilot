using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Jobs;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>One task of the list and its Pipeline card.</summary>
public sealed record TaskCardView(WorkItemListEntry Item, PipelineCard Card);

public sealed record TaskListView(
    IReadOnlyList<WorkItemListEntry> Items,
    bool LocalTasks,
    bool LegacyTaskFiles,
    IReadOnlyDictionary<string, string> ActiveJobs,
    RunStatus Status,
    int Total,
    int Page,
    int PageSize,
    TaskCounts Counts,
    IReadOnlyDictionary<string, JobRecord> TriageJobs,
    IReadOnlyDictionary<string, PipelineCard>? Cards = null,
    IReadOnlyDictionary<string, PoolRunningView>? PoolRunning = null,
    string? TrackerNotice = null,
    bool DraftPr = true);

/// <summary>A task the pool runs now: its stage, attempt and since when it is in that stage.</summary>
public sealed record PoolRunningView(string? Stage, int? Attempt, DateTimeOffset Since, string? Slot = null);

/// <summary>How many open tasks each state filter would show.</summary>
public sealed record TaskCounts(int All, int NeedsHuman, int AgentReady, int NotTriaged, int Stale);

/// <summary>The list filters: a state, a search text and a page. No page size means everything.</summary>
public sealed record TaskQuery(string? State = null, string? Search = null, int Page = 1, int? PageSize = null, string? Release = null)
{
    public const int MaxPageSize = 200;

    /// <summary>How many closed tasks one read returns when no page size is given: the most recently closed (task 927).</summary>
    public const int ClosedPageSize = 50;

    /// <summary>The state that lists finished work instead of open work (task 927); every other state filters the open list.</summary>
    public const string ClosedState = "closed";

    public static readonly string[] States = ["needs-human", "agent-ready", "not-triaged", "stale", ClosedState];

    public bool Matches(WorkItemListEntry item)
    {
        var stateOk = State switch
        {
            "needs-human" => item.Triage is { Label: "needs-human" },
            "agent-ready" => item.Triage is { Label: "agent-ready" },
            "not-triaged" => item.Triage is null,
            "stale" => item.Triage is { Stale: true },
            _ => true,
        };
        return stateOk && (string.IsNullOrWhiteSpace(Search)
            || item.Title.Contains(Search.Trim(), StringComparison.OrdinalIgnoreCase)
            || item.Id.Equals(Search.Trim().TrimStart('#'), StringComparison.Ordinal));
    }
}

/// <summary>The body of PUT /releases: the whole list of releases and the default for new tasks.</summary>
public sealed record ReleasesBody(IReadOnlyList<ReleaseBody>? Items, string? DefaultForNewTasks, string? BranchPattern = null);

public sealed record ReleaseBody(string? Name, string? Branch, string? Iteration, string? Start, string? End, string? State);

/// <summary>One release in the selector. <see cref="OpenTasks"/> counts the open tasks of the release.</summary>
public sealed record ReleaseView(string Name, string Branch, string? Iteration, string? Start, string? End, string State, int OpenTasks, bool FromBranch = false);

/// <summary>The project's releases. Empty <see cref="Releases"/>: the project has none and the selector stays hidden.</summary>
public sealed record ReleasesView(IReadOnlyList<ReleaseView> Releases, string? Current, string? DefaultForNewTasks, int WithoutRelease, string? BranchPattern = null);

public sealed record GroupingPreview(IReadOnlyList<GroupProposal> Groups, bool CanUndo);

/// <summary>
/// A group's leaf counts. <see cref="Done"/> is also the merged count (closed leaves). <see cref="Ready"/> counts open leaves that
/// triage marked agent-ready and no job runs. <see cref="Open"/> is what a group pool run would take: the size of <see cref="GroupSelection.OpenLeaves"/>.
/// </summary>
public sealed record TaskTreeCounts(int Done, int InProgress, int NeedsYou, int NotStarted, int Ready = 0, int Open = 0);

/// <summary>The one place that says which tasks of a group a pool run takes: every open leaf below it, at any depth.</summary>
public static class GroupSelection
{
    /// <summary>The leaf tasks (no children) below a group, closed ones included.</summary>
    public static IReadOnlyList<LocalTask> Leaves(TaskNode group)
    {
        var into = new List<LocalTask>();
        Collect(group, into);
        return into;
    }

    /// <summary>The open leaf tasks below a group: what <c>PoolOperations.RunGroup</c> adds and what the tree counts as the group's open count.</summary>
    public static IReadOnlyList<LocalTask> OpenLeaves(TaskNode group) => [.. Leaves(group).Where(t => !t.Closed)];

    private static void Collect(TaskNode node, List<LocalTask> into)
    {
        foreach (var child in node.Children)
        {
            if (child.IsGroup)
            {
                Collect(child, into);
            }
            else
            {
                into.Add(child.Task);
            }
        }
    }
}

/// <summary>One node of the task tree. <see cref="Counts"/> is set on groups (tasks with children) only.</summary>
public sealed record TaskTreeNode(int Id, string Title, int? ParentId, bool Closed, string? Kind, TaskTreeCounts? Counts, IReadOnlyList<TaskTreeNode> Children)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal int Bucket { get; init; }

    /// <summary>The status word of the node: done, in progress, needs you or not started. A group takes it from its leaves.</summary>
    public string Status { get; init; } = StatusWords[3];

    /// <summary>True when the pool parked this task and it waits for a person.</summary>
    public bool Parked { get; init; }

    /// <summary>True for a tracker project: its groups come from the tracker and cannot be changed here (ADR 0094).</summary>
    public bool ReadOnly { get; init; }

    /// <summary>True for an open leaf that triage marked agent-ready and no job runs.</summary>
    public bool Ready { get; init; }

    /// <summary>Task ids this task waits for (from its depends-on labels).</summary>
    public IReadOnlyList<string> DependsOn { get; init; } = [];

    /// <summary>The node that holds the tasks without a group; no task has the number 0.</summary>
    internal const int UngroupedId = 0;

    internal const string UngroupedKind = "ungrouped";

    internal static readonly string[] StatusWords = ["done", "in progress", "needs you", "not started"];

    /// <summary>How many leaf tasks of this subtree fall in a bucket (0 done, 1 in progress, 2 needs you, 3 not started).</summary>
    internal int Leaf(int bucket) => Counts is null
        ? (Bucket == bucket ? 1 : 0)
        : bucket switch { 0 => Counts.Done, 1 => Counts.InProgress, 2 => Counts.NeedsYou, _ => Counts.NotStarted };
}

/// <summary>A task with its text, comments, history, the stored triage and the last triage job.</summary>
public sealed record TaskDetailView(
    LocalTask Task,
    IReadOnlyList<TaskComment> Comments,
    IReadOnlyList<TaskHistoryEntry> History,
    TriageSummary? Triage,
    JobRecord? TriageJob,
    DateTimeOffset? LastSyncedAt = null,
    Autopilot.Core.Spec.SpecSummary? Spec = null)
{
    /// <summary>The task's investigation (ADR 0133): whether it is on, whether triage called the task a question, and the report. Null for a new task.</summary>
    public Autopilot.Core.Investigate.InvestigationStore.View? Investigation { get; init; }

    /// <summary>The number of history entries of the task; the editor sends it back when it saves.</summary>
    public int Version => History.Count;

    /// <summary>
    /// The id the list, triage, the pool and runs use for this task: the tracker id for an imported work item, the
    /// task number otherwise. The page starts, triages and queues the task by this id.
    /// </summary>
    public string WorkItemId { get; init; } = Task.Id;

    /// <summary>True for the imported copy of a tracker's work item: it is read here and changed in the tracker.</summary>
    public bool ReadOnly { get; init; }
}

public sealed record RunStatus(bool Busy, int? Pid, string? Owner);

/// <summary>One question on Needs a person. <see cref="Question"/> is the text without the options; <see cref="Reason"/> is the whole triage reason.</summary>
public sealed record NeedsHumanItem(
    string Id, string Title, string Question, bool Stale, bool CanAnswer, string? Answer = null,
    IReadOnlyList<string>? Options = null, int? Recommended = null, string? Reason = null, bool InPool = false,
    IReadOnlyList<string>? OptionActions = null)
{
    /// <summary>Set when triage asked again a question a person answered in the last 7 days (D-069); the card shows the earlier answer.</summary>
    public AskedAgainView? AskedAgain { get; init; }

    /// <summary>The page of the item in its tracker, set only when the question cannot be answered here (<see cref="CanAnswer"/> is false) and the tracker gave a link.</summary>
    public string? TrackerUrl { get; init; }
}

/// <summary>The earlier answer of a question that triage asked again, and when it was given.</summary>
public sealed record AskedAgainView(string Answer, DateTimeOffset AnsweredAt);
/// <summary>The note of a review on an Inbox question: <c>left-to-you</c>, <c>held</c> or <c>not-run</c>, and why (#843).</summary>
public sealed record MasterReviewNoteView(string Outcome, string Reason, DateTimeOffset At);


public static class InboxKinds
{
    public const string Question = "question";
    public const string Parked = "parked";

    /// <summary>A research task whose report is written: a person reads it, then closes the task or acts on its proposals.</summary>
    public const string Report = "report";

    /// <summary>A task triage calls already done, after the pool master and code looked for the proof: a person closes it.</summary>
    public const string Done = "done";

    /// <summary>The pool is paused by itself (usage limit, sign-in, infrastructure): one item for the whole pause, not one per task.</summary>
    public const string Paused = "paused";

    /// <summary>A prompt schedule whose latest run failed or stopped; the id is the schedule's id.</summary>
    public const string Schedule = "schedule";

    /// <summary>The id of the paused item: it belongs to the pool, not to a task.</summary>
    public const string PausedId = "pool";

    /// <summary>The sync command is failing: one item for the project, not one per event (#588).</summary>
    public const string SyncFailing = "sync";

    /// <summary>A Claude Code sign-in lost its login (ADR 0074): one item per sign-in, until a person signs in there again. The pool uses the other sign-ins.</summary>
    public const string SignIn = "sign-in";

    /// <summary>The pool's self-update was rolled back or is blocked after a migration: one item for the workspace (ADR 0067).</summary>
    public const string SelfUpdate = "self-update";

    public const string SyncId = "sync";

    /// <summary>
    /// The newest task signal of a running pool task (task 830). It is something to look at, not something that waits
    /// for a person: it is listed apart (GET inbox/signals) and is in no waiting count.
    /// </summary>
    public const string Signal = "signal";

    /// <summary>An open task labelled <c>person</c>: only a person can do it. Listed apart (GET inbox/for-you), never triaged, in no waiting count.</summary>
    public const string ForYou = "for-you";
}

/// <summary>
/// One entry of the Inbox. A question carries <see cref="Question"/>; a parked task carries <see cref="ParkReason"/>;
/// the paused pool carries <see cref="Pause"/>. An already-done item carries the evidence in <see cref="ParkReason"/>,
/// and <see cref="Proven"/> says whether every criterion was proven.
/// </summary>
public sealed record InboxItem(string Kind, string Id, string Title, DateTimeOffset CreatedAt, string? ParkReason, NeedsHumanItem? Question, PoolPause? Pause = null, bool? Proven = null)
{
    /// <summary>The task signal of a <see cref="InboxKinds.Signal"/> item; null for the other kinds.</summary>
    public PoolTaskSignalView? Signal { get; init; }

    /// <summary>True when the pool master may review this question outside the pool (#843); false for the other kinds.</summary>
    public bool MasterReviewEligible { get; init; }

    /// <summary>Why a review left this question to a person or held it; null when there is no current note.</summary>
    public MasterReviewNoteView? MasterReview { get; init; }

    /// <summary>What is left of a parked task in one line (D-069); null for the other kinds.</summary>
    public string? Leftover { get; init; }

    /// <summary>Why the task is still here although the pool master answered it; null when the master never answered it.</summary>
    public MasterAnswerDiagnosis? Master { get; init; }

    /// <summary>
    /// Who must approve the task's change, from the approval tier its gate recorded (task 201). Advice only: it
    /// names the missing approvers and changes nothing about merging. Null when the task has no gate report.
    /// </summary>
    public string? Approval { get; init; }

    /// <summary>
    /// Set on a parked task of a tracker project (#857): the task's link in its tracker, or empty when it has none.
    /// The card then says "Answer in its tracker" instead of offering endings that only local tasks have. Null for local tasks.
    /// </summary>
    public string? TrackerUrl { get; init; }
}

/// <summary>One answer of the pool master today, for the Inbox's "Answered by the master" group (#573).</summary>
public sealed record InboxAnsweredItem(long Id, string WorkItemId, string Title, string Kind, string Question, string Answer, string Reason, DateTimeOffset CreatedAt, bool OutsidePool = false);

/// <summary>What "Save and continue" did: the task with its answer, whether it is in the pool, and the triage job if one started.</summary>
public sealed record AnswerContinueView(TaskDetailView Task, bool InPool, JobRecord? TriageJob, string? Note);

/// <summary>The optional body of a task start: <c>noPublish</c> keeps the draft local (the CLI's <c>--no-publish</c>).</summary>
public sealed record TaskStartBody(bool? NoPublish = null);

/// <summary>Tasks: lists, local task changes, starting a run. Every method is one call into the core.</summary>
public sealed class TaskOperations(WebUiOptions options)
{
    public const string AnswerHeading = "## Answer from a person";

    public async Task<TaskListView> ListAsync(ProjectScope scope, CancellationToken ct, TaskQuery? query = null)
    {
        query ??= new TaskQuery();
        if (query.State is { Length: > 0 } state && !TaskQuery.States.Contains(state))
        {
            throw new ArgumentException($"The state must be one of: {string.Join(", ", TaskQuery.States)}.");
        }

        if (query.State == TaskQuery.ClosedState)
        {
            return await ClosedListAsync(scope, query, ct).ConfigureAwait(false);
        }

        // The release selection narrows the list before anything is counted, so the counters follow it.
        var all = (await scope.CreatePageList().ListAsync(ct).ConfigureAwait(false)).Where(e => ReleaseCatalog.Matches(query.Release, e.Release)).ToList();
        var jobs = scope.Jobs.List();
        var active = jobs.Where(j => j.IsActive && j.Kind == JobKinds.Implement).GroupBy(j => j.WorkItemId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.Ordinal);
        var triageJobs = jobs.Where(j => j.Kind == JobKinds.Triage).GroupBy(j => j.WorkItemId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var counts = new TaskCounts(
            all.Count,
            all.Count(i => i.Triage is { Label: "needs-human" }),
            all.Count(i => i.Triage is { Label: "agent-ready" }),
            all.Count(i => i.Triage is null),
            all.Count(i => i.Triage is { Stale: true }));

        var matching = all.Where(query.Matches).ToList();
        var pageSize = query.PageSize is { } size ? Math.Clamp(size, 1, TaskQuery.MaxPageSize) : Math.Max(matching.Count, 1);
        var pages = Math.Max(1, (matching.Count + pageSize - 1) / pageSize);
        var page = Math.Clamp(query.Page, 1, pages);
        var items = matching.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        return ViewOf(scope, items, matching.Count, page, pageSize, active, counts, triageJobs);
    }

    /// <summary>
    /// The closed tasks, most recently closed first, for the Pipeline page's State "closed" (task 927). The open list never holds
    /// them (a work item source lists open work only), so they come from the workspace copies of the tasks: the local tasks of a
    /// local project, the imported copies of a tracker project (their id is the tracker id, as everywhere else). One read
    /// returns at most <see cref="TaskQuery.ClosedPageSize"/> of them unless a page size is given, and the triage and the card
    /// are read for those only. The page asks for them only when the person picks the state, so the default read stays as small
    /// as before. The release selection does not narrow them: a copy keeps no iteration to match.
    /// </summary>
    private async Task<TaskListView> ClosedListAsync(ProjectScope scope, TaskQuery query, CancellationToken ct)
    {
        var tracker = scope.Project.TaskSource != ProjectRegistry.LocalSource;
        var service = scope.LocalTasks ?? new LocalTaskService(scope.Workspace, scope.Project.Key);
        var search = query.Search?.Trim();
        var matching = service.List(includeClosed: true)
            .Where(t => t.Closed)
            .Where(t => string.IsNullOrEmpty(search)
                || t.Title.Contains(search, StringComparison.OrdinalIgnoreCase)
                || (tracker ? t.ExternalId ?? t.Id : t.Id).Equals(search.TrimStart('#'), StringComparison.Ordinal))
            .OrderByDescending(t => t.ClosedAt ?? t.UpdatedAt)
            .ThenByDescending(t => t.Number)
            .ToList();
        var pageSize = Math.Clamp(query.PageSize ?? TaskQuery.ClosedPageSize, 1, TaskQuery.MaxPageSize);
        var pages = Math.Max(1, (matching.Count + pageSize - 1) / pageSize);
        var page = Math.Clamp(query.Page, 1, pages);
        var shown = matching.Skip((page - 1) * pageSize).Take(pageSize)
            .Select(t => LocalTaskWorkItemSource.ToItem(t) with { Id = tracker ? t.ExternalId ?? t.Id : t.Id }).ToList();
        var items = await scope.CreateList().ListAsync(shown, ct).ConfigureAwait(false);
        var triageJobs = scope.Jobs.List().Where(j => j.Kind == JobKinds.Triage).GroupBy(j => j.WorkItemId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var counts = new TaskCounts(matching.Count, 0, 0, 0, 0);
        return ViewOf(scope, items, matching.Count, page, pageSize, new Dictionary<string, string>(StringComparer.Ordinal), counts, triageJobs);
    }

    private static TaskListView ViewOf(ProjectScope scope, IReadOnlyList<WorkItemListEntry> items, int total, int page, int pageSize,
        IReadOnlyDictionary<string, string> active, TaskCounts counts, IReadOnlyDictionary<string, JobRecord> triageJobs)
    {
        // A task the pool worked on is merged by the final PR, not by a person per task (D-051).
        var byPool = new PoolRunEventStore(scope.Workspace, scope.Project.Key).TaskIds().ToHashSet(StringComparer.Ordinal);
        var costs = scope.AgentRuns.CostByTask();
        var facts = PipelineFacts.Read(scope);
        var eventCounts = scope.Runs.List().GroupBy(r => r.WorkItemId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var budgets = BudgetTexts(scope);
        var history = HistoryOf(scope);
        var config = scope.Settings.Read().Config;
        var shape = PipelineShape.Of(config);
        var slots = RunningSlots(scope);
        // A draft a person merged on the tracker reads as merged (#495), from the cached answer: the list never waits for the tracker.
        items = [.. items.Select(i => DraftMerges.Notice(scope, i, config))];
        return new TaskListView(items, scope.LocalTasks is not null, scope.LegacyTaskFiles, active, Status(scope), total, page, pageSize, counts, triageJobs,
            items.ToDictionary(i => i.Id, i => Following(history, slots, i.Id, active.ContainsKey(i.Id), shape, PipelineSteps.CardOf(i, active.ContainsKey(i.Id), eventCounts.GetValueOrDefault(i.Id), i.LastRun is not null && HasSystemDiff(scope, i.Id), byPool.Contains(i.Id), costs.TryGetValue(i.Id, out var cost) ? cost : null, facts.ParkReasonOf(i.Id), facts.MergedIntoOf(i), budgets.GetValueOrDefault(i.Id), history.ShapeOf(shape, i.Id), history.HasHistory(i.Id), history.SpecApplies(config.Spec, i), facts.ReleasedOf(i), facts.IsGroup(i.Id))), StringComparer.Ordinal),
            PoolRunning(scope), scope.Options.ListCache.NoticeFor(scope.Project.Key), config.Publisher.Draft);
    }

    /// <summary>The tasks the pool runs now (its running slots), for "Running only" on the Pipeline page (D-044).</summary>
    /// Running slots left behind by a pool that died do not count (#575).
    public static IReadOnlyDictionary<string, PoolRunningView> PoolRunning(ProjectScope scope)
    {
        var state = new PoolStateStore(scope.Workspace, scope.Project.Key);
        if (!PoolAlive(scope, state))
        {
            return new Dictionary<string, PoolRunningView>(StringComparer.Ordinal);
        }

        return state.Slots()
            .Where(s => s.State == "running")
            .GroupBy(s => s.WorkItemId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => { var s = g.First(); return new PoolRunningView(s.Stage, s.Attempt, s.StageSince ?? s.Since, s.Detail); }, StringComparer.Ordinal);
    }

    /// <summary>True while the pool run that owns the project's slots is alive, by the rule of <see cref="PoolStateStore.ReleaseDead"/>.</summary>
    public static bool PoolAlive(ProjectScope scope, PoolStateStore state) =>
        state.IsRunAlive(DateTimeOffset.UtcNow, PoolStateStore.DefaultStaleAfter, scope.Options.IsProcessAlive ?? ProjectRunLock.IsAlive, Environment.ProcessId);

    /// <summary>
    /// One task with its Pipeline card, for the shared detail panel when the task is not in the page of the list the
    /// page loaded (D-036). The same data the list gives for it.
    /// </summary>
    public Task<TaskCardView> CardAsync(ProjectScope scope, string id, CancellationToken ct) => CardAsync(scope, scope.CreateList(), id, ct);

    private static async Task<TaskCardView> CardAsync(ProjectScope scope, WorkItemListService list, string id, CancellationToken ct)
    {
        var all = await list.ListAsync(ct).ConfigureAwait(false);
        var item = all.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.Ordinal)) ?? throw new NotFoundException($"There is no task {id}.");
        return CardOf(scope, item);
    }

    /// <summary>
    /// The card of a task that may be closed: the open list first, then the closed copies of the workspace. Null when there is none.
    /// Never waits for the tracker (#518): the cached list or the kept copies answer, and a list that is missing is read in the background.
    /// </summary>
    public async Task<PipelineCard?> FindCardAsync(ProjectScope scope, string id, CancellationToken ct)
    {
        try
        {
            return (await CardAsync(scope, scope.CreateCachedList(), id, ct).ConfigureAwait(false)).Card;
        }
        catch (NotFoundException)
        {
            var tracker = scope.Project.TaskSource != ProjectRegistry.LocalSource;
            var service = scope.LocalTasks ?? new LocalTaskService(scope.Workspace, scope.Project.Key);
            var task = service.List(includeClosed: true).FirstOrDefault(t => t.Closed && string.Equals(tracker ? t.ExternalId ?? t.Id : t.Id, id, StringComparison.Ordinal));
            if (task is null) return null;
            var entries = await scope.CreateList().ListAsync([LocalTaskWorkItemSource.ToItem(task) with { Id = id }], ct).ConfigureAwait(false);
            return CardOf(scope, entries[0]).Card;
        }
    }

    private static TaskCardView CardOf(ProjectScope scope, WorkItemListEntry item)
    {
        item = DraftMerges.Notice(scope, item);
        var id = item.Id;
        var active = scope.Jobs.List().Any(j => j.IsActive && j.Kind == JobKinds.Implement && string.Equals(j.WorkItemId, id, StringComparison.Ordinal));
        var events = scope.Runs.List().Count(r => string.Equals(r.WorkItemId, id, StringComparison.Ordinal));
        var history = HistoryOf(scope);
        var config = scope.Settings.Read().Config;
        var facts = PipelineFacts.Read(scope);
        var shape = PipelineShape.Of(config);
        return new TaskCardView(item, Following(history, RunningSlots(scope), id, active, shape, PipelineSteps.CardOf(item, active, events, item.LastRun is not null && HasSystemDiff(scope, id), new PoolRunEventStore(scope.Workspace, scope.Project.Key).TaskIds().Contains(id, StringComparer.Ordinal),
            scope.AgentRuns.CostByTask().TryGetValue(id, out var cost) ? cost : null, facts.ParkReasonOf(id), facts.MergedIntoOf(item), BudgetTexts(scope).GetValueOrDefault(id),
            history.ShapeOf(shape, id), history.HasHistory(id), history.SpecApplies(config.Spec, item), facts.ReleasedOf(item), facts.IsGroup(id))));
    }

    /// <summary>What the stored steps say about each task: which tasks have any, and which ran Spec. Read once per list.</summary>
    private static Dictionary<string, Autopilot.Core.Pool.PoolSlot> RunningSlots(ProjectScope scope) =>
        new Autopilot.Core.Pool.PoolStateStore(scope.Workspace, scope.Project.Key).Slots()
            .Where(s => s.State == "running" && s.WorkItemId is not null)
            .GroupBy(s => s.WorkItemId!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

    // A task a pool slot or a job runs now draws the dots its panel draws; any other card stays as it is.
    private static PipelineCard Following(TaskHistory history, Dictionary<string, Autopilot.Core.Pool.PoolSlot> slots, string id, bool jobActive, PipelineShape shape, PipelineCard card)
    {
        var slot = slots.GetValueOrDefault(id);
        if (slot is null && !jobActive) return card;
        var live = PipelineLiveSteps.StagesOf([.. history.Runs[id]], slot, shape: history.ShapeOf(shape, id), byPool: card.ByPool);
        return card with { Dots = PipelineSteps.FollowRun(card.Dots, live) };
    }

    private sealed record TaskHistory(HashSet<string> Tasks, HashSet<string> SpecRan, HashSet<string> SpecAny, ILookup<string, string> Roles, ILookup<string, Autopilot.Core.Runs.AgentRunRecord> Runs)
    {
        public bool HasHistory(string id) => Tasks.Contains(id);

        public bool Has(string id, string role) => Roles[id].Contains(role);

        public PipelineShape ShapeOf(PipelineShape shape, string id) => shape.ForTask(Roles[id]);

        /// <summary>Spec shows for a task it ran for, or, before the task is built or closed, for a UI task (by the task's title, labels and the project's spec settings).</summary>
        public bool SpecApplies(Autopilot.Core.Config.SpecConfig spec, WorkItemListEntry item) =>
            SpecRan.Contains(item.Id) || (!SpecAny.Contains(item.Id) && !Has(item.Id, Autopilot.Core.Runs.AgentRunRoles.Builder) && !Autopilot.Core.Tasks.TrackerDoneStates.IsDone(item.State) && Autopilot.Core.Spec.UiTaskDetector.IsUiTask(spec, item.Title, null, item.Labels));
    }

    private static TaskHistory HistoryOf(ProjectScope scope)
    {
        var runs = scope.AgentRuns.All();
        return new TaskHistory(
            runs.Select(r => r.TaskId).ToHashSet(StringComparer.Ordinal),
            runs.Where(r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Spec && !r.Skipped).Select(r => r.TaskId).ToHashSet(StringComparer.Ordinal),
            runs.Where(r => r.Role == Autopilot.Core.Runs.AgentRunRoles.Spec).Select(r => r.TaskId).ToHashSet(StringComparer.Ordinal),
            runs.Select(r => (r.TaskId, r.Role)).Distinct().ToLookup(x => x.TaskId, x => x.Role, StringComparer.Ordinal),
            runs.ToLookup(r => r.TaskId, StringComparer.Ordinal));
    }

    /// <summary>Task 748: how much of its budget each task with a counted run used, as the card's meta line says it.</summary>
    private static IReadOnlyDictionary<string, string> BudgetTexts(ProjectScope scope)
    {
        var config = scope.Settings.Read().Config.Pool.Budget;
        if (config.TaskRuns is null && config.TaskHours is null)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        return TaskBudget.All(new PoolStateStore(scope.Workspace, scope.Project.Key), config, DateTimeOffset.UtcNow)
            .ToDictionary(p => p.Key, p => p.Value.UsedUp ? p.Value.Text + " (used up)" : p.Value.Text, StringComparer.Ordinal);
    }

    /// <summary>True when a system diff page is stored for the work item's runs (the same file the endpoint serves).</summary>
    private static bool HasSystemDiff(ProjectScope scope, string workItemId)
    {
        try
        {
            return File.Exists(Autopilot.Core.Diff.SystemDiffGenerator.PagePath(
                Autopilot.Core.Local.ProjectPaths.RunFolder(scope.Project.RepositoryFolder, workItemId, scope.DataFolder)));
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static RunStatus Status(ProjectScope scope) =>
        scope.Lock.Holder(scope.Project.Key) is { } held ? new RunStatus(true, held.Pid, held.Owner) : new RunStatus(false, null, null);

    public async Task<TaskDetailView> DetailAsync(ProjectScope scope, int number, CancellationToken ct)
    {
        // A tracker project's tasks are the ones imported into the workspace; they are read here, not changed.
        var tracker = scope.Project.TaskSource != ProjectRegistry.LocalSource;
        var source = tracker ? new LocalTaskService(scope.Workspace, scope.Project.Key) : Local(scope);
        var detail = tracker ? source.Show(ImportedNumber(source, number)) : source.Show(number);
        if (detail is null)
        {
            throw new NotFoundException(tracker
                ? $"Work item {number} is not imported yet. The tasks of this project live in its tracker."
                : $"There is no task {number}.", tracker ? await TrackerUrlAsync(scope, number, ct).ConfigureAwait(false) : null);
        }

        // Triage, jobs, the pool and runs of a tracker project know the item by its tracker id, not by the copy's number.
        var workItemId = tracker ? detail.Task.ExternalId ?? detail.Task.Id : detail.Task.Id;
        var triage = await WorkItemListService.SummarizeAsync(scope.Triage, LocalTaskWorkItemSource.ToItem(detail.Task) with { Id = workItemId }, ct).ConfigureAwait(false);
        var job = scope.Jobs.List().FirstOrDefault(j => j.Kind == JobKinds.Triage && j.WorkItemId == workItemId);
        // Only a tracker project has a last sync time; a local project has no tracker to read from.
        var lastSynced = tracker ? source.LastSyncedAt() : null;
        // The Spec tab: the kind of task and the parts of its Spec section, read with the project's own UI rule.
        var spec = Autopilot.Core.Spec.SpecSummary.Of(SpecRule(scope), LocalTaskWorkItemSource.ToItem(detail.Task));
        var item = LocalTaskWorkItemSource.ToItem(detail.Task) with { Id = workItemId };
        var investigation = Autopilot.Core.Investigate.InvestigationStore.ViewOf(InvestigateEnabled(scope), triage?.Kind == "investigate",
            await Autopilot.Core.Investigate.InvestigationStore.LoadAsync(scope.Project.RepositoryFolder, workItemId, scope.DataFolder, ct).ConfigureAwait(false), item);
        return new TaskDetailView(detail.Task, detail.Comments, detail.History, triage, job, lastSynced, spec) { WorkItemId = workItemId, ReadOnly = tracker, Investigation = investigation };
    }

    // The page of a work item that is not imported, from the list the Tasks page shows; a failed read gives no link.
    private static async Task<string?> TrackerUrlAsync(ProjectScope scope, int id, CancellationToken ct)
    {
        try
        {
            var entries = await scope.CreateList().ListAsync(ct).ConfigureAwait(false);
            return entries.FirstOrDefault(e => e.Id == id.ToString(System.Globalization.CultureInfo.InvariantCulture))?.Url;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// The number of the imported copy a tracker project's page asks for. The page knows a work item by its tracker
    /// id, so that is looked up first; a number that is no tracker id is taken as the copy's own number.
    /// </summary>
    internal static int ImportedNumber(LocalTaskService tasks, int idOrNumber) =>
        tasks.FindByExternalId(idOrNumber.ToString(System.Globalization.CultureInfo.InvariantCulture))?.Number ?? idOrNumber;

    // A project without a readable settings file uses the built-in rule.
    private static bool InvestigateEnabled(ProjectScope scope)
    {
        try
        {
            return scope.Settings.Read().Config.Investigate?.Enabled ?? true;
        }
        catch (Exception ex) when (ex is Autopilot.Core.Config.ConfigException or IOException)
        {
            return true;
        }
    }

    private static Autopilot.Core.Config.SpecConfig SpecRule(ProjectScope scope)
    {
        try
        {
            return scope.Settings.Read().Config.Spec ?? new Autopilot.Core.Config.SpecConfig();
        }
        catch (Exception ex) when (ex is Autopilot.Core.Config.ConfigException or IOException)
        {
            return new Autopilot.Core.Config.SpecConfig();
        }
    }

    /// <summary>The selection a count uses (see <see cref="ReleaseCatalog.Resolve"/>); null means every task.</summary>
    public string? ResolveRelease(ProjectScope scope, string? selection) => ReleasesOf(scope).Resolve(selection);

    /// <summary>How many of the tasks the pool runs now belong to the selected release (null: all of them).</summary>
    public async Task<int> PoolRunningInReleaseAsync(ProjectScope scope, string? release, CancellationToken ct, bool withoutWaiting = false)
    {
        var running = PoolRunning(scope);
        if (release is null || running.Count == 0)
        {
            return running.Count;
        }

        var entries = (await (withoutWaiting ? scope.CreateCachedList() : scope.CreateList()).ListAsync(ct).ConfigureAwait(false)).ToDictionary(e => e.Id, StringComparer.Ordinal);
        return running.Keys.Count(id => entries.TryGetValue(id, out var e) && ReleaseCatalog.Matches(release, e.Release));
    }

    /// <summary>Replaces the releases of the project. The same checks as the settings file run; nothing is written when one fails.</summary>
    public async Task<ReleasesView> SaveReleasesAsync(ProjectScope scope, ReleasesBody body, CancellationToken ct)
    {
        var items = new System.Text.Json.Nodes.JsonArray();
        foreach (var r in body.Items ?? [])
        {
            var item = new System.Text.Json.Nodes.JsonObject { ["name"] = r.Name?.Trim() ?? string.Empty, ["branch"] = r.Branch?.Trim() ?? string.Empty, ["state"] = string.IsNullOrWhiteSpace(r.State) ? ReleaseStates.Upcoming : r.State };
            if (!string.IsNullOrWhiteSpace(r.Iteration)) item["iteration"] = r.Iteration.Trim();
            if (!string.IsNullOrWhiteSpace(r.Start)) item["start"] = r.Start.Trim();
            if (!string.IsNullOrWhiteSpace(r.End)) item["end"] = r.End.Trim();
            items.Add(item);
        }

        var releases = new System.Text.Json.Nodes.JsonObject { ["items"] = items, ["defaultForNewTasks"] = string.IsNullOrWhiteSpace(body.DefaultForNewTasks) ? null : body.DefaultForNewTasks.Trim(), ["branchPattern"] = string.IsNullOrWhiteSpace(body.BranchPattern) ? null : body.BranchPattern.Trim() };
        scope.Settings.Save(new System.Text.Json.Nodes.JsonObject { ["releases"] = releases });
        return await ReleasesAsync(scope, ct).ConfigureAwait(false);
    }

    public LocalTask Add(ProjectScope scope, string title, string? body, IEnumerable<string>? labels) =>
        Local(scope).Add(title, body, ReleasesOf(scope).WithDefault(labels), Author());

    private static ReleaseCatalog ReleasesOf(ProjectScope scope) =>
        ReleaseCatalog.For(ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder).Releases, scope.Project.RepositoryFolder, scope.Options.RemoteBranches);

    /// <summary>The releases the selector offers, with how many open tasks each holds, and the tasks that have none.</summary>
    public async Task<ReleasesView> ReleasesAsync(ProjectScope scope, CancellationToken ct)
    {
        var catalog = ReleasesOf(scope);
        // The page draws after this call, so it never waits for the tracker: the cached list or the kept copies count.
        var entries = await scope.CreateCachedList().ListAsync(ct).ConfigureAwait(false);
        var counts = entries.GroupBy(e => e.Release ?? string.Empty, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        return new ReleasesView(
            [.. catalog.Items.Select(r => new ReleaseView(r.Name, r.Branch, r.Iteration, r.Start?.ToString("yyyy-MM-dd"), r.End?.ToString("yyyy-MM-dd"), r.State, counts.GetValueOrDefault(r.Name), catalog.IsDiscovered(r)))],
            catalog.Current?.Name,
            catalog.DefaultForNewTasks?.Name,
            counts.GetValueOrDefault(string.Empty),
            ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder).Releases.BranchPattern);
    }

    /// <summary>The image store of a project whose tasks are edited here; a tracker project is refused like any change.</summary>
    public TaskAttachments EditableAttachments(ProjectScope scope) => Local(scope).Attachments;

    public void Update(ProjectScope scope, int number, string? title, string? body, IEnumerable<string>? labels)
    {
        var tasks = Local(scope);
        tasks.Update(number, title, body, Author());
        if (labels is not null)
        {
            var current = (tasks.Get(number) ?? throw new NotFoundException($"There is no task {number}.")).Labels;
            var wanted = labels.SelectMany(l => l.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
            tasks.ChangeLabels(number, wanted, current.Where(c => !wanted.Contains(c, StringComparer.OrdinalIgnoreCase)));
        }
    }

    /// <summary>
    /// Saves title, text, labels, paths, parent and state in one request. Parent 0 clears the parent; null leaves it.
    /// A version that differs from the stored one throws <see cref="TaskVersionConflictException"/>.
    /// </summary>
    public void Save(ProjectScope scope, int number, TaskBody b)
    {
        var tasks = Local(scope);
        _ = tasks.Get(number) ?? throw new NotFoundException($"There is no task {number}.");
        tasks.Save(number, new TaskSave(
            b.Title, b.Body, b.Labels, b.Paths, b.Parent is not null, b.Parent is > 0 ? b.Parent : null, b.State, b.Version), Author());
    }

    public TaskComment Comment(ProjectScope scope, int number, string text) => Local(scope).Comment(number, text, Author());

    public bool SetClosed(ProjectScope scope, int number, bool closed)
    {
        if (!closed)
        {
            return Local(scope).Reopen(number, Author());
        }

        // A closed task leaves the pool too, so its Inbox card does not come back (D-069).
        var changed = Local(scope).Close(number, Author());
        scope.Pool.Remove(number.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return changed;
    }

    /// <summary>
    /// Task 852: a person checked a merged task on dev or in production. Adds <c>verified:dev</c>, or <c>verified:prod</c>
    /// with <c>verified:dev</c>, the labels a person adds by hand, and returns the task's labels. A task that is not merged
    /// (its Merge step is not done) is refused, and so is a tracker project: its labels live in the tracker.
    /// </summary>
    public async Task<IReadOnlyList<string>> VerifyAsync(ProjectScope scope, string id, string? stage, CancellationToken ct)
    {
        string[] labels = stage?.Trim().ToLowerInvariant() switch
        {
            "dev" => [PipelineSteps.VerifiedDev],
            "prod" => [PipelineSteps.VerifiedDev, PipelineSteps.VerifiedProd],
            _ => throw new ArgumentException("stage is \"dev\" or \"prod\"."),
        };
        var tasks = Local(scope);
        if (!LocalTaskService.TryParseNumber(id, out var number) || tasks.Get(number) is not { } task)
        {
            throw new NotFoundException($"There is no task {id}.");
        }

        // A closed task counts as merged, as a closed tracker state does on the card; the task list leaves closed tasks out.
        var merged = task.Closed
            || (await CardAsync(scope, id, ct).ConfigureAwait(false)).Card.Dots.FirstOrDefault(d => d.Step == "Merge")?.State == DotState.Done;
        if (!merged)
        {
            throw new ConflictException($"Task {id} is not merged yet; it can be verified on {stage!.Trim().ToLowerInvariant()} once it is merged.");
        }

        return tasks.ChangeLabels(number, labels, null);
    }

    /// <summary>Moves a task or group under another task, or to the root (null). Cycles and unknown ids are rejected.</summary>
    public LocalTask SetParent(ProjectScope scope, int number, int? parentId)
    {
        var tasks = Local(scope);
        var previous = tasks.Get(number)?.ParentNumber;
        var moved = tasks.SetParent(number, parentId);
        if (previous != parentId)
        {
            TaskGrouping.DropUnusedGroup(tasks, previous);
        }

        return moved;
    }

    private static TaskGrouping Grouping(ProjectScope scope) =>
        new(Local(scope), Path.Combine(scope.Workspace.ProjectFolder(scope.Project.Key), "task-grouping-undo.json"));

    /// <summary>The proposed groups. Changes nothing.</summary>
    public GroupingPreview GroupPreview(ProjectScope scope)
    {
        var grouping = Grouping(scope);
        return new GroupingPreview(grouping.Preview(), grouping.CanUndo);
    }

    /// <summary>Applies the (edited) groups; only tasks not in a group yet are moved.</summary>
    public object GroupApply(ProjectScope scope, IReadOnlyList<GroupChoice> groups) => new { moved = Grouping(scope).Apply(groups) };

    /// <summary>Restores the state from before the last grouping.</summary>
    public object GroupUndo(ProjectScope scope) => new { restored = Grouping(scope).Undo() };

    /// <summary>The task tree. A group's counts are taken over all its descendant leaf tasks.</summary>
    public async Task<IReadOnlyList<TaskTreeNode>> TreeAsync(ProjectScope scope, CancellationToken ct, string? release = null)
    {
        // A tracker project's tree is built from the imported copies; their groups come from the tracker (ADR 0094).
        var tracker = scope.Project.TaskSource != ProjectRegistry.LocalSource;
        if (!tracker && scope.LocalTasks is null && !scope.LegacyTaskFiles) return [];
        // The list is read first: reading it brings the copies up to date (ADR 0080).
        var entries = await scope.CreatePageList().ListAsync(ct).ConfigureAwait(false);
        var roots = tracker ? TrackerRoots(scope) : Local(scope).Tree();
        // A tracker project knows its items by the tracker id; a local one by the task number.
        string Wid(LocalTask t) => tracker ? t.ExternalId ?? t.Id : t.Id;
        int NodeId(LocalTask t) => tracker && int.TryParse(t.ExternalId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var external) ? external : t.Number;
        roots = PruneToRelease(roots, entries, release, Wid);
        var needsYou = entries.Where(i => i.Triage is { Label: "needs-human" }).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        var active = scope.Jobs.List().Where(j => j.IsActive && j.Kind == JobKinds.Implement).Select(j => j.WorkItemId).ToHashSet(StringComparer.Ordinal);

        var parkedIds = new PoolStateStore(scope.Workspace, scope.Project.Key).Parked().Select(p => p.WorkItemId).ToHashSet(StringComparer.Ordinal);
        var labelsById = entries.ToDictionary(e => e.Id, e => e.Labels ?? [], StringComparer.Ordinal);
        var readyIds = entries.Where(i => i.Triage is { Label: "agent-ready" }).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        bool IsReady(LocalTask t) => !t.Closed && readyIds.Contains(Wid(t)) && !active.Contains(Wid(t));

        TaskTreeNode Build(TaskNode node, int? parentId)
        {
            var t = node.Task;
            var id = Wid(t);
            var nodeId = NodeId(t);
            var children = node.Children.Select(c => Build(c, nodeId)).ToList();
            var parked = parkedIds.Contains(id);
            var dependsOn = PoolTaskHints.DependenciesFrom(labelsById.GetValueOrDefault(id) ?? []);
            if (children.Count == 0)
            {
                var bucket = t.Closed ? 0 : active.Contains(id) ? 1 : needsYou.Contains(id) ? 2 : 3;
                return new TaskTreeNode(nodeId, t.Title, parentId, t.Closed, node.Kind, null, []) { Bucket = bucket, Status = TaskTreeNode.StatusWords[bucket], Parked = parked, Ready = IsReady(t), DependsOn = dependsOn, ReadOnly = tracker };
            }

            var counts = new TaskTreeCounts(
                children.Sum(c => c.Leaf(0)), children.Sum(c => c.Leaf(1)), children.Sum(c => c.Leaf(2)), children.Sum(c => c.Leaf(3)),
                GroupSelection.Leaves(node).Count(IsReady), GroupSelection.OpenLeaves(node).Count);
            var total = counts.Done + counts.InProgress + counts.NeedsYou + counts.NotStarted;
            var word = counts.Done == total ? 0 : counts.InProgress > 0 ? 1 : counts.NeedsYou > 0 ? 2 : 3;
            return new TaskTreeNode(nodeId, t.Title, parentId, t.Closed, node.Kind, counts, children) { Status = TaskTreeNode.StatusWords[word], Parked = parked, DependsOn = dependsOn, ReadOnly = tracker };
        }

        return WithUngrouped(roots.Select(r => Build(r, null)).ToList());
    }

    /// <summary>
    /// The root holds groups only: the tasks without a group go under one node that is drawn, not stored. Its id is 0,
    /// which no task has, and its tasks keep a null parent. There is no such node when no task is loose.
    /// </summary>
    private static List<TaskTreeNode> WithUngrouped(List<TaskTreeNode> roots)
    {
        var loose = roots.Where(n => n.Counts is null).ToList();
        if (loose.Count == 0)
        {
            return roots;
        }

        var counts = new TaskTreeCounts(
            loose.Sum(c => c.Leaf(0)), loose.Sum(c => c.Leaf(1)), loose.Sum(c => c.Leaf(2)), loose.Sum(c => c.Leaf(3)),
            loose.Count(c => c.Ready), loose.Count(c => !c.Closed));
        var word = counts.Done == loose.Count ? 0 : counts.InProgress > 0 ? 1 : counts.NeedsYou > 0 ? 2 : 3;
        var ungrouped = new TaskTreeNode(TaskTreeNode.UngroupedId, "Ungrouped", null, false, TaskTreeNode.UngroupedKind, counts, loose) { Status = TaskTreeNode.StatusWords[word] };
        return [.. roots.Where(n => n.Counts is not null), ungrouped];
    }

    /// <summary>
    /// The task tree of a tracker project: the imported copies with their parents. A group row that holds no item (the
    /// items left the query) is left out, so it does not count as a task.
    /// </summary>
    internal static IReadOnlyList<TaskNode> TrackerRoots(ProjectScope scope)
    {
        IReadOnlyList<TaskNode> Prune(IEnumerable<TaskNode> level) => [.. level
            .Select(n => n with { Children = Prune(n.Children) })
            .Where(n => n.Children.Count > 0 || !n.Task.Labels.Contains(TrackerImportService.GroupLabel, StringComparer.OrdinalIgnoreCase))];
        return Prune(new LocalTaskService(scope.Workspace, scope.Project.Key).Tree());
    }

    /// <summary>Keeps the leaf tasks of the selected release and the groups that still hold one. No selection keeps everything.</summary>
    private static IReadOnlyList<TaskNode> PruneToRelease(IReadOnlyList<TaskNode> nodes, IReadOnlyList<WorkItemListEntry> entries, string? release, Func<LocalTask, string> id)
    {
        if (string.IsNullOrWhiteSpace(release) || string.Equals(release, ReleaseCatalog.All, StringComparison.OrdinalIgnoreCase))
        {
            return nodes;
        }

        var releaseById = entries.ToDictionary(e => e.Id, e => e.Release, StringComparer.Ordinal);
        List<TaskNode> Prune(IEnumerable<TaskNode> level)
        {
            var kept = new List<TaskNode>();
            foreach (var node in level)
            {
                if (node.IsGroup)
                {
                    // A group stays only while it holds a task of the release; its own release does not count.
                    var children = Prune(node.Children);
                    if (children.Count > 0)
                    {
                        kept.Add(node with { Children = children });
                    }
                }
                else if (ReleaseCatalog.Matches(release, releaseById.GetValueOrDefault(id(node.Task))))
                {
                    kept.Add(node);
                }
            }

            return kept;
        }

        return Prune(nodes);
    }

    /// <summary>Starts one implement job in the background. Refused while another run holds the project. <paramref name="noPublish"/> keeps the draft local.</summary>
    public JobRecord Start(ProjectScope scope, string id, bool noPublish = false)
    {
        if (!ProjectPaths.IsValidId(id))
        {
            throw new ArgumentException(ProjectPaths.InvalidIdMessage(id));
        }

        RequireIdle(scope);
        if (scope.Jobs.List().FirstOrDefault(j => j.IsActive && string.Equals(j.WorkItemId, id, StringComparison.Ordinal)) is { } busy)
        {
            throw new ConflictException($"A {busy.Kind} job is already running on task {id}. Wait for it to end.");
        }

        return scope.Jobs.Start(
            id,
            options.Launcher,
            options.Program.File,
            jobId => [.. options.Program.Arguments, "implement", id, "--job", jobId, "--project", scope.Project.Key, "--workspace", scope.Workspace.Root, .. (noPublish ? new[] { "--no-publish" } : [])],
            scope.Project.RepositoryFolder);
    }

    /// <summary>
    /// Starts the triage of one item as a background job, so the page can follow it and show the error when it
    /// fails. One triage runs at a time: it uses one worktree. Asking again for the item that is being triaged
    /// returns that job.
    /// </summary>
    public JobRecord StartTriage(ProjectScope scope, string id)
    {
        if (!ProjectPaths.IsValidId(id))
        {
            throw new ArgumentException(ProjectPaths.InvalidIdMessage(id));
        }

        if (scope.Jobs.List().FirstOrDefault(j => j.IsActive && j.Kind == JobKinds.Triage) is { } running)
        {
            return running.WorkItemId == id
                ? running
                : throw new ConflictException($"Task {running.WorkItemId} is being triaged. Wait for it to end.");
        }

        // A pool (or another process) triages this task already: a second process would only meet its lock.
        if (new TaskRunLock(scope.Workspace, options.IsProcessAlive).TriageHolder(scope.Project.Key, id) is { } holder)
        {
            throw new ConflictException($"Triage of #{id} is already running (process {holder.Pid}); its result shows here when it ends.");
        }

        return scope.Jobs.Start(
            id,
            options.Launcher,
            options.Program.File,
            jobId => [.. options.Program.Arguments, "triage", id, "--job", jobId, "--project", scope.Project.Key, "--workspace", scope.Workspace.Root],
            scope.Project.RepositoryFolder,
            JobKinds.Triage);
    }

    /// <summary>
    /// Starts the investigation of one task as a background job (the same shape as <see cref="StartTriage"/>): a read-only agent
    /// writes the report that the task page shows. One investigation runs at a time, like one triage.
    /// </summary>
    public JobRecord StartInvestigate(ProjectScope scope, string id)
    {
        if (!ProjectPaths.IsValidId(id))
        {
            throw new ArgumentException(ProjectPaths.InvalidIdMessage(id));
        }

        if (!InvestigateEnabled(scope))
        {
            throw new ConflictException("Investigations are turned off for this project (investigate.enabled).");
        }

        if (scope.Jobs.List().FirstOrDefault(j => j.IsActive && j.Kind == JobKinds.Investigate) is { } running)
        {
            return running.WorkItemId == id
                ? running
                : throw new ConflictException($"Task {running.WorkItemId} is being investigated. Wait for it to end.");
        }

        return scope.Jobs.Start(
            id,
            options.Launcher,
            options.Program.File,
            jobId => [.. options.Program.Arguments, "investigate", id, "--job", jobId, "--project", scope.Project.Key, "--workspace", scope.Workspace.Root],
            scope.Project.RepositoryFolder,
            JobKinds.Investigate);
    }

    public async Task<IReadOnlyList<NeedsHumanItem>> NeedsHumanAsync(ProjectScope scope, CancellationToken ct)
    {
        var items = await scope.CreateList().ListAsync(ct).ConfigureAwait(false);
        return [.. items
            .Where(i => i.Triage is { Label: "needs-human" })
            .Select(i => Needs(scope, i))];
    }

    /// <summary>Everything that waits for a person: needs-human questions and parked tasks, oldest first.</summary>
    public async Task<IReadOnlyList<InboxItem>> InboxAsync(ProjectScope scope, CancellationToken ct, string? release = null, bool withoutWaiting = false)
    {
        var items = await (withoutWaiting ? scope.CreateCachedList() : scope.CreateList()).ListAsync(ct).ConfigureAwait(false);
        var titles = items.ToDictionary(i => i.Id, i => i.Title, StringComparer.Ordinal);
        var urls = items.ToDictionary(i => i.Id, i => i.Url, StringComparer.Ordinal);
        var store = new PoolStateStore(scope.Workspace, scope.Project.Key);
        // Parked records are pruned only against a live list: a withoutWaiting list can be the stored copies or empty.
        if (!withoutWaiting)
        {
            store.PruneParked(titles.Keys.ToHashSet(StringComparer.Ordinal));
        }

        var parkedEntries = store.Parked();
        var reasons = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in parkedEntries) reasons[p.WorkItemId] = p.Reason;
        // A question of a task whose depends-on task is still open is not shown: the code it asks about does not exist
        // yet, and the task is triaged again when that task is done.
        bool WaitsForOpenTask(WorkItemListEntry i) => PoolTaskHints.DependenciesFrom(i.Labels ?? []).Any(titles.ContainsKey);

        // An answered question waits for triage, not for a person: the answer made the verdict stale. It comes back only
        // when a new triage asks again (then the verdict is no longer stale).
        bool Answered(WorkItemListEntry i) => i.Triage is { Stale: true } && AnswerOf(scope, i.Id) is not null;
        // Each item says how often the master answered it and why that did not unblock it.
        var decisions = store.Decisions(1000);
        var questions = items
            .Where(i => i.Triage is { Label: "needs-human" } && !WaitsForOpenTask(i) && !Answered(i) && !PersonTasks.HasLabel(i.Labels))
            .Select(i => new InboxItem(InboxKinds.Question, i.Id, i.Title, i.Triage!.TriagedAt, reasons.GetValueOrDefault(i.Id), Needs(scope, i)))
            .Select(item => Checked(store, item))
            .Select(item => item with { Master = MasterAnswerDiagnoses.For(item.Id, decisions, item.ParkReason, item.Question?.Question) })
            .ToList();
        // A process-improvement task the scheduled review left outside the pool carries one question for a person (ADR 0057).
        // It has no triage verdict, so it is listed here until it is answered, closed or put in the pool. A task the pool
        // already ran (parked, or merged and not closed) is not a question: its parked card or its run says what happened.
        var parkedIds = parkedEntries.Select(p => p.WorkItemId).ToHashSet(StringComparer.Ordinal);
        questions.AddRange(items
            .Where(i => i.Triage is not { Label: "needs-human" } && !i.InPool && i.LastRun is null && !parkedIds.Contains(i.Id) && !WaitsForOpenTask(i)
                && !ProcessImprovementReview.Decided(decisions, i.Id, includeUndone: false)
                && (i.Labels ?? []).Contains(Autopilot.Core.Scheduling.ScheduledPromptRunner.ProcessImprovementLabel, StringComparer.OrdinalIgnoreCase))
            .Select(i => ProcessImprovementQuestion(scope, i))
            .OfType<InboxItem>());
        // #843: which questions the pool master may review outside the pool, and what a review said about the others.
        var reviewNotes = store.Review().Notes().ToDictionary(n => n.WorkItemId, StringComparer.Ordinal);
        var askedAgain = questions.Where(q => q.Question?.AskedAgain is not null).Select(q => q.Id).ToHashSet(StringComparer.Ordinal);
        var reviewScope = ReviewScope(scope, items, store) with { AskedAgain = e => askedAgain.Contains(e.Id) };
        var listed = items.ToDictionary(i => i.Id, StringComparer.Ordinal);
        for (var q = 0; q < questions.Count; q++)
        {
            if (listed.TryGetValue(questions[q].Id, out var entry) && questions[q].Kind == InboxKinds.Question)
            {
                var note = MasterReviewStore.Live(reviewNotes, entry.Id, questions[q].CreatedAt);
                questions[q] = questions[q] with
                {
                    MasterReviewEligible = MasterReviewEligibility.Refusal(entry, reviewScope) is null,
                    MasterReview = note is null ? null : new MasterReviewNoteView(note.Outcome, note.Reason, note.At),
                };
            }
        }

        var questionIds = questions.Select(q => q.Id).ToHashSet(StringComparer.Ordinal);
        // A parked task whose question was answered after it was parked waits for triage, not for a person.
        var answeredIds = items.Where(Answered).Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        // #523: a parked task that waits for another task or is held by the pool is not for a person.
        var parked = parkedEntries
            .Where(p => !questionIds.Contains(p.WorkItemId) && !answeredIds.Contains(p.WorkItemId))
            .Where(p => PoolWaiting.Classify(p.WorkItemId, "parked", p, null, null, false).Group == PoolWaitGroup.You)
            .Select(p => new InboxItem(InboxKinds.Parked, p.WorkItemId, titles.GetValueOrDefault(p.WorkItemId, p.WorkItemId), p.ParkedAt, p.Reason, null)
            {
                Leftover = ParkedEndings.Leftover(p.Reason),
                Master = MasterAnswerDiagnoses.For(p.WorkItemId, decisions, p.Reason, null),
                Approval = ApprovalAdvice(scope, p.WorkItemId),
                // A tracker project ends its tasks in the tracker: the card links there instead of offering endings that fail.
                TrackerUrl = scope.LocalTasks is null ? urls.GetValueOrDefault(p.WorkItemId) ?? string.Empty : null,
            });
        // A research task with a report waits for a person to read it. It leaves the list when the task is closed.
        var researchFolder = Path.Combine(scope.Workspace.ProjectFolder(scope.Project.Key), "research");
        var reports = items
            .Where(i => Autopilot.Core.Research.ResearchLabels.IsResearch(i.Labels) && File.Exists(Path.Combine(researchFolder, i.Id + ".md")))
            .Select(i => (Entry: i, Path: Path.Combine(researchFolder, i.Id + ".md")))
            .Select(r => new InboxItem(InboxKinds.Report, r.Entry.Id, r.Entry.Title, File.GetLastWriteTimeUtc(r.Path), "Report ready: " + r.Path, null))
            .ToList();
        // A pause the pool set itself is one item for the whole pause; a pause a person set needs nobody.
        var pause = await PoolRestarts.MarkAsync(scope, store.CurrentPause(), ct).ConfigureAwait(false) is { } current && !PoolStateStore.IsPersonPause(current)
            ? new[] { new InboxItem(InboxKinds.Paused, InboxKinds.PausedId, PausedTitle(current), current.CreatedAt, current.Reason, null, current) }
            : [];
        var sync = new Autopilot.Core.Sync.SyncWarningStore(Autopilot.Core.Local.ProjectPaths.SyncOutboxFolder(scope.Project.RepositoryFolder, scope.DataFolder)).Current() is { } warning
            ? new[] { new InboxItem(InboxKinds.SyncFailing, InboxKinds.SyncId, "The sync command is failing", warning.Since, warning.Message, null) }
            : [];
        var selfUpdate = new Autopilot.Core.SelfUpdate.SelfUpdateStore(scope.Workspace.Root, null) is { Alert: { } selfAlert } updateStore
            ? new[] { new InboxItem(InboxKinds.SelfUpdate, InboxKinds.SelfUpdate, "The pool's self-update needs a look", updateStore.AlertAt ?? DateTimeOffset.UtcNow, selfAlert, null) }
            : [];
        // A sign-in whose login was lost (ADR 0074) is one item each: only a person can sign in again. It ends by itself when they do.
        var lostSignIns = LostSignInItems(scope.Workspace);
        // The selection hides the items of other releases only here, after the parked list was pruned against every task.
        // The pause and a schedule belong to no task: they stay.
        var releaseById = items.ToDictionary(i => i.Id, i => i.Release, StringComparer.Ordinal);
        bool InRelease(InboxItem i) => ReleaseCatalog.Matches(release, releaseById.GetValueOrDefault(i.Id));
        // A schedule whose latest run failed or stopped is one item, linked to the schedule (not a task).
        var schedules = ScheduleInbox.Entries(new PromptScheduleStore(scope.Workspace, scope.Project.Key))
            .Select(e => new InboxItem(InboxKinds.Schedule, e.ScheduleId, e.Title, e.At, e.Detail, null));
        // A schedule, sync, report or self-update item a person dismissed stays away until a newer one comes (#857).
        var dismissed = InboxDismissals.For(scope).All();
        // A question a person dismissed stays away until a later triage asks a new one (#826, ADR 0081).
        var dismissedQuestions = new QuestionDismissals(scope.Workspace, scope.Project.Key).All();
        return [.. pause.Concat(lostSignIns).Concat(sync).Concat(selfUpdate).Concat(questions.Concat(parked).Concat(reports).Where(InRelease).Concat(schedules).OrderBy(i => i.CreatedAt))
            .Where(i => !InboxDismissals.Hides(i, dismissed))
            .Where(i => i.Kind != InboxKinds.Question || !QuestionDismissals.Hides(i.Id, i.CreatedAt, dismissedQuestions))];
    }

    /// <summary>The Inbox items of the sign-ins whose login was lost: what to do to sign in again.</summary>
    internal static IReadOnlyList<InboxItem> LostSignInItems(Autopilot.Core.Workspace.Workspace workspace)
    {
        var rotation = new Autopilot.Core.Workspace.ClaudeSignInRotation(workspace);
        if (!rotation.HasConfigured)
        {
            return [];
        }

        var folders = rotation.List().ToDictionary(s => s.Name, s => s.ConfigFolder, StringComparer.Ordinal);
        return [.. rotation.Out().Values.Where(m => m.LostLogin).OrderBy(m => m.Since).Select(m =>
            new InboxItem(InboxKinds.SignIn, m.Name, $"Claude Code sign-in \"{m.Name}\" is signed out", m.Since,
                $"Sign in again with CLAUDE_CONFIG_DIR set to {folders.GetValueOrDefault(m.Name)}: claude auth login. Until then the pool runs on the other sign-ins.", null))];
    }

    // ---------- the pool master reviews questions outside the pool (#843) ----------

    private MasterReviewScope ReviewScope(ProjectScope scope, IReadOnlyList<WorkItemListEntry> entries, PoolStateStore store)
    {
        var triaging = scope.Jobs.List().Where(j => j.IsActive && j.Kind == JobKinds.Triage).Select(j => j.WorkItemId).ToHashSet(StringComparer.Ordinal);
        return MasterReviewScope.Create(entries, store, scope.LocalTasks, new QuestionDismissals(scope.Workspace, scope.Project.Key),
            new TaskRunLock(scope.Workspace, options.IsProcessAlive), scope.Project.Key, triaging.Contains);
    }

    /// <summary>The progress of the review of this project, for the Inbox: running or last result, and whether the master is on.</summary>
    public object MasterReviewState(ProjectScope scope)
    {
        var store = new PoolStateStore(scope.Workspace, scope.Project.Key);
        var current = store.Review(options.IsProcessAlive).Current();
        var masterOn = PoolMasterReview.MasterOn(scope.Settings.Read().Config.Pool, store);
        return new { running = current?.Running ?? false, done = current?.Done ?? 0, total = current?.Total ?? 0, currentId = current?.CurrentId, summary = current?.Summary, masterOn };
    }

    /// <summary>
    /// Starts the review of the Inbox questions outside the pool (all, or the one of <paramref name="id"/>) as a background
    /// process and returns how many questions it will look at. 400 when the master is off or nothing is eligible; 409 while
    /// a review of this project runs, started here or from the command line.
    /// </summary>
    public async Task<object> StartMasterReviewAsync(ProjectScope scope, string? id, CancellationToken ct)
    {
        var store = new PoolStateStore(scope.Workspace, scope.Project.Key);
        if (!PoolMasterReview.MasterOn(scope.Settings.Read().Config.Pool, store))
        {
            throw new ArgumentException("The pool master is off in the pool settings.");
        }

        if (store.Review(options.IsProcessAlive).Current() is { Running: true })
        {
            throw new ConflictException("A review of this project already runs.");
        }

        var entries = await scope.CreateList().ListAsync(ct).ConfigureAwait(false);
        var known = ReviewScope(scope, entries, store);
        IReadOnlyList<WorkItemListEntry> eligible;
        if (id is not null)
        {
            var one = entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal)) ?? throw new ArgumentException($"Task {id} is not in the Inbox.");
            eligible = MasterReviewEligibility.Refusal(one, known) is { } why ? throw new ArgumentException(why) : [one];
        }
        else
        {
            eligible = MasterReviewEligibility.Eligible(entries, known);
            if (eligible.Count == 0)
            {
                throw new ArgumentException("No question of the Inbox can be reviewed by the master outside the pool.");
            }
        }

        var token = Guid.NewGuid().ToString("N");
        if (!store.Review(options.IsProcessAlive).TryBegin(token, 0, eligible.Count, DateTimeOffset.UtcNow))
        {
            throw new ConflictException("A review of this project already runs.");
        }

        try
        {
            List<string> args = [.. options.Program.Arguments, "pool", "master-review", "--project", scope.Project.Key, "--workspace", scope.Workspace.Root, "--claim", token];
            if (id is not null)
            {
                args.AddRange(["--id", id]);
            }

            store.Review().SetPid(token, options.Launcher.Launch(options.Program.File, args, scope.Project.RepositoryFolder));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            store.Review().End(token, $"The review could not be started: {ex.Message}", DateTimeOffset.UtcNow);
            throw;
        }

        return new { total = eligible.Count };
    }

    /// <summary>Dismisses one schedule, sync, report or self-update item of the Inbox (#857). Undo with <see cref="RestoreInboxItem"/>.</summary>
    public async Task<object> DismissInboxItemAsync(ProjectScope scope, string kind, string id, CancellationToken ct)
    {
        if (!InboxDismissals.CanDismiss(kind) && kind != InboxKinds.Question)
        {
            throw new ArgumentException($"A {kind} item cannot be dismissed; only {InboxKinds.Question}, {string.Join(", ", InboxDismissals.Kinds)} items can.");
        }

        var item = (await InboxAsync(scope, ct).ConfigureAwait(false)).FirstOrDefault(i => i.Kind == kind && i.Id == id)
            ?? throw new NotFoundException($"The Inbox has no {kind} item {id}.");
        if (kind == InboxKinds.Question)
        {
            // #826: the row says who and when, for a tracker item too; a local task also gets a history entry.
            new QuestionDismissals(scope.Workspace, scope.Project.Key).Dismiss(item.Id, item.CreatedAt, LocalTaskService.DefaultAuthor(), DateTimeOffset.UtcNow, scope.LocalTasks);
        }
        else
        {
            InboxDismissals.For(scope).Dismiss(item);
        }

        return new { dismissed = true };
    }

    /// <summary>Shows a dismissed Inbox item again (the Undo of Dismiss).</summary>
    public static object RestoreInboxItem(ProjectScope scope, string kind, string id) =>
        new { restored = kind == InboxKinds.Question ? new QuestionDismissals(scope.Workspace, scope.Project.Key).Restore(id) : InboxDismissals.For(scope).Restore(kind, id) };

    /// <summary>The text of a research report of the Inbox (#857: "Read the report").</summary>
    public static object InboxReport(ProjectScope scope, string id)
    {
        var path = ProjectPaths.IsValidId(id) ? Path.Combine(scope.Workspace.ProjectFolder(scope.Project.Key), "research", id + ".md") : null;
        if (path is null || !File.Exists(path))
        {
            throw new NotFoundException($"There is no report of task {id}.");
        }

        return new { id, text = File.ReadAllText(path) };
    }

    /// <summary>
    /// The open tasks labelled <c>person</c>, oldest first: work only a person can do. They are listed apart in the Inbox
    /// ("For you"), once each, with no triage run and no question; they are in no waiting count.
    /// </summary>
    public async Task<IReadOnlyList<InboxItem>> InboxForYouAsync(ProjectScope scope, CancellationToken ct, string? release = null)
    {
        var items = await scope.CreateList().ListAsync(ct).ConfigureAwait(false);
        return [.. items
            .Where(i => PersonTasks.HasLabel(i.Labels) && ReleaseCatalog.Matches(release, i.Release))
            .Select(i => new InboxItem(InboxKinds.ForYou, i.Id, i.Title, scope.LocalTasks is { } local && LocalTaskService.TryParseNumber(i.Id, out var number) && local.Get(number) is { } task ? task.CreatedAt : DateTimeOffset.UtcNow, null, null))
            .OrderBy(i => i.CreatedAt)];
    }

    /// <summary>The signal items of the Inbox, newest first, in the selected release (see <see cref="SignalItems"/>).</summary>
    public async Task<IReadOnlyList<InboxItem>> InboxSignalsAsync(ProjectScope scope, CancellationToken ct, string? release = null)
    {
        var entries = (await scope.CreateList().ListAsync(ct).ConfigureAwait(false)).ToDictionary(e => e.Id, StringComparer.Ordinal);
        return [.. SignalItems(scope, entries, DateTimeOffset.UtcNow).Where(i => ReleaseCatalog.Matches(release, entries[i.Id].Release))];
    }

    /// <summary>
    /// One item per task that runs in the pool (in the pool list, open, not parked, not merged since the signal), built
    /// from its newest signal of the last 24 hours that is not dismissed. The Inbox and the pool status count both use
    /// this. <paramref name="entries"/> are the open tasks.
    /// </summary>
    internal static IReadOnlyList<InboxItem> SignalItems(ProjectScope scope, IReadOnlyDictionary<string, WorkItemListEntry> entries, DateTimeOffset now)
    {
        var events = new PoolRunEventStore(scope.Workspace, scope.Project.Key);
        var signals = TaskSignal.Since(events, now.AddHours(-24));
        if (signals.Count == 0)
        {
            return [];
        }

        var running = scope.Pool.List().Select(e => e.WorkItemId).Where(entries.ContainsKey).ToHashSet(StringComparer.Ordinal);
        running.ExceptWith(new PoolStateStore(scope.Workspace, scope.Project.Key).Parked().Select(p => p.WorkItemId));
        var merges = events.OfKind(PoolRunEvent.TaskMerged);
        var current = signals.Where(s => running.Contains(s.TaskId) && !merges.Any(m => m.TaskId == s.TaskId && m.At >= s.At)).ToList();
        var dismissals = new InboxSignalDismissals(scope.Workspace, scope.Project.Key).List();
        return [.. TaskSignalInbox.Newest(current, dismissals).Select(s =>
            new InboxItem(InboxKinds.Signal, s.TaskId, $"Task #{s.TaskId}: {TaskSignalKinds.Words(s.Kind)}", s.At, null, null)
            {
                Signal = PoolTaskSignalView.Of(s),
            })];
    }

    /// <summary>Hides the signal of this (task, kind, head) for good, and the older signals of the task. Asking again is fine.</summary>
    public void DismissSignal(ProjectScope scope, string id, string? kind, string? head)
    {
        if (!ProjectPaths.IsValidId(id))
        {
            throw new ArgumentException(ProjectPaths.InvalidIdMessage(id));
        }

        if (string.IsNullOrWhiteSpace(kind))
        {
            throw new ArgumentException("Say which kind of signal to dismiss.");
        }

        var events = new PoolRunEventStore(scope.Workspace, scope.Project.Key);
        var signalAt = TaskSignal.Since(events, DateTimeOffset.MinValue)
            .Where(s => s.TaskId == id && s.Kind == kind && (s.Head ?? string.Empty) == (head ?? string.Empty))
            .Max(s => (DateTimeOffset?)s.At);
        new InboxSignalDismissals(scope.Workspace, scope.Project.Key).Add(id, kind, head, signalAt, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// The Inbox question of an open process-improvement task outside the pool: the last line of its text that ends with a
    /// question mark. Null for a task that is not local or already has a person's answer.
    /// </summary>
    private static InboxItem? ProcessImprovementQuestion(ProjectScope scope, WorkItemListEntry i)
    {
        if (scope.LocalTasks is not { } tasks || !LocalTaskService.TryParseNumber(i.Id, out var number) || tasks.Get(number) is not { } task
            || task.Body.Contains(AnswerHeading, StringComparison.Ordinal) || IsPersonLed(i.Labels, task.Body))
        {
            return null;
        }

        var text = task.Body.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.EndsWith('?'))
            ?? "Should this process improvement go into the pool?";
        var needs = new NeedsHumanItem(i.Id, i.Title, text, false, true);
        return new InboxItem(InboxKinds.Question, i.Id, i.Title, task.CreatedAt, null, needs);
    }

    /// <summary>A task a person builds: it has the <c>person</c> label, or a line of its text says not to add it to the pool.</summary>
    public static bool IsPersonLed(IReadOnlyList<string>? labels, string body) => ProcessImprovementReview.IsPersonLed(labels, body);

    private static string? ApprovalAdvice(ProjectScope scope, string workItemId) =>
        ProjectPaths.IsValidId(workItemId)
            ? GateReportApproval.ReadLine(ProjectPaths.RunFolder(scope.Project.RepositoryFolder, workItemId, scope.DataFolder))
            : null;

    // A question about a task that was checked as already done becomes an item that offers to close it.
    private static InboxItem Checked(PoolStateStore store, InboxItem item) =>
        item.ParkReason?.StartsWith(ParkTexts.AlreadyDonePrefix, StringComparison.Ordinal) == true && store.ParkReview(item.Id).DoneProven is { } proven
            ? item with { Kind = InboxKinds.Done, Proven = proven }
            : item;

    /// <summary>
    /// The title of the one Inbox item of a pause the pool set itself. A usage limit names its reset time, and says
    /// the pool starts again by itself only when that start is scheduled (D-062).
    /// </summary>
    public static string PausedTitle(PoolPause pause, TimeZoneInfo? zone = null)
    {
        if (pause is not { IsUsageLimit: true, RetryAt: { } retry })
        {
            return "The pool is paused";
        }

        var until = $"The Claude Code account is out of usage until {PoolPause.ResetTime(retry, zone ?? TimeZoneInfo.Local)}.";
        return until + (pause.RestartScheduled ? " The pool is paused and starts again by itself." : " The pool is paused.");
    }

    /// <summary>
    /// What the pool master answered, newest first, without the answers a person undid. By default only today (since
    /// local midnight); with <paramref name="all"/> the last 200 decisions, so an older answer can still be undone
    /// (the Pool page's tables are gone, #613). The Inbox shows them next to what waits for you, each with Undo.
    /// </summary>
    public async Task<IReadOnlyList<InboxAnsweredItem>> InboxAnsweredAsync(ProjectScope scope, CancellationToken ct, bool all = false)
    {
        var since = all ? DateTimeOffset.MinValue : new DateTimeOffset(DateTime.Today);
        var decisions = new PoolStateStore(scope.Workspace, scope.Project.Key).Decisions(200)
            .Where(d => d.RevertedAt is null && d.CreatedAt >= since)
            .ToList();
        if (decisions.Count == 0)
        {
            return [];
        }

        var items = await scope.CreateList().ListAsync(ct).ConfigureAwait(false);
        var titles = items.ToDictionary(i => i.Id, i => i.Title, StringComparer.Ordinal);
        return [.. decisions
            .OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id)
            .Select(d => new InboxAnsweredItem(d.Id, d.WorkItemId, titles.GetValueOrDefault(d.WorkItemId, d.WorkItemId), d.Kind, d.Question, d.Answer, d.Reason, d.CreatedAt, d.OutsidePool))];
    }

    private static NeedsHumanItem Needs(ProjectScope scope, WorkItemListEntry i)
    {
        var triage = i.Triage!;
        var q = TriageQuestion.Resolve(triage.Reason, triage.Options, triage.Recommended);
        return new NeedsHumanItem(i.Id, i.Title, q.Text, triage.Stale, scope.LocalTasks is not null, AnswerOf(scope, i.Id), q.Options, q.Recommended, triage.Reason, i.InPool, triage.OptionActions)
        {
            AskedAgain = triage.Stale ? null : AskedAgainOf(scope, i.Id, triage.Reason, q.Options),
            TrackerUrl = scope.LocalTasks is null && !string.IsNullOrEmpty(i.Url) ? i.Url : null,
        };
    }

    /// <summary>
    /// The answer of an earlier question on the task that this (fresh) question repeats, when it was given in the last
    /// 7 days. The answered question that is open now is the newest history entry, so only older ones count.
    /// </summary>
    private static AskedAgainView? AskedAgainOf(ProjectScope scope, string id, string reason, IReadOnlyList<string> options)
    {
        var answered = EarlierAnswers.Answered(TaskQuestions.For(scope, id));
        return EarlierAnswers.Match(reason, options, answered, DateTimeOffset.UtcNow - EarlierAnswers.AskedAgainWindow) is { } earlier
            ? new AskedAgainView(earlier.Answer!, earlier.AnsweredAt!.Value)
            : null;
    }

    /// <summary>
    /// Saves the answer, puts the task in the pool and starts its triage again. When another triage is running the
    /// answer and the pool entry are still kept and <see cref="AnswerContinueView.Note"/> says to triage it next.
    /// </summary>
    public async Task<AnswerContinueView> AnswerAndContinueAsync(ProjectScope scope, int number, string answer, CancellationToken ct, int? option = null)
    {
        Answer(scope, number, answer);
        var id = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        // A person puts the task back: an old park goes, and what the re-check remembered about it goes with it.
        new PoolStateStore(scope.Workspace, scope.Project.Key).Unpark(id);
        if (option is { } picked && await PickedActionAsync(scope, number, picked, ct).ConfigureAwait(false) is { } chosen && OptionAction.Ends(chosen.Action))
        {
            // The option ends the task (D-069): close it, take it out of the pool and do not triage it again.
            var tasks = Local(scope);
            if (chosen.Action == OptionAction.CloseAndFollowUp)
            {
                // An option that names a related project proposes the task for that project; otherwise it is a task for a person here.
                if (!TryAddRelatedFollowUp(scope, number, chosen.Text, chosen.Project))
                {
                    tasks.Add(chosen.Text, $"Follow-up of task #{number}: {chosen.Text}", [OptionAction.PersonLabel], Author());
                }
            }

            tasks.Close(number, Author());
            scope.Pool.Remove(id);
            return new AnswerContinueView(await DetailAsync(scope, number, ct).ConfigureAwait(false), false, null, null);
        }

        scope.Pool.Add(id);
        JobRecord? job = null;
        string? note = null;
        try { job = StartTriage(scope, id); }
        catch (ConflictException e) { note = e.Message; }
        return new AnswerContinueView(await DetailAsync(scope, number, ct).ConfigureAwait(false), true, job, note);
    }

    /// <summary>
    /// Creates the follow-up as a task of the related project <paramref name="project"/> (a line names the original task).
    /// False when the option names no project, the project is not in this project's <c>related</c> list, or it keeps its tasks in a tracker.
    /// </summary>
    private static bool TryAddRelatedFollowUp(ProjectScope scope, int number, string text, string? project)
    {
        if (string.IsNullOrWhiteSpace(project)
            || !scope.Settings.Read().Config.Related.Any(r => string.Equals(r.Project, project, StringComparison.Ordinal))
            || new ProjectRegistry(scope.Workspace).Get(project) is not { TaskSource: ProjectRegistry.LocalSource } target)
        {
            return false;
        }

        new LocalTaskService(scope.Workspace, target.Key).Add(
            text, $"Proposed by task #{number} of project {scope.Project.Key}: {text}", null, Author());
        return true;
    }

    /// <summary>The text, action and related project (null for none) of option <paramref name="number1"/> (1-based) of the task's stored question, or null.</summary>
    private static async Task<(string Text, string Action, string? Project)?> PickedActionAsync(ProjectScope scope, int number, int number1, CancellationToken ct)
    {
        var task = Local(scope).Get(number);
        var summary = task is null ? null : await WorkItemListService.SummarizeAsync(scope.Triage, LocalTaskWorkItemSource.ToItem(task), ct).ConfigureAwait(false);
        // The answer was just saved, so the stored triage is stale; the options it offered are still the ones the person saw.
        if (summary is not { Label: "needs-human" })
        {
            return null;
        }

        var q = TriageQuestion.Resolve(summary.Reason, summary.Options, summary.Recommended);
        return number1 >= 1 && number1 <= q.Options.Count ? (q.Options[number1 - 1], OptionAction.For(summary.OptionActions, number1 - 1), ProjectOf(summary.OptionProjects, number1 - 1)) : null;
    }

    private static string? ProjectOf(IReadOnlyList<string>? projects, int index) =>
        projects is not null && index >= 0 && index < projects.Count && projects[index].Length > 0 ? projects[index] : null;

    /// <summary>The last answer a person gave on the task (the section <see cref="Answer"/> appends), or null.</summary>
    private static string? AnswerOf(ProjectScope scope, string id)
    {
        if (scope.LocalTasks is not { } tasks || !LocalTaskService.TryParseNumber(id, out var number) || tasks.Get(number) is not { } task)
        {
            return null;
        }

        var at = task.Body.LastIndexOf(AnswerHeading, StringComparison.Ordinal);
        return at < 0 ? null : task.Body[(at + AnswerHeading.Length)..].Trim();
    }

    /// <summary>
    /// Stores a person's answer on the task: as a comment, and as a section of the text so that the next
    /// triage reads it (the changed text also marks the old triage stale).
    /// </summary>
    public void Answer(ProjectScope scope, int number, string answer)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            throw new ArgumentException("Write the answer first.");
        }

        var tasks = Local(scope);
        var task = tasks.Get(number) ?? throw new NotFoundException($"There is no task {number}.");
        var text = answer.Trim();
        tasks.Comment(number, "Answer to the triage question:\n\n" + text, Author());
        tasks.Update(number, null, task.Body.TrimEnd() + "\n\n## Answer from a person\n\n" + text + "\n", Author());
    }

    internal static void RequireIdle(ProjectScope scope)
    {
        if (scope.Lock.Holder(scope.Project.Key) is { } held)
        {
            throw new ConflictException($"A run is already active in this project ({held.Owner}, process {held.Pid}). Wait for it to end.");
        }
    }

    private static LocalTaskService Local(ProjectScope scope) =>
        scope.LocalTasks ?? throw new ConflictException(scope.LegacyTaskFiles
            ? "This project still has task files. Run 'autopilot task import-files' to move them into the workspace."
            : "The tasks of this project live in its tracker; change them there.");

    private static string Author() => LocalTaskService.DefaultAuthor();
}

/// <summary>The read-only summary of a pool run for one task group (task 269).</summary>
public sealed record GroupSummaryView(
    int GroupId, string Title, int TaskCount, int OpenCount, int DoneCount, int ToAddCount, int EstimatedAgentRuns,
    string? IntegrationBranch, GroupPoolSettingsView Settings)
{
    /// <summary>Why a run would start nothing (no tasks, or all done); null when there is something to run.</summary>
    public string? Message { get; init; }
}

public sealed record GroupPoolSettingsView(
    int Concurrency, int Retries, string Overlap, bool Unattended, string? Model, string? Effort,
    int? MaxAgentRuns, int StopAtUsagePercent, bool IntegrationEnabled, string BaseBranch);

/// <summary>A pool task. <c>Started</c>: its pipeline has started, so the pool takes it before tasks that have not (ADR 0075).</summary>
public sealed record PoolItemView(string Id, string Title, int Position, string? Triage, string? Risk, bool Stale, bool Started = false);

public sealed record SchedulePlanView(string ProjectKey, string JobName, string AtTime, int? Limit, string Command, string Scheduler, string Summary, IReadOnlyList<PoolItemView> Items)
{
    public string? Date { get; init; }

    public string Repeat { get; init; } = "daily";

    public string? Until { get; init; }

    public bool Unattended { get; init; }

    public string When { get; init; } = string.Empty;

    /// <summary>The time zone the times are in, shown so nobody guesses.</summary>
    public string TimeZone { get; init; } = string.Empty;

    public int Concurrency { get; init; } = 1;

    public double? StopAtUsagePercent { get; init; }
}

public sealed record ScheduleView(bool Set, bool InstalledInOs, SchedulePlanView? Plan)
{
    public DateTimeOffset? Next { get; init; }

    public DateTimeOffset? LastStartedAt { get; init; }

    public string? Note { get; init; }
}

/// <summary>The pool settings the Pool page edits. Null means "leave as it is".</summary>
public sealed record PoolSettingsBody(bool? Unattended, int? Concurrency, bool? MasterEnabled, bool? IntegrationEnabled, int? MaxAgentRuns, int? StopAtUsagePercent)
{
    /// <summary>pool.selfCheckMinutes: how often Autopilot mode checks the pool, 5 or more. Null leaves it as it is.</summary>
    public int? SelfCheckMinutes { get; init; }

    /// <summary>pool.taskSignalNoCommitHours: after how many hours without a commit a running task gets a task signal, 1 or more. Null leaves it as it is.</summary>
    public int? TaskSignalNoCommitHours { get; init; }

    /// <summary>off, serial-list or strict. Null leaves it as it is.</summary>
    public string? Overlap { get; init; }

    /// <summary>The hot files of the serial-list mode. Null leaves them as they are; an empty list clears them.</summary>
    public IReadOnlyList<string>? SerialPaths { get; init; }
}

public sealed record PoolSettingsView(
    bool Unattended, int Concurrency, int MaxConcurrency, bool MasterEnabled, bool IntegrationEnabled,
    int? MaxAgentRuns, int StopAtUsagePercent, IReadOnlyList<string> AlwaysAsk, int Retries)
{
    public string Overlap { get; init; } = Autopilot.Core.Config.PoolOverlapModes.Off;

    public IReadOnlyList<string> SerialPaths { get; init; } = [];

    /// <summary>pool.selfCheckMinutes: how often Autopilot mode checks the pool.</summary>
    public int SelfCheckMinutes { get; init; } = Autopilot.Core.Config.PoolConfig.DefaultSelfCheckMinutes;

    /// <summary>pool.taskSignalNoCommitHours: hours without a commit before a running task gets a task signal.</summary>
    public int TaskSignalNoCommitHours { get; init; } = Autopilot.Core.Config.PoolConfig.DefaultTaskSignalNoCommitHours;

    /// <summary>pool.maxWaitingForYou: no new task starts while this many tasks wait for a person; 0 is off.</summary>
    public int MaxWaitingForYou { get; init; }

    /// <summary>Effective value and source ("pool" or "project") of the five settings a pool override can change.</summary>
    public EffectivePoolSettings? Effective { get; init; }

    /// <summary>The stored pool-level override; null when the project has none.</summary>
    public PoolOverride? Override { get; init; }
}

/// <summary>
/// Autopilot mode of the workspace: the agent answers questions meant for a person, in every project.
/// <c>Source</c> is "workspace", or "project" while only the old per-project key holds it.
/// </summary>
/// <param name="StayHuman">The categories that still wait for a person in at least one project.</param>
public sealed record AutopilotModeView(bool Enabled, string Source, IReadOnlyList<string> StayHuman);

public sealed record AutopilotModeBody(bool? Enabled);

/// <summary>
/// The self-check of Autopilot mode on the Pool page: the latest check (null before the first), when the next is due,
/// and Stale when no check came for two intervals (the pool is probably not running).
/// </summary>
/// <summary>One task signal of the self-check (ADR 0054): the task, what code saw and where the evidence is.</summary>
public sealed record PoolTaskSignalView(string TaskId, string Kind, string Verdict, string? Head, DateTimeOffset At, IReadOnlyList<string> Facts, IReadOnlyList<string> Evidence)
{
    public static PoolTaskSignalView Of(TaskSignal s)
    {
        ArgumentNullException.ThrowIfNull(s);
        return new(s.TaskId, s.Kind, s.Verdict, s.Head, s.At, s.Facts, s.Evidence);
    }
}

public sealed record PoolSelfCheckView(int IntervalMinutes, PoolSelfCheckEntryView? Last, DateTimeOffset? NextAt, bool Stale);

public sealed record PoolSelfCheckEntryView(DateTimeOffset At, string Verdict, string Summary, string? Reason, string? Action);

/// <summary>The pool-level override to store. A null field clears that field's override.</summary>
public sealed record PoolOverrideBody(bool? Unattended, int? Concurrency, bool? MasterEnabled, int? BudgetStopPercent, bool? IntegrationEnabled);

/// <param name="Since">When the task started (its total start).</param>
/// <param name="Stage">What the task does now (triage, build, review round N, approve, merging); null when unknown.</param>
/// <param name="Attempt">The attempt number; null when unknown.</param>
/// <param name="StageSince">When the stage began; null when unknown.</param>
/// <param name="StepText">What the running slot does now, e.g. "gate: test, 42 min (timeout 120 min)" (task 919); null when it has no stage.</param>
public sealed record PoolSlotView(string Id, string Title, string State, string? Detail, DateTimeOffset Since, string? Stage = null, int? Attempt = null, DateTimeOffset? StageSince = null, string? StepText = null);

/// <summary>A task that ended a moment ago: "merged" or "report" (a research task). Running now keeps it as a done row for a while.</summary>
public sealed record PoolFinishedView(string Id, string Title, string Outcome, DateTimeOffset At)
{
    /// <summary>How long a finished task stays in Running now.</summary>
    public static readonly TimeSpan ShownFor = TimeSpan.FromMinutes(2);

    /// <summary>The tasks of the run that merged or got their report within <see cref="ShownFor"/>, newest first, without the ones running again.</summary>
    public static IReadOnlyList<PoolFinishedView> From(IEnumerable<PoolRunEventRecord> runEvents, IReadOnlySet<string> running, IReadOnlyDictionary<string, string> titles, DateTimeOffset now) =>
        [.. runEvents
            .Where(e => e.TaskId is not null && e.At >= now - ShownFor && e.Event is PoolRunEvent.TaskMerged or PoolRunEvent.ReportReady && !running.Contains(e.TaskId!))
            .GroupBy(e => e.TaskId!, StringComparer.Ordinal)
            .Select(g => g.MaxBy(e => e.At)!)
            .OrderByDescending(e => e.At)
            .Select(e => new PoolFinishedView(e.TaskId!, titles.GetValueOrDefault(e.TaskId!, e.TaskId!), e.Event == PoolRunEvent.ReportReady ? "report" : "merged", e.At))];
}

/// <summary>Tells the UI whether a usage limit pause has a start scheduled, so it promises a restart only then.</summary>
internal static class PoolRestarts
{
    public static async Task<PoolPause?> MarkAsync(ProjectScope scope, PoolPause? pause, CancellationToken ct)
    {
        if (pause is not { Reason: Autopilot.Core.Evals.UsageLimit.Reason })
        {
            return pause;
        }

        try
        {
            return pause with { RestartScheduled = await scope.Schedule.Create().ResumeInstalledAsync(ct).ConfigureAwait(false) };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The scheduler could not be asked: the UI then promises nothing.
            return pause;
        }
    }
}

/// <summary>A project whose pool is paused because of the Claude Code account (usage limit or sign-in).</summary>
public sealed record AccountPauseView(string Key, string Name, PoolPause Pause);

/// <summary>The account pauses the site header shows. It reads only the stored pauses, so the page may ask often.</summary>
internal static class AccountPauses
{
    public static async Task<IReadOnlyList<AccountPauseView>> ListAsync(WebUiOptions options, ProjectScopes scopes, CancellationToken ct)
    {
        var list = new List<AccountPauseView>();
        foreach (var project in new ProjectRegistry(options.Workspace).List())
        {
            if (new PoolStateStore(options.Workspace, project.Key).CurrentPause() is not { AccountProblem: true } stored)
            {
                continue;
            }

            var pause = await PoolRestarts.MarkAsync(scopes.Get(project.Key), stored, ct).ConfigureAwait(false);
            list.Add(new AccountPauseView(project.Key, project.DisplayName, pause!));
        }

        return list;
    }
}

/// <summary>Why the agent of a pool run could not run (the banner of the Pool page).</summary>
public sealed record PoolAgentFailureView(string? TaskId, string Reason, bool SignIn);

public sealed record ReleaseIntegrationView(string Release, IntegrationInfo Integration);

public sealed record PoolStatusView(
    PoolSettingsView Settings,
    IReadOnlyList<PoolSlotView> Slots,
    PoolPause? Pause,
    IReadOnlyList<ParkedTask> Parked,
    IReadOnlyList<PoolDecision> Decisions,
    int RevertedDecisions,
    IntegrationInfo Integration,
    bool Busy)
{
    /// <summary>Answers the master gave in Autopilot mode to questions meant for a person, each with an Undo.</summary>
    public IReadOnlyList<PoolDecision> SelfAnswered { get; init; } = [];

    /// <summary>The self-check of Autopilot mode; null while the mode is off.</summary>
    public PoolSelfCheckView? SelfCheck { get; init; }

    /// <summary>The task signals of the last 24 hours, newest first. They are written in both modes.</summary>
    public IReadOnlyList<PoolTaskSignalView> TaskSignals { get; init; } = [];

    /// <summary>How many signal items the Inbox has without a release filter; the Pool card links to them.</summary>
    public int InboxSignals { get; init; }

    /// <summary>True while a pool run is alive (a fresh heartbeat from a live process, or a live run lock holder).</summary>
    public bool PoolAlive { get; init; } = true;

    /// <summary>Tasks a pool that is not alive left behind in its slots (running or interrupted); 0 while the pool is alive.</summary>
    public int LeftOver { get; init; }

    /// <summary>Set when the latest run ended because the agent could not run: its reason, the task and whether signing in again may fix it.</summary>
    public PoolAgentFailureView? AgentFailure { get; init; }

    /// <summary>The status of the latest pool run (Planned when there is none).</summary>
    public string Status { get; init; } = nameof(PoolRunStatus.Planned);

    /// <summary>The sub-status of the latest pool run ("None" when it has none).</summary>
    public string SubStatus { get; init; } = nameof(PoolRunSubStatus.None);

    public PoolRunProgressView Progress { get; init; } = new(0, 0, 0);

    /// <summary>The events of the latest pool run, in the order they were appended.</summary>
    public IReadOnlyList<PoolTimelineEntryView> Timeline { get; init; } = [];

    /// <summary>The tasks waiting in the pool, each with one readiness word.</summary>
    public IReadOnlyList<PoolQueueTaskView> Queue { get; init; } = [];

    /// <summary>Agent runs the pool started in the last 24 hours, the number the daily limit counts.</summary>
    public int AgentRunsToday { get; init; }

    /// <summary>
    /// Tasks merged by any run when the project has no integration branch (they went into the base branch).
    /// With an integration branch, <see cref="Integration"/> lists the merges since the last final PR instead.
    /// </summary>
    public IReadOnlyList<string> MergedTaskIds { get; init; } = [];

    /// <summary>Tasks that ended in the last two minutes; Running now shows them as done rows.</summary>
    public IReadOnlyList<PoolFinishedView> Finished { get; init; } = [];

    /// <summary>The release the latest run covers: a release name or "none"; null when it has no scope.</summary>
    public string? Release { get; init; }

    /// <summary>The integration branches of the releases that have one; <c>Integration</c> is the project's own.</summary>
    public IReadOnlyList<ReleaseIntegrationView> ReleaseIntegrations { get; init; } = [];

    /// <summary>A warning about how the latest run was started (for example inside an app container); null when there is none.</summary>
    public string? Warning { get; init; }

    /// <summary>Task 916: what differs between the local integration branch and its remote copy (as last fetched); null when they are equal or there is no remote.</summary>
    public string? IntegrationRemote { get; init; }

    /// <summary>Every task that waits (not running, not merged), with whom it waits for (#523), in queue order.</summary>
    public IReadOnlyList<PoolWaitView> Waiting { get; init; } = [];

    /// <summary>How many waiting tasks are in each group; only <c>You</c> needs a person.</summary>
    public PoolWaitCounts WaitCounts { get; init; } = new(0, 0, 0, 0);

    /// <summary>Percent done and the finish estimate (#525).</summary>
    public PoolEstimate? Estimate { get; init; }
}

public sealed record PoolRunProgressView(int Done, int Total, int Parked);

public sealed record PoolTimelineEntryView(DateTimeOffset Time, string Event, string? Detail)
{
    /// <summary>The task the event is about, when it is about one.</summary>
    public string? TaskId { get; init; }
}

/// <summary>Whom one waiting task waits for. Group is "you", "otherTask", "slot" or "pool"; Code is a <see cref="PoolWaitCodes"/> value.</summary>
public sealed record PoolWaitView(string Id, string Group, string Code, string? WaitsFor, string Text)
{
    public static PoolWaitView Of(PoolWaitReason r) => new(r.TaskId, r.Group switch
    {
        PoolWaitGroup.You => "you",
        PoolWaitGroup.OtherTask => "otherTask",
        PoolWaitGroup.Slot => "slot",
        _ => "pool",
    }, r.Code, r.WaitsFor, r.Text);
}

/// <summary>Readiness is one of: ready, needs an answer, not triaged, waits for &lt;id&gt;, parked.</summary>
/// <summary>A queued task. <c>Started</c>: its pipeline has started, so the pool takes it before tasks that have not (ADR 0075).</summary>
public sealed record PoolQueueTaskView(string Id, string Title, string Readiness, bool Started = false);

/// <summary>
/// One task in the pool's task list. <c>Part</c> is "done", "running" or "queue". Done entries fill MergedAt, Result
/// and RunId; running entries fill Stage and Attempt (from the pool slot); queue entries fill Readiness.
/// </summary>
public sealed record PoolTaskEntryView(string Part, string Id, string Title)
{
    public DateTimeOffset? MergedAt { get; init; }

    /// <summary>A short result of the task's latest run (at most <see cref="PoolTaskList.ResultLength"/> characters).</summary>
    public string? Result { get; init; }

    /// <summary>The id of the pool run that merged the task.</summary>
    public string? RunId { get; init; }

    public string? Stage { get; init; }

    public int? Attempt { get; init; }

    public DateTimeOffset? Since { get; init; }

    public string? Readiness { get; init; }

    /// <summary>A queue entry whose pipeline has started: the pool takes it before tasks that have not (ADR 0075).</summary>
    public bool Started { get; init; }
}

/// <summary>Counts of the task list: each part, this run (merged of planned) and all time since the last approved final PR.</summary>
public sealed record PoolTaskCountsView(int Done, int Running, int Queue, int ThisRunMerged, int ThisRunPlanned, int AllTimeMerged);

/// <summary>Done, Running and Queue as one list in the real order. <c>Scope</c> is "run" or "all" (what Done covers).</summary>
public sealed record PoolTasksView(string Scope, string? RunId, IReadOnlyList<PoolTaskEntryView> Tasks, PoolTaskCountsView Counts);

/// <summary>Builds the pool's task list. Pure: no I/O.</summary>
public static class PoolTaskList
{
    public const string ScopeRun = "run";
    public const string ScopeAll = "all";
    public const int ResultLength = 120;

    /// <summary>"run" (the default) or "all"; anything else is an error.</summary>
    public static string ParseScope(string? scope) => scope?.Trim().ToLowerInvariant() switch
    {
        null or "" or ScopeRun => ScopeRun,
        ScopeAll => ScopeAll,
        _ => throw new ArgumentException("The scope must be 'run' or 'all'."),
    };

    /// <param name="merges">The TaskMerged events Done covers, in the order they were appended.</param>
    /// <param name="slots">The pool slots; those in state "running" form the Running part.</param>
    /// <param name="queue">The queue in the pool's planned order, each with its readiness word.</param>
    /// <param name="titles">Task titles by id; a missing one shows the id.</param>
    /// <param name="results">The short result of each task's latest run, by id.</param>
    public static IReadOnlyList<PoolTaskEntryView> Build(
        IEnumerable<PoolRunEventRecord> merges,
        IEnumerable<PoolSlot> slots,
        IEnumerable<PoolQueueTaskView> queue,
        IReadOnlyDictionary<string, string> titles,
        IReadOnlyDictionary<string, string?> results)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<PoolTaskEntryView>();

        // A task merged twice shows once, at its latest merge. Ties keep the order the events were appended.
        var latest = new Dictionary<string, (PoolRunEventRecord Event, int Index)>(StringComparer.Ordinal);
        var index = 0;
        foreach (var m in merges)
        {
            if (m.Event == PoolRunEvent.TaskMerged && m.TaskId is { Length: > 0 } id)
            {
                latest[id] = (m, index);
            }

            index++;
        }

        foreach (var (id, (m, _)) in latest.OrderBy(p => p.Value.Event.At).ThenBy(p => p.Value.Index))
        {
            seen.Add(id);
            list.Add(new PoolTaskEntryView("done", id, titles.GetValueOrDefault(id, id))
            {
                MergedAt = m.At,
                Result = Shorten(results.GetValueOrDefault(id) ?? m.Detail),
                RunId = m.RunId,
            });
        }

        foreach (var s in slots.Where(s => s.State == "running" && !seen.Contains(s.WorkItemId)))
        {
            seen.Add(s.WorkItemId);
            list.Add(new PoolTaskEntryView("running", s.WorkItemId, titles.GetValueOrDefault(s.WorkItemId, s.WorkItemId))
            {
                Stage = s.Stage,
                Attempt = s.Attempt,
                Since = s.StageSince ?? s.Since,
            });
        }

        foreach (var q in queue.Where(q => seen.Add(q.Id)))
        {
            list.Add(new PoolTaskEntryView("queue", q.Id, q.Title) { Readiness = q.Readiness, Started = q.Started });
        }

        return list;
    }

    private static string? Shorten(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var line = text.Trim().Split('\n')[0].Trim();
        return line.Length <= ResultLength ? line : line[..(ResultLength - 1)].TrimEnd() + "…";
    }
}

/// <summary>The pool and its runs: order, remove, run now, run at night.</summary>
public sealed class PoolOperations(WebUiOptions options)
{
    /// <param name="fresh">Drops the cached tracker list first, so the queue shows what the tracker holds now.</param>
    public async Task<IReadOnlyList<PoolItemView>> ListAsync(ProjectScope scope, CancellationToken ct, bool fresh = false, string? release = null)
    {
        if (fresh)
        {
            options.ListCache.Invalidate(scope.Project.Key);
        }

        // ADR 0075: in the order the pool runs them, started tasks first.
        var entries = scope.Pool.RunOrder(new PoolStateStore(scope.Workspace, scope.Project.Key).StartedTasks());
        if (entries.Count == 0)
        {
            return [];
        }

        var titles = (await scope.CreatePageList().ListAsync(ct).ConfigureAwait(false)).ToDictionary(e => e.Id, StringComparer.Ordinal);
        return [.. entries
            .Where(e => ReleaseCatalog.Matches(release, titles.TryGetValue(e.WorkItemId, out var known) ? known.Release : null))
            .Select(e => titles.TryGetValue(e.WorkItemId, out var item)
                ? new PoolItemView(e.WorkItemId, item.Title, e.Position, item.Triage?.Label, item.Triage?.Risk, item.Triage?.Stale ?? false, e.Started)
                : new PoolItemView(e.WorkItemId, "(not open any more)", e.Position, null, null, false, e.Started))];
    }

    public bool Add(ProjectScope scope, string id)
    {
        if (!ProjectPaths.IsValidId(id))
        {
            throw new ArgumentException(ProjectPaths.InvalidIdMessage(id));
        }

        // A task labelled person is for a person: the pool never takes it.
        if (scope.LocalTasks is { } local && LocalTaskService.TryParseNumber(id, out var number) && local.Get(number) is { } task && PersonTasks.HasLabel(task.Labels))
        {
            throw new ConflictException(PersonTasks.Refusal(id));
        }

        return scope.Pool.Add(id);
    }

    public bool Remove(ProjectScope scope, string id) => scope.Pool.Remove(id);

    public bool Move(ProjectScope scope, string id, int position) => scope.Pool.Move(id, position);

    /// <summary>
    /// Starts <c>pool run</c> in the background. The run takes the project lock itself; this only checks it is free.
    /// A paused pool would stop at once, so (D-049): a person pause is refused unless <paramref name="resume"/> lifts it
    /// first ("Resume and run"); a timed pause (a usage limit) is refused until its time, with the time and the reason.
    /// </summary>
    public int RunNow(ProjectScope scope, int? limit, bool resume = false, string? release = null) =>
        Start(scope, limit, resume, null, release: RunScope(scope, release));

    // Task 804: checked before anything starts, so a wrong name starts nothing. Without one, `pool run` takes the current release.
    private static string? RunScope(ProjectScope scope, string? release)
    {
        string? chosen = null;
        if (!string.IsNullOrWhiteSpace(release) && !new Autopilot.Core.Config.ReleaseCatalog(scope.Settings.Read().Config.Releases).TryRunScope(release, out chosen))
        {
            throw new ArgumentException($"\"{release}\" is not a defined release.");
        }

        return chosen;
    }

    /// <summary>
    /// Confirm of the group summary (task 269): adds the open descendant tasks of the group that are not in the pool yet and
    /// starts the pool with the same checks as <see cref="RunNow"/> (idle, pause). Every check runs before the first add, so a
    /// refused run leaves the pool as it was.
    /// </summary>
    public int RunGroup(ProjectScope scope, int groupId, int? limit, bool resume = false, string? release = null)
    {
        var chosen = RunScope(scope, release);
        var (roots, poolId) = GroupTree(scope);
        var group = FindGroup(roots, groupId, poolId) ?? throw new ArgumentException($"Task #{groupId} is not a group.");
        var leaves = GroupSelection.Leaves(group);
        var openLeaves = GroupSelection.OpenLeaves(group);
        // Tasks labelled person are for a person: the run skips them.
        var open = openLeaves.Where(t => !PersonTasks.HasLabel(t.Labels)).Select(poolId).ToList();
        if (open.Count == 0)
        {
            throw new ConflictException(leaves.Count == 0 ? "This group has no tasks. Nothing was started."
                : openLeaves.Count == 0 ? "Every task in this group is done. Nothing was started."
                : "Every open task in this group is labelled person: only a person can do them. Nothing was started.");
        }

        // Autopilot mode: the run first lets the master propose and add depends-on links between these tasks (#823).
        var link = scope.LocalTasks is not null && open.Count > 1 && new PoolStateStore(scope.Workspace, scope.Project.Key).AutopilotMode() == true ? open : null;
        // A run of a named release has the release's own integration branch, so it gets no group branch.
        var named = chosen is not null && chosen != Autopilot.Core.Config.ReleaseCatalog.None;
        return Start(scope, limit, resume, open, named ? null : GroupBranch(scope, groupId), chosen, link);
    }

    /// <summary>The open tasks of a group, by their pool ids, for the link planner. Local projects only: the labels are written into the task.</summary>
    private IReadOnlyList<string> OpenGroupIds(ProjectScope scope, int groupId)
    {
        if (scope.LocalTasks is null)
        {
            throw new ConflictException("Links can be proposed for a project's own task list only; the tasks of this project live in a tracker.");
        }

        var (roots, poolId) = GroupTree(scope);
        var group = FindGroup(roots, groupId, poolId) ?? throw new ArgumentException($"Task #{groupId} is not a group.");
        return [.. GroupSelection.OpenLeaves(group).Select(poolId)];
    }

    /// <summary>
    /// "Propose links" of the group summary (#823): starts one read-only planner run over the open tasks of the group in the
    /// background and returns the token the result is read under. Changes no task.
    /// </summary>
    public object StartLinkPlan(ProjectScope scope, int groupId)
    {
        var ids = OpenGroupIds(scope, groupId);
        if (ids.Count < 2)
        {
            throw new ConflictException("A group needs at least two open tasks to have links between them.");
        }

        var token = LinkPlanStore.NewToken();
        new LinkPlanStore(scope.Workspace, scope.Project.Key).Begin(token);
        List<string> args = [.. options.Program.Arguments, "pool", "link-plan", "--project", scope.Project.Key, "--workspace", scope.Workspace.Root,
            "--ids", string.Join(',', ids), "--token", token];
        options.Launcher.Launch(options.Program.File, args, scope.Project.RepositoryFolder);
        return new { token };
    }

    /// <summary>The state of a planner run: running, done with proposals and refusals, or failed.</summary>
    public LinkPlanResult LinkPlan(ProjectScope scope, int groupId, string token)
    {
        _ = OpenGroupIds(scope, groupId);
        return LinkPlanStore.IsToken(token) ? new LinkPlanStore(scope.Workspace, scope.Project.Key).Read(token) ?? throw new NotFoundException("There is no such planner run.")
            : throw new ArgumentException("Not a link plan token.");
    }

    /// <summary>
    /// Confirm of the proposed links: adds each checked link as a <c>depends-on:N</c> label. The code check runs again against the
    /// labels the tasks have now, so a link that would close a circle is refused and not added.
    /// </summary>
    public async Task<object> ApplyLinksAsync(ProjectScope scope, int groupId, IReadOnlyList<LinkBody>? links, CancellationToken ct)
    {
        var ids = OpenGroupIds(scope, groupId);
        var plan = await new LinkPlanService(scope.LocalTasks!, scope.Triage)
            .Apply((links ?? []).Select(l => new ProposedLink(l.Task ?? string.Empty, l.DependsOn ?? string.Empty, l.Reason ?? string.Empty)), ids, ct).ConfigureAwait(false);
        return new { added = plan.Links, refused = plan.Refused };
    }

    private int Start(ProjectScope scope, int? limit, bool resume, IReadOnlyList<string>? add, string? integrationBranch = null, string? release = null, IReadOnlyList<string>? linkTasks = null)
    {
        if (limit is <= 0)
        {
            throw new ArgumentException("The limit must be greater than 0.");
        }

        if (add is null && scope.Pool.List().Count == 0)
        {
            throw new ConflictException("The pool is empty. Add tasks to it first.");
        }

        TaskOperations.RequireIdle(scope);
        var state = new PoolStateStore(scope.Workspace, scope.Project.Key);
        if (state.CurrentPause() is { } pause)
        {
            if (PoolStateStore.IsPersonPause(pause))
            {
                if (!resume)
                {
                    throw new ConflictException("The pool is paused by a person, so a run would stop at once. Use Resume and run to lift the pause and start.");
                }

                state.Resume();
            }
            else if (pause.RetryAt is { } until && until > DateTimeOffset.UtcNow)
            {
                throw new ConflictException($"Paused until {until.ToLocalTime():HH:mm}: {pause.Reason}");
            }
        }

        foreach (var id in add ?? [])
        {
            scope.Pool.Add(id);   // false when it is already in the pool
        }

        List<string> args = [.. options.Program.Arguments, "pool", "run", "--project", scope.Project.Key, "--workspace", scope.Workspace.Root];
        if (limit is { } n)
        {
            args.AddRange(["--limit", n.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        }

        if (integrationBranch is not null)
        {
            args.AddRange(["--integration-branch", integrationBranch]);
        }

        if (release is not null)
        {
            args.AddRange(["--release", release]);
        }

        if (linkTasks is { Count: > 0 })
        {
            args.AddRange(["--link-tasks", string.Join(',', linkTasks)]);
        }

        return options.Launcher.Launch(options.Program.File, args, scope.Project.RepositoryFolder);
    }

    /// <summary>The integration branch a run of this group uses: the stored one when the project has one, else the group's name. Null when integration is off.</summary>
    private static string? GroupBranch(ProjectScope scope, int groupId)
    {
        var pool = ReadPool(scope);
        return !pool.Integration.Enabled ? null
            : IntegrationService.StoredBranch(scope.Workspace, scope.Project.Key) ?? IntegrationService.GroupBranchName(pool.Integration, groupId, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// What a pool run of one task group would do (task 269, read only): the leaf tasks below it (every depth), how many are
    /// open and done, how many of the open ones the pool would add, the agent runs that takes, the integration branch the
    /// run would use and the pool settings in effect. Changes nothing: no pool entry, no run, no branch.
    /// </summary>
    public GroupSummaryView GroupSummary(ProjectScope scope, int groupId)
    {
        var (roots, poolId) = GroupTree(scope);
        var group = FindGroup(roots, groupId, poolId) ?? throw new ArgumentException($"Task #{groupId} is not a group.");

        var leaves = GroupSelection.Leaves(group);
        var open = GroupSelection.OpenLeaves(group);
        var inPool = scope.Pool.List().Select(e => e.WorkItemId).ToHashSet(StringComparer.Ordinal);
        var toAdd = open.Count(t => !inPool.Contains(poolId(t)));
        var pool = ReadPool(scope);
        var branch = GroupBranch(scope, groupId);

        return new GroupSummaryView(groupId, group.Task.Title, leaves.Count, open.Count, leaves.Count - open.Count, toAdd,
            open.Count * AgentRunsPerTask, branch,
            new GroupPoolSettingsView(pool.Concurrency, pool.OnFailure.Retries, pool.Overlap, pool.Unattended, pool.Model, pool.Effort,
                pool.Budget.MaxAgentRuns, pool.Budget.StopAtUsagePercent, pool.Integration.Enabled, pool.Integration.BaseBranch ?? scope.Settings.Read().Config.BaseBranch))
        {
            Message = open.Count == 0 ? (leaves.Count == 0 ? "This group has no tasks." : "Every task in this group is done.") : null,
        };
    }

    /// <summary>Agent runs one open task takes in a clean pass: the implementer and the reviewer. Retries and the pool master are not counted.</summary>
    public const int AgentRunsPerTask = 2;

    /// <summary>
    /// The task tree a group run reads and how a task is named in the pool: by its number for a local project, by its
    /// tracker id for a tracker project, whose groups are read only but whose open items can run (ADR 0094).
    /// </summary>
    private static (IReadOnlyList<TaskNode> Roots, Func<LocalTask, string> PoolId) GroupTree(ProjectScope scope)
    {
        if (scope.Project.TaskSource != ProjectRegistry.LocalSource)
        {
            return (TaskOperations.TrackerRoots(scope), t => t.ExternalId ?? t.Id);
        }

        var local = scope.LocalTasks ?? throw new ConflictException("The tasks of this project live in a tracker; groups exist only for local tasks.");
        return (local.Tree(), t => t.Id);
    }

    private static TaskNode? FindGroup(IEnumerable<TaskNode> nodes, int id, Func<LocalTask, string> poolId)
    {
        var wanted = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        foreach (var n in nodes)
        {
            if (poolId(n.Task) == wanted)
            {
                return n.IsGroup ? n : null;
            }

            if (FindGroup(n.Children, id, poolId) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    public async Task<SchedulePlanView> PlanAsync(ProjectScope scope, ScheduleBody body, CancellationToken ct)
    {
        var plan = PlanOf(scope, body);
        var pool = ReadPool(scope);
        var summary = plan.ToString() + Environment.NewLine
            + $"  At the start the pool takes up to {plan.Limit?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "all"} task(s), {pool.Concurrency} agent(s) at a time"
            + (plan.Unattended ? ", without a person" : string.Empty)
            + $", and stops at {pool.Budget.StopAtUsagePercent}% of the usage limit when that is known.";
        return View(plan, summary, await ListAsync(scope, ct).ConfigureAwait(false), pool);
    }

    /// <summary>Installs the run. The caller must say it confirmed the plan it was shown. Returns a note when the catch-up job could not be installed.</summary>
    public async Task<string?> SetAsync(ProjectScope scope, ScheduleBody body, CancellationToken ct)
    {
        if (!body.Confirmed)
        {
            throw new ArgumentException("Confirm the plan first.");
        }

        return await scope.Schedule.Create().SetAsync(PlanOf(scope, body), ct).ConfigureAwait(false);
    }

    public async Task<ScheduleView> ShowAsync(ProjectScope scope, CancellationToken ct, string? note = null)
    {
        var state = await scope.Schedule.Create().ShowAsync(ct).ConfigureAwait(false);
        if (state is null)
        {
            return new ScheduleView(false, false, null);
        }

        var p = state.Plan;
        return new ScheduleView(true, state.InstalledInOs, View(p, p.ToString(), [], ReadPool(scope))) { Next = state.Next, LastStartedAt = state.LastStartedAt, Note = note };
    }

    public Task<bool> RemoveScheduleAsync(ProjectScope scope, CancellationToken ct) => scope.Schedule.Create().RemoveAsync(ct);

    private static SchedulePlanView View(SchedulePlan p, string summary, IReadOnlyList<PoolItemView> items, Autopilot.Core.Config.PoolConfig pool) =>
        new(p.ProjectKey, p.JobName, p.AtTime, p.Limit, p.Command, p.SchedulerDescription, summary, items)
        {
            Date = p.Date,
            Repeat = p.Repeat,
            Until = p.Until,
            Unattended = p.Unattended,
            When = p.When,
            TimeZone = TimeZoneInfo.Local.Id + " (UTC" + (TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.UtcNow) is var o && o >= TimeSpan.Zero ? "+" : "-") + o.ToString(@"hh\:mm") + ")",
            Concurrency = pool.Concurrency,
            StopAtUsagePercent = pool.Budget.StopAtUsagePercent,
        };

    private static SchedulePlan PlanOf(ProjectScope scope, ScheduleBody body)
    {
        var service = scope.Schedule.Create();
        var unattended = body.Unattended ?? ReadPool(scope).Unattended;
        var at = body.At ?? string.Empty;
        return at.Contains(' ', StringComparison.Ordinal) || body.Repeat is not null || body.Until is not null || unattended
            ? service.Plan(new ScheduleRequest(at, body.Repeat, body.Until, body.Limit, unattended), scope.ProgramCommandLine())
            : service.Plan(at, body.Limit, scope.ProgramCommandLine());
    }

    // ---------- unattended pool: settings, decisions, parked tasks, integration ----------

    private static Autopilot.Core.Config.PoolConfig ReadPool(ProjectScope scope) => scope.Settings.Read().Config.Pool;

    public async Task<PoolStatusView> StatusAsync(ProjectScope scope, CancellationToken ct)
    {
        var view = scope.Settings.Read();
        var pool = view.Config.Pool;
        var state = new PoolStateStore(scope.Workspace, scope.Project.Key);

        // A run that was killed leaves its slots 'working': a run with no sign of life for a few minutes is dead.
        state.ReleaseDead(DateTimeOffset.UtcNow, PoolStateStore.DefaultStaleAfter, scope.Options.IsProcessAlive ?? ProjectRunLock.IsAlive, Environment.ProcessId);
        var entries = (await scope.CreatePageList().ListAsync(ct).ConfigureAwait(false)).ToDictionary(e => e.Id, StringComparer.Ordinal);
        var titles = entries.ToDictionary(e => e.Key, e => e.Value.Title, StringComparer.Ordinal);
        var integrationService = Integration(scope, view.Config);
        var integration = integrationService.Info();
        IntegrationRemoteState? remoteState = null;
        var events = new PoolRunEventStore(scope.Workspace, scope.Project.Key);
        var runId = events.LatestRunId();
        var runEvents = runId is null ? [] : events.Read(runId);
        try
        {
            // #493: the warning is for the branch the latest run uses (its release's), not for another one.
            var runRelease = runEvents.FirstOrDefault(e => e.Event == PoolRunEvent.Start)?.Detail;
            var releaseBranch = IntegrationService.StoredReleases(scope.Workspace, scope.Project.Key).Any(r => r.Release == runRelease);
            remoteState = await (releaseBranch ? Integration(scope, view.Config, runRelease) : integrationService).RemoteStateAsync(ct).ConfigureAwait(false);
        }
        catch (Autopilot.Core.Git.GitException)
        {
            // Only a hint on the page: a git problem shows up where git is used.
        }

        var snapshot = PoolRunStatusFolder.Fold(runEvents);

        var parked = state.Parked();
        var queue = QueueOf(scope, state, parked, entries);

        // #575: running slots left behind by a pool that died are not running; the page says they were left over.
        var alive = TaskOperations.PoolAlive(scope, state);
        var allSlots = state.Slots();
        var leftOver = alive ? 0 : allSlots.Count(s => s.State is "running" or "interrupted");
        var slotList = allSlots.Where(s => alive || s.State != "running").ToList();
        var currentPause = await PoolRestarts.MarkAsync(scope, state.CurrentPause(), ct).ConfigureAwait(false);
        var personPause = PersonPauseStatus(currentPause, slotList);
        var now = DateTimeOffset.UtcNow;

        // #523: whom each task waits for. Merged and running tasks do not wait.
        var releases = IntegrationService.StoredReleases(scope.Workspace, scope.Project.Key)
            .Select(r => new ReleaseIntegrationView(r.Release, Integration(scope, view.Config, r.Release).Info())).ToList();
        var merged = integration.Merges.Concat(releases.SelectMany(r => r.Integration.Merges)).Select(m => m.WorkItemId)
            .Concat(integration.Branch is null ? events.MergedTaskIds() : [])
            .Concat(runEvents.Where(e => e.Event == PoolRunEvent.TaskMerged && e.TaskId is not null).Select(e => e.TaskId!))
            .ToHashSet(StringComparer.Ordinal);
        var left = queue.Where(q => !merged.Contains(q.Id)).ToList();
        var masterAnswers = pool.Unattended && pool.Master.Enabled;
        var agentFailures = state.AgentFailures();
        // Task 747: a question the master answers waits for its decision window while the limit is reached.
        var decisionWindow = masterAnswers && !PoolDecisionLimit.HasRoom(state, pool.Master, now)
            ? PoolDecisionLimit.Text(pool.Master, PoolDecisionLimit.FreeAt(state, pool.Master, now), TimeZoneInfo.Local)
            : null;
        var waiting = PoolWaiting.ClassifyQueue(left.Select(q => (q.Id, (string?)q.Readiness)), parked, slotList, currentPause, masterAnswers, agentFailures, decisionWindow);
        var waitCounts = PoolWaiting.Count(waiting);

        // #525: percent done (merged of planned, the bar's numbers) and the finish estimate from the merge rate of this run.
        var start = runEvents.FirstOrDefault(e => e.Event == PoolRunEvent.Start)?.At;
        var estimate = PoolEstimate.Compute(new PoolEstimateInput(
            now,
            start,
            [.. runEvents.Where(e => e.Event == PoolRunEvent.TaskMerged).Select(e => e.At)],
            merged.Count,
            merged.Count + left.Count,
            left.Count - waitCounts.You - waitCounts.Pool,
            waitCounts.You,
            waitCounts.Pool,
            state.AgentRunsInLastDay(now),
            pool.Budget.MaxAgentRuns,
            state.AgentRunTimes(now.AddHours(-3)))
        {
            History = [.. integration.Merges.Select(m => m.MergedAt)],
        });
        return new PoolStatusView(
            SettingsView(scope, pool),
            [.. slotList.Select(s => new PoolSlotView(s.WorkItemId, titles.GetValueOrDefault(s.WorkItemId, s.WorkItemId), s.State, s.State == "waiting" && currentPause is not null && !KeepsOwnWait(s.Detail) ? PoolWaiting.PauseText(currentPause) : s.Detail, s.Since, s.Stage, s.Attempt, s.StageSince, PoolSlotText.Describe(s, now)))],
            currentPause,
            parked,
            state.Decisions(50),
            state.RevertedCount(),
            integration,
            scope.Lock.Holder(scope.Project.Key) is not null)
        {
            SelfAnswered = SelfAnsweredAudit.List(state),
            AgentFailure = snapshot.State.Status == PoolRunStatus.Failed && runEvents.LastOrDefault(e => e.Event == PoolRunEvent.AgentFailed) is { } failed
                ? new PoolAgentFailureView(failed.TaskId, failed.Detail ?? string.Empty, Autopilot.Core.Evals.InfrastructureErrors.IsAccountProblem(failed.Detail))
                : null,
            Status = personPause?.Status ?? snapshot.State.Status.ToString(),
            SubStatus = personPause?.SubStatus ?? snapshot.State.Sub.ToString(),
            Progress = new PoolRunProgressView(snapshot.Progress.Done, snapshot.Progress.Total, snapshot.Progress.Parked),
            Timeline = [.. runEvents.Select(e => new PoolTimelineEntryView(e.At, e.Event.ToString(), e.Event == PoolRunEvent.TaskSignal ? TaskSignal.Parse(e)?.Line ?? e.Detail : e.Detail) { TaskId = e.TaskId })],
            Queue = queue,
            AgentRunsToday = state.AgentRunsInLastDay(DateTimeOffset.UtcNow),
            MergedTaskIds = integration.Branch is null ? events.MergedTaskIds() : [],
            Finished = PoolFinishedView.From(runEvents, slotList.Where(s => s.State == "running").Select(s => s.WorkItemId).ToHashSet(StringComparer.Ordinal), titles, now),
            Release = runEvents.FirstOrDefault(e => e.Event == PoolRunEvent.Start)?.Detail,
            ReleaseIntegrations = releases,
            Warning = RunWarning(runEvents),
            IntegrationRemote = remoteState is { InSync: false } ? remoteState.Message : null,
            SelfCheck = SelfCheckView(pool, state.AutopilotMode(), events, DateTimeOffset.UtcNow, alive, start),
            TaskSignals = TaskSignalViews(events, DateTimeOffset.UtcNow),
            InboxSignals = TaskOperations.SignalItems(scope, entries, DateTimeOffset.UtcNow).Count,
            Waiting = [.. waiting.Select(PoolWaitView.Of)],
            WaitCounts = waitCounts,
            Estimate = estimate,
            PoolAlive = alive,
            LeftOver = leftOver,
        };
    }

    // Task 663: a depends-on or decision-limit wait holds after the pool resumes, so a pause does not replace it.
    private static bool KeepsOwnWait(string? detail) =>
        detail is not null && (detail.StartsWith("waits for task ", StringComparison.Ordinal) || detail.StartsWith(PoolDecisionLimit.WaitPrefix, StringComparison.Ordinal));

    /// <summary>
    /// The queue in the pool's planned order (pool entries in run order, started tasks first as ADR 0075 says, then parked
    /// tasks no longer in it), each with one readiness word.
    /// </summary>
    private static List<PoolQueueTaskView> QueueOf(ProjectScope scope, PoolStateStore state, IReadOnlyList<ParkedTask> parked, IReadOnlyDictionary<string, WorkItemListEntry> entries)
    {
        var parkedIds = parked.Select(p => p.WorkItemId).ToHashSet(StringComparer.Ordinal);
        var started = state.StartedTasks();
        var inPool = scope.Pool.RunOrder(started).Select(e => e.WorkItemId).ToList();
        var ids = inPool.Concat(parkedIds.Where(id => !inPool.Contains(id, StringComparer.Ordinal))).ToList();

        // The task list leaves closed tasks out, so an id without an entry is looked up: a closed task leaves the queue
        // (with a pool event), a missing one stays and says so, and no row shows the bare number as its title (task 655).
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        var dropped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids.Where(id => !entries.ContainsKey(id)))
        {
            if (scope.LocalTasks is null || !LocalTaskService.TryParseNumber(id, out var number))
            {
                continue;
            }

            if (scope.LocalTasks.Get(number) is not { } task)
            {
                titles[id] = $"Task #{id} not found";
            }
            else if (task.Closed)
            {
                dropped.Add(id);
            }
            else
            {
                titles[id] = task.Title;
            }
        }

        if (dropped.Count > 0)
        {
            var events = new PoolRunEventStore(scope.Workspace, scope.Project.Key);
            var runId = events.LatestRunId();
            foreach (var id in dropped)
            {
                scope.Pool.Remove(id);
                state.Unpark(id);
                if (runId is not null)
                {
                    events.Append(runId, PoolRunEvent.TaskDropped, DateTimeOffset.UtcNow, id, "Removed from the pool: the task is closed.");
                }
            }

            parkedIds.ExceptWith(dropped);
        }

        var inPoolSet = inPool.Where(id => !dropped.Contains(id)).ToHashSet(StringComparer.Ordinal);
        return [.. ids.Where(id => !dropped.Contains(id)).Select(id =>
        {
            entries.TryGetValue(id, out var entry);
            return new PoolQueueTaskView(id, entry?.Title ?? titles.GetValueOrDefault(id) ?? id, Readiness(id, entry, parkedIds, inPoolSet), inPoolSet.Contains(id) && started.Contains(id));
        })];
    }

    /// <summary>
    /// Done, Running and Queue as one list (see <see cref="PoolTaskList.Build"/>). Done covers the latest run, or every
    /// run when <paramref name="scopeName"/> is "all". A queue task that waits for a slot says so and why.
    /// </summary>
    public async Task<PoolTasksView> TasksAsync(ProjectScope scope, string? scopeName, CancellationToken ct, string? release = null)
    {
        var which = PoolTaskList.ParseScope(scopeName);
        var state = new PoolStateStore(scope.Workspace, scope.Project.Key);
        state.ReleaseDead(DateTimeOffset.UtcNow, PoolStateStore.DefaultStaleAfter, scope.Options.IsProcessAlive ?? ProjectRunLock.IsAlive, Environment.ProcessId);
        var entries = (await scope.CreatePageList().ListAsync(ct).ConfigureAwait(false)).ToDictionary(e => e.Id, StringComparer.Ordinal);
        var titles = entries.ToDictionary(e => e.Key, e => e.Value.Title, StringComparer.Ordinal);

        var events = new PoolRunEventStore(scope.Workspace, scope.Project.Key);
        var runId = events.LatestRunId();
        var runMerges = (runId is null ? [] : events.Read(runId)).Where(e => e.Event == PoolRunEvent.TaskMerged).ToList();
        var merges = which == PoolTaskList.ScopeAll ? events.OfKind(PoolRunEvent.TaskMerged) : runMerges;

        // #575: running slots left behind by a pool that died are not running.
        var alive = TaskOperations.PoolAlive(scope, state);
        var slots = state.Slots().Where(s => alive || s.State != "running").ToList();
        var slotById = slots.GroupBy(s => s.WorkItemId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var queue = QueueOf(scope, state, state.Parked(), entries).Select(q => slotById.GetValueOrDefault(q.Id) switch
        {
            { State: "waiting" } s => q with { Readiness = string.IsNullOrWhiteSpace(s.Detail) ? "waiting for a slot" : "waiting for a slot: " + s.Detail },
            { State: "interrupted" } => q with { Readiness = "interrupted" },
            _ => q,
        }).ToList();

        var results = scope.Runs.LastRuns().ToDictionary(r => r.Key, r => r.Value.Message, StringComparer.Ordinal);
        var tasks = PoolTaskList.Build(merges, slots, queue, titles, results);

        // This run: its merged tasks of everything it plans (merged, running and still queued), each task once.
        var thisRun = which == PoolTaskList.ScopeRun ? tasks : PoolTaskList.Build(runMerges, slots, queue, titles, results);
        // The release selection narrows what is listed and counted. A task that is not open any more has no readable release,
        // so it shows under "All releases" only.
        if (!string.IsNullOrWhiteSpace(release) && !string.Equals(release, ReleaseCatalog.All, StringComparison.OrdinalIgnoreCase))
        {
            bool Shown(PoolTaskEntryView t) => entries.TryGetValue(t.Id, out var e) && ReleaseCatalog.Matches(release, e.Release);
            tasks = [.. tasks.Where(Shown)];
            thisRun = [.. thisRun.Where(Shown)];
        }

        var counts = new PoolTaskCountsView(
            tasks.Count(t => t.Part == "done"),
            tasks.Count(t => t.Part == "running"),
            tasks.Count(t => t.Part == "queue"),
            thisRun.Count(t => t.Part == "done"),
            thisRun.Count,
            events.MergedTaskIds().Count);
        return new PoolTasksView(which, runId, tasks, counts);
    }

    /// <summary>The task signals of the pool status: those of the last 24 hours, newest first.</summary>
    public static IReadOnlyList<PoolTaskSignalView> TaskSignalViews(PoolRunEventStore events, DateTimeOffset now) =>
        [.. TaskSignal.Since(events, now.AddHours(-24)).Reverse().Select(PoolTaskSignalView.Of)];

    /// <summary>The self-check part of the status: null while Autopilot mode is off.</summary>
    public static PoolSelfCheckView? SelfCheckView(Autopilot.Core.Config.PoolConfig pool, bool? workspaceMode, PoolRunEventStore events, DateTimeOffset now, bool poolAlive = false, DateTimeOffset? runStartedAt = null)
    {
        if (!PoolSelfCheck.ModeOn(pool, workspaceMode))
        {
            return null;
        }

        var interval = TimeSpan.FromMinutes(Math.Max(pool.SelfCheckMinutes, Autopilot.Core.Config.PoolConfig.MinSelfCheckMinutes));
        var last = PoolSelfCheck.Latest(events);
        return new PoolSelfCheckView(
            (int)interval.TotalMinutes,
            last is null ? null : new PoolSelfCheckEntryView(last.At, last.Verdict, last.Summary, last.Reason, last.Action),
            last is null ? null : last.At + interval,
            IsStale(last?.At, interval, now, poolAlive, runStartedAt));
    }

    /// <summary>
    /// "No check since then" means the timer is not working. A live pool takes its first check one interval after it
    /// starts, so the time since the last check counts from the later of that check and the start of this run: a pool
    /// that started 10 minutes ago is not stale because the last check is from yesterday (task 613). A pool that is
    /// not running has no timer: its check is stale after two intervals, as before.
    /// </summary>
    public static bool IsStale(DateTimeOffset? lastAt, TimeSpan interval, DateTimeOffset now, bool poolAlive, DateTimeOffset? runStartedAt)
    {
        if (!poolAlive)
        {
            return lastAt is not { } at || now - at > interval * 2;
        }

        var since = lastAt is { } l && runStartedAt is { } r ? (l > r ? l : r) : lastAt ?? runStartedAt;
        return since is { } s && now - s > interval * 2;
    }

    /// <summary>The warning the Pool page status shows for a run: one that started inside an app container. Null otherwise.</summary>
    public static string? RunWarning(IEnumerable<PoolRunEventRecord> runEvents) =>
        runEvents.Any(e => e.Event == PoolRunEvent.AppContainerWarning) ? Autopilot.Core.Process.AppContainer.PoolStatus : null;

    private static string Readiness(string id, WorkItemListEntry? entry, IReadOnlySet<string> parked, IReadOnlySet<string> inPool)
    {
        if (parked.Contains(id))
        {
            return "parked";
        }

        if (entry?.Triage is not { } triage)
        {
            return "not triaged";
        }

        if (string.Equals(triage.Label, "needs-human", StringComparison.Ordinal))
        {
            return "needs an answer";
        }

        var waitsFor = PoolTaskHints.DependenciesFrom(entry.Labels ?? []).FirstOrDefault(d => d != id && inPool.Contains(d));
        return waitsFor is null ? "ready" : "waits for " + waitsFor;
    }

    public PoolSettingsView SaveSettings(ProjectScope scope, PoolSettingsBody body)
    {
        var pool = new System.Text.Json.Nodes.JsonObject();
        if (body.Unattended is { } u) { pool["unattended"] = u; }
        if (body.Concurrency is { } c) { pool["concurrency"] = c; }
        if (body.MasterEnabled is { } m) { pool["master"] = new System.Text.Json.Nodes.JsonObject { ["enabled"] = m }; }
        if (body.IntegrationEnabled is { } i) { pool["integration"] = new System.Text.Json.Nodes.JsonObject { ["enabled"] = i }; }
        if (body.Overlap is { } overlap)
        {
            if (!Autopilot.Core.Config.PoolOverlapModes.All.Contains(overlap, StringComparer.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Overlap must be one of: {string.Join(", ", Autopilot.Core.Config.PoolOverlapModes.All)}.");
            }

            pool["overlap"] = overlap.ToLowerInvariant();
        }

        if (body.SelfCheckMinutes is { } minutes)
        {
            if (minutes < Autopilot.Core.Config.PoolConfig.MinSelfCheckMinutes)
            {
                throw new ArgumentException($"The self-check runs every {Autopilot.Core.Config.PoolConfig.MinSelfCheckMinutes} minutes or more.");
            }

            pool["selfCheckMinutes"] = minutes;
        }

        if (body.TaskSignalNoCommitHours is { } quietHours)
        {
            if (quietHours < Autopilot.Core.Config.PoolConfig.MinTaskSignalNoCommitHours)
            {
                throw new ArgumentException($"A task signal for no new commit needs {Autopilot.Core.Config.PoolConfig.MinTaskSignalNoCommitHours} hour or more.");
            }

            pool["taskSignalNoCommitHours"] = quietHours;
        }

        if (body.SerialPaths is { } serial)
        {
            var array = new System.Text.Json.Nodes.JsonArray();
            foreach (var path in serial.Select(p => p.Trim()).Where(p => p.Length > 0))
            {
                array.Add(path);
            }

            pool["serialPaths"] = array;
        }

        var budget = new System.Text.Json.Nodes.JsonObject();
        // 0 means "no limit": the key is stored as null, which is how the file says it.
        if (body.MaxAgentRuns is { } r) { budget["maxAgentRuns"] = r == 0 ? null : r; }
        if (body.StopAtUsagePercent is { } s) { budget["stopAtUsagePercent"] = s; }
        if (budget.Count > 0) { pool["budget"] = budget; }
        var saved = pool.Count == 0 ? scope.Settings.Read() : scope.Settings.Save(new System.Text.Json.Nodes.JsonObject { ["pool"] = pool });
        return SettingsView(scope, saved.Config.Pool);
    }

    /// <summary>Stores the pool-level override (a null field is cleared) and returns the settings with their sources.</summary>
    public PoolSettingsView SaveOverride(ProjectScope scope, PoolOverrideBody body)
    {
        var state = new PoolStateStore(scope.Workspace, scope.Project.Key);
        if (body.Concurrency is { } c && (c < 1 || c > Autopilot.Core.Config.PoolConfig.MaxConcurrency))
        {
            throw new ArgumentException($"Concurrency must be 1 to {Autopilot.Core.Config.PoolConfig.MaxConcurrency}.");
        }

        if (body.BudgetStopPercent is { } b && (b < 1 || b > 100))
        {
            throw new ArgumentException("The budget stop percent must be 1 to 100.");
        }

        // The body has no stayHuman field: the stored one stays as it is.
        state.SetOverride(new PoolOverride(body.Unattended, body.Concurrency, body.MasterEnabled, body.BudgetStopPercent, body.IntegrationEnabled,
            state.Override()?.StayHuman));
        return SettingsView(scope, ReadPool(scope));
    }

    public PoolSettingsView ClearOverride(ProjectScope scope)
    {
        new PoolStateStore(scope.Workspace, scope.Project.Key).ClearOverride();
        return SettingsView(scope, ReadPool(scope));
    }

    private static PoolSettingsView SettingsView(ProjectScope scope, Autopilot.Core.Config.PoolConfig p)
    {
        var overrides = new PoolStateStore(scope.Workspace, scope.Project.Key).Override();
        var effective = PoolSettingsResolver.Resolve(p, overrides, new WorkspaceSettings(scope.Workspace).AutopilotModeValue());
        return new PoolSettingsView(effective.Unattended.Value, effective.Concurrency.Value, Autopilot.Core.Config.PoolConfig.MaxConcurrency,
            effective.MasterEnabled.Value, effective.IntegrationEnabled.Value,
            p.Budget.MaxAgentRuns, effective.BudgetStopPercent.Value, p.AlwaysAsk, p.OnFailure.Retries)
        {
            Overlap = p.Overlap,
            SerialPaths = p.SerialPaths,
            SelfCheckMinutes = p.SelfCheckMinutes,
            TaskSignalNoCommitHours = p.TaskSignalNoCommitHours,
            MaxWaitingForYou = p.MaxWaitingForYou,
            Effective = effective,
            Override = overrides,
        };
    }

    /// <summary>Undoes a decision of the pool master: its answer leaves the task, the task goes back in the pool.</summary>
    public bool RevertDecision(ProjectScope scope, long id) =>
        SelfAnsweredAudit.Undo(new PoolStateStore(scope.Workspace, scope.Project.Key), scope.Pool, scope.LocalTasks, id, LocalTaskService.DefaultAuthor(), DateTimeOffset.UtcNow, scope.Triage);

    public bool Unpark(ProjectScope scope, string id)
    {
        var removed = new PoolStateStore(scope.Workspace, scope.Project.Key).Unpark(id);
        if (removed)
        {
            scope.Pool.Add(id);
        }

        return removed;
    }

    /// <summary>Retry with a note: the note is a comment, the task gets fresh retries and goes back in the pool (D-069).</summary>
    public bool RetryParked(ProjectScope scope, string id, string? note, bool byMaster = false, string? reason = null) =>
        End(scope, id, (tasks, state, number) => ParkedEndings.RetryWithNote(tasks, state, scope.Pool, number, note ?? string.Empty, LocalTaskService.DefaultAuthor(), Actor(byMaster), reason));

    /// <summary>Closes a parked task: as done, or as not needed. The card leaves the Inbox.</summary>
    public bool CloseParked(ProjectScope scope, string id, bool done, bool byMaster = false, string? reason = null) =>
        End(scope, id, (tasks, state, number) => ParkedEndings.Close(tasks, state, scope.Pool, number, done, LocalTaskService.DefaultAuthor(), Actor(byMaster), reason));

    /// <summary>A person takes the task: it leaves the pool and gets the label person. Only a person; the master cannot.</summary>
    public bool TakeParked(ProjectScope scope, string id) =>
        End(scope, id, (tasks, state, number) => ParkedEndings.TakeIt(tasks, state, scope.Pool, number, LocalTaskService.DefaultAuthor()));

    private static EndingActor Actor(bool byMaster) => byMaster ? EndingActor.Master : EndingActor.Person;

    private static bool End(ProjectScope scope, string id, Action<LocalTaskService, PoolStateStore, int> ending)
    {
        var tasks = scope.LocalTasks ?? throw new ConflictException("The tasks of this project live in its tracker; end the task there.");
        if (!LocalTaskService.TryParseNumber(id, out var number) || tasks.Get(number) is null)
        {
            throw new NotFoundException($"There is no task {id}.");
        }

        var state = new PoolStateStore(scope.Workspace, scope.Project.Key);
        if (!state.Parked().Any(p => p.WorkItemId == id))
        {
            return false;
        }

        ending(tasks, state, number);
        return true;
    }

    /// <summary>Puts an interrupted task back: its slot goes away and the task is queued again. False, and nothing changes, when the slot is missing or not interrupted.</summary>
    public bool PutBack(ProjectScope scope, string id)
    {
        var state = new PoolStateStore(scope.Workspace, scope.Project.Key);
        if (!state.Slots().Any(s => s.WorkItemId == id && s.State == "interrupted"))
        {
            return false;
        }

        state.ClearSlot(id);
        scope.Pool.Add(id);
        return true;
    }

    /// <summary>
    /// Task 852: a person stops one task that runs in a pool slot. The pool run stops that slot's agent at its next turn
    /// and parks the task as interrupted ("Stopped by a person"); the other slots go on. False when the task does not run
    /// in a slot of a live pool run.
    /// </summary>
    public bool StopSlot(ProjectScope scope, string id)
    {
        var state = new PoolStateStore(scope.Workspace, scope.Project.Key);
        return TaskOperations.PoolAlive(scope, state) && state.RequestSlotStop(id, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Pauses the pool at a person's request; with <paramref name="now"/> the running tasks are stopped too.
    /// Idempotent; returns the same status as the other pool endpoints.
    /// </summary>
    public Task<PoolStatusView> PauseAsync(ProjectScope scope, bool now, CancellationToken ct)
    {
        new PoolStateStore(scope.Workspace, scope.Project.Key).PauseByPerson(DateTimeOffset.UtcNow, now);
        return StatusAsync(scope, ct);
    }

    /// <summary>
    /// The status and sub-status a person pause shows: "Paused" with "finishing current tasks" while a task still
    /// runs, and no sub-status once none does. Task 663: any pause record counts (person, infrastructure, usage limit,
    /// budget). Null when there is no pause record.
    /// </summary>
    public static (string Status, string SubStatus)? PersonPauseStatus(PoolPause? pause, IEnumerable<PoolSlot> slots) =>
        pause is not null
            ? ("Paused", slots.Any(s => s.State == "running") ? PoolStateStore.FinishingCurrentTasks : nameof(PoolRunSubStatus.None))
            : null;

    /// <summary>
    /// "Resume now" by a person: lifts the pause, removes the scheduled start after a usage limit (the person resumed by
    /// hand, so it must not fire later) and, when no pool run holds the project, starts one as "Resume and run" does.
    /// A run that died paused gets a Resume event, so its paused state does not outlive the click even when nothing can
    /// start (an empty pool). With a run still alive, lifting the pause is enough: the run picks it up.
    /// </summary>
    public async Task<PoolResumeView> ResumeAsync(ProjectScope scope, CancellationToken ct)
    {
        var lifted = new PoolStateStore(scope.Workspace, scope.Project.Key).Resume();
        var unscheduled = false;
        try
        {
            unscheduled = await scope.Schedule.Create().RemoveResumeAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The scheduler could not be asked; the resume itself goes on.
        }

        if (scope.Lock.Holder(scope.Project.Key) is not null)
        {
            return new PoolResumeView(lifted, unscheduled, false, null, "Pause lifted. The running pool goes on with the next task.");
        }

        var events = new PoolRunEventStore(scope.Workspace, scope.Project.Key);
        if (events.LatestRunId() is { } runId
            && PoolRunStatusFolder.Fold(events.Read(runId)).State.Sub is PoolRunSubStatus.PausedInfrastructure or PoolRunSubStatus.PausedBudget)
        {
            events.Append(runId, PoolRunEvent.Resume, DateTimeOffset.UtcNow, detail: "Resumed by a person.");
        }

        if (scope.Pool.List().Count == 0)
        {
            return new PoolResumeView(lifted, unscheduled, false, null, "Pause lifted. The pool is empty, so no run was started.");
        }

        var pid = Start(scope, null, true, null);
        return new PoolResumeView(lifted, unscheduled, true, pid, "Pause lifted and pool run started. Follow it on the Pipeline page.");
    }

    /// <summary>Pushes the integration branch and opens the final PR as a draft. A person marks it ready and merges it.</summary>
    public async Task<string> OpenFinalPrAsync(ProjectScope scope, CancellationToken ct, string? release = null)
    {
        var service = Integration(scope, scope.Settings.Read().Config, release);
        try
        {
            return await service.OpenFinalPrAsync(null, ct).ConfigureAwait(false);
        }
        catch (Autopilot.Core.Git.GitException ex)
        {
            throw new ConflictException(ex.Message);
        }
    }

    private static IntegrationService Integration(ProjectScope scope, Autopilot.Core.Config.AutopilotConfig config, string? release = null)
    {
        var repo = scope.Project.RepositoryFolder;
        return IntegrationService.ForRelease(scope.Workspace, scope.Project.Key, new Autopilot.Core.Git.GitClient(repo, config.Identity is { } id ? new Autopilot.Core.Git.GitIdentity(id.Name, id.Email) : null),
            config, Autopilot.Core.Git.GitClient.DefaultWorktreeRoot(repo), release)
            ?? throw new ArgumentException($"\"{release}\" is not a defined release and has no integration branch.");
    }
}

/// <summary>What a manual "Resume now" did.</summary>
/// <param name="Resumed">A pause record was lifted.</param>
/// <param name="ScheduleRemoved">A scheduled start after a usage limit was removed.</param>
/// <param name="Started">A new pool run was started; <paramref name="Pid"/> is its process.</param>
/// <param name="Message">One sentence for the person.</param>
public sealed record PoolResumeView(bool Resumed, bool ScheduleRemoved, bool Started, int? Pid, string Message);

public sealed record RunOverview(
    IReadOnlyList<RunRecord> Runs,
    RunStatsView Stats,
    IReadOnlyList<JobView> Jobs,
    RunStatus Status);

public sealed record RunStatsView(int TotalRuns, int GatePassed, int GateRejected, int Decided, int Agreed, int GateTooLenient, int GateTooStrict, double? AgreementRate, int Regressions = 0);

public sealed record JobView(JobRecord Job, string? LogTail, bool DraftPr = true);

public sealed record RunDetail(RunRecord Run, JsonElement? Gate, string? Report, string? Diff, bool DiffTruncated, string? GateLog, string? Base = null, string? TargetWarning = null);

/// <summary>Run history, one run's gate report and diff, jobs and the Stop button.</summary>
public sealed class RunOperations(WebUiOptions options)
{
    public const int MaxDiffChars = 400_000;
    public const int LogLines = 60;

    public async Task<RunOverview> OverviewAsync(ProjectScope scope, CancellationToken ct)
    {
        var s = scope.Runs.Stats();
        var jobs = new List<JobView>();
        foreach (var job in scope.Jobs.List().Take(15))
        {
            jobs.Add(new JobView(job, job.IsActive ? await TailAsync(scope, job.Id, ct).ConfigureAwait(false) : null));
        }

        return new RunOverview(
            scope.Runs.List(null, 100),
            new RunStatsView(s.TotalRuns, s.GatePassed, s.GateRejected, s.Decided, s.Agreed, s.GateTooLenient, s.GateTooStrict, s.AgreementRate, s.Regressions),
            jobs,
            TaskOperations.Status(scope));
    }

    public async Task<JobView> JobAsync(ProjectScope scope, string id, CancellationToken ct)
    {
        var job = scope.Jobs.Get(id) ?? throw new NotFoundException($"There is no job \"{id}\".");
        return new JobView(job, await TailAsync(scope, id, ct).ConfigureAwait(false), scope.Settings.Read().Config.Publisher.Draft);
    }

    /// <summary>Stops this one job and the processes it started. Other jobs and the pool run are not touched.</summary>
    public bool Stop(ProjectScope scope, string id)
    {
        _ = scope.Jobs.Get(id) ?? throw new NotFoundException($"There is no job \"{id}\".");
        return scope.Jobs.Cancel(id, options.Killer, scope.Lock);
    }

    public async Task<RunDetail> DetailAsync(ProjectScope scope, long id, CancellationToken ct)
    {
        var run = scope.Runs.Get(id) ?? throw new NotFoundException($"There is no run {id}.");
        if (!ProjectPaths.IsValidId(run.WorkItemId))
        {
            return new RunDetail(run, null, null, null, false, null);
        }

        var folder = ProjectPaths.RunFolder(scope.Project.RepositoryFolder, run.WorkItemId, scope.DataFolder);
        JsonElement? gate = null;
        if (await ReadAsync(Path.Combine(folder, GateReport.FileName), ct).ConfigureAwait(false) is { } json)
        {
            try
            {
                gate = JsonDocument.Parse(json).RootElement.Clone();
            }
            catch (JsonException)
            {
                gate = null;
            }
        }

        var report = await ReadAsync(Path.Combine(folder, "PULL_REQUEST.md"), ct).ConfigureAwait(false)
            ?? await ReadAsync(Path.Combine(folder, "REJECTED.md"), ct).ConfigureAwait(false);
        var diff = await ReadAsync(Path.Combine(folder, "change.patch"), ct).ConfigureAwait(false);
        var truncated = diff is not null && diff.Length > MaxDiffChars;
        var gateLog = await ReadAsync(Path.Combine(folder, "gate-log.txt"), ct).ConfigureAwait(false);
        var baseText = (await ReadAsync(Path.Combine(folder, Autopilot.Core.Pipeline.AutopilotPipeline.BaseFileName), ct).ConfigureAwait(false))?.Trim();
        // A run whose base is not the branch of the task's own release is flagged; the tool changes nothing (task 198).
        var catalog = ReleaseCatalog.For(ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder).Releases, scope.Project.RepositoryFolder, scope.Options.RemoteBranches);
        string? warning = null;
        if (catalog.Any && baseText is { Length: > 0 })
        {
            var task = (await scope.CreateList().ListAsync(ct).ConfigureAwait(false)).FirstOrDefault(e => e.Id == run.WorkItemId);
            warning = catalog.TargetWarning(task?.Release, baseText);
        }

        return new RunDetail(run, gate, report, truncated ? diff![..MaxDiffChars] : diff, truncated, gateLog is { Length: > 20_000 } ? gateLog[^20_000..] : gateLog, baseText is { Length: > 0 } ? baseText : null, warning);
    }

    /// <summary>
    /// The raw diff of a run's task branch for the System diff tab: the whole branch against its base, or what one step
    /// committed (see <see cref="Autopilot.Core.Diff.DiffScopes"/>). Read from the repository, so it works without an explainer page.
    /// </summary>
    public async Task<Autopilot.Core.Diff.ScopedDiff> ScopedDiffAsync(ProjectScope scope, long id, string? diffScope, CancellationToken ct)
    {
        var run = scope.Runs.Get(id) ?? throw new NotFoundException($"There is no run {id}.");
        if (!ProjectPaths.IsValidId(run.WorkItemId) || string.IsNullOrEmpty(run.Branch))
        {
            throw new NotFoundException($"Run {id} has no branch to show.");
        }

        var folder = ProjectPaths.RunFolder(scope.Project.RepositoryFolder, run.WorkItemId, scope.DataFolder);
        var baseText = (await ReadAsync(Path.Combine(folder, Autopilot.Core.Pipeline.AutopilotPipeline.BaseFileName), ct).ConfigureAwait(false))?.Trim();
        var baseCommit = baseText?.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (string.IsNullOrEmpty(baseCommit))
        {
            throw new NotFoundException($"Run {id} has no base commit to compare with.");
        }

        var git = new Autopilot.Core.Git.GitClient(scope.Project.RepositoryFolder);
        return await Autopilot.Core.Diff.DiffScopes.ReadAsync(git, folder, baseCommit, run.Branch, diffScope, MaxDiffChars, ct).ConfigureAwait(false);
    }

    public bool Decide(ProjectScope scope, long id, string decision) =>
        Enum.TryParse<HumanDecision>(decision, ignoreCase: true, out var parsed)
            ? scope.Runs.RecordDecision(id, parsed)
            : throw new ArgumentException("The decision must be \"merged\" or \"rejected\".");

    private static async Task<string?> TailAsync(ProjectScope scope, string id, CancellationToken ct)
    {
        try
        {
            return await scope.Jobs.ReadLogAsync(id, LogLines, ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static async Task<string?> ReadAsync(string path, CancellationToken ct) =>
        File.Exists(path) ? await File.ReadAllTextAsync(path, ct).ConfigureAwait(false) : null;
}

/// <summary>Autopilot mode: one switch for the whole workspace, shown in the site header (D-038).</summary>
public sealed class AutopilotModeOperations(WebUiOptions options)
{
    public AutopilotModeView Get()
    {
        var stored = new WorkspaceSettings(options.Workspace).AutopilotModeValue();
        var configs = Projects().Select(TryRead).OfType<Autopilot.Core.Config.AutopilotConfig>().ToList();
        var stayHuman = configs.SelectMany(c => c.Pool.Master.StayHuman).Distinct(StringComparer.Ordinal).ToList();
        if (configs.Count == 0)
        {
            stayHuman = [.. Autopilot.Core.Config.PoolCategories.DefaultStayHuman];
        }

        // Until the switch is used, a project that still has the old key true keeps the mode on (its pool reads it).
        return stored is { } on
            ? new AutopilotModeView(on, PoolSettingSources.Workspace, stayHuman)
            : configs.Any(c => c.Pool.Master.AnswerHumanQuestions)
                ? new AutopilotModeView(true, PoolSettingSources.Project, stayHuman)
                : new AutopilotModeView(false, PoolSettingSources.Workspace, stayHuman);
    }

    /// <summary>
    /// Switches the mode for every project. Turning it off also removes the old per-project key, so a pool that
    /// still reads only that key stops answering too.
    /// </summary>
    public AutopilotModeView Set(AutopilotModeBody body)
    {
        if (body.Enabled is not { } enabled)
        {
            throw new ArgumentException("Say whether Autopilot mode is on (enabled: true or false).");
        }

        new WorkspaceSettings(options.Workspace).SetAutopilotMode(enabled);
        if (!enabled)
        {
            foreach (var project in Projects())
            {
                Autopilot.Core.Settings.AutopilotModeMigration.RemoveKey(new ProjectScope(options, project).Settings.Path);
            }
        }

        return Get();
    }

    private IReadOnlyList<ProjectRecord> Projects() => new ProjectRegistry(options.Workspace).List();

    private Autopilot.Core.Config.AutopilotConfig? TryRead(ProjectRecord project)
    {
        try
        {
            return new ProjectScope(options, project).Settings.Read().Config;
        }
        catch (Autopilot.Core.Config.ConfigException)
        {
            return null;
        }
    }
}
