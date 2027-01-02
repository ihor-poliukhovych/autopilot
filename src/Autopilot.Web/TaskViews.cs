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
/// <param name="AutoMerge">The auto-merge decision of the task's pull request with its reason (ADR 0235); null when the setting never applied.</param>
/// <param name="SecondOpinionNotRun">Set when the task's required second opinion did not run, with the reason (ADR 0247); null otherwise.</param>
/// <param name="Ratings">The reviewer's win and shipping-risk ratings with their reasons (ADR 0246); null when the task has none.</param>
public sealed record TaskCardView(WorkItemListEntry Item, PipelineCard Card, Autopilot.Core.PullRequests.AutoMergeDecision? AutoMerge = null, Autopilot.Core.SecondOpinionNotRun? SecondOpinionNotRun = null, Autopilot.Core.ChangeRatings? Ratings = null);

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

    /// <summary>How many closed tasks one read returns when no page size is given: the most recently closed.</summary>
    public const int ClosedPageSize = 50;

    /// <summary>The state that lists finished work instead of open work; every other state filters the open list.</summary>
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

/// <summary>The result of one acceptance test: passed, failed, manual or not-covered, and the test's name or the reason.</summary>
public sealed record AcceptanceResultView(string Text, string Status, string? Detail);

/// <summary>The run a set of acceptance results comes from.</summary>
public sealed record AcceptanceRunView(DateTimeOffset At, bool Published, bool NotPublished = false);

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

    /// <summary>
    /// The result of each acceptance test of the task's last published run, with the text the test had then: the page shows a
    /// result only for a test that still has that text. Empty when there is no such run.
    /// </summary>
    public IReadOnlyList<AcceptanceResultView> AcceptanceResults { get; init; } = [];

    /// <summary>The run the <see cref="AcceptanceResults"/> come from: its time and whether it was published (false: refused). Null when there are none.</summary>
    public AcceptanceRunView? AcceptanceRun { get; init; }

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

    /// <summary>True on a tracker project when the Inbox can record an answer here (Autopilot keeps a copy of the item); the answer stays in Autopilot.</summary>
    public bool TrackerAnswer { get; init; }

    /// <summary>True when the answer may also be posted to the tracker item (Azure DevOps); the card offers it behind a box that is off.</summary>
    public bool TrackerPost { get; init; }
}

/// <summary>The earlier answer of a question that triage asked again, and when it was given.</summary>
public sealed record AskedAgainView(string Answer, DateTimeOffset AnsweredAt);
/// <summary>The note of a review on an Inbox question: <c>left-to-you</c>, <c>held</c> or <c>not-run</c>, and why.</summary>
/// <summary>One week of the master's answers and of what it left to you, by reason category.</summary>
public sealed record MasterWeek(string Week, int Answered, IReadOnlyDictionary<string, int> Left);

public sealed record MasterReviewNoteView(string Outcome, string Reason, DateTimeOffset At);


/// <summary>One acceptance test a recorded answer proposes to remove.</summary>
public sealed record ProposedRemoval(int Number, string Text);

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

    /// <summary>The sync command is failing: one item for the project, not one per event.</summary>
    public const string SyncFailing = "sync";

    /// <summary>A Claude Code sign-in lost its login (ADR 0074): one item per sign-in, until a person signs in there again. The pool uses the other sign-ins.</summary>
    public const string SignIn = "sign-in";

    /// <summary>The pool's self-update was rolled back or is blocked after a migration: one item for the workspace (ADR 0067).</summary>
    public const string SelfUpdate = "self-update";

    /// <summary>The gate found tests failing on the base commit (ADR 0162): one item per base commit, not per task. The id is the commit.</summary>
    public const string BaseRed = "base-red";

    /// <summary>A gate run passed only because tests passed on a rerun (ADR 0189): one item per task, the id is the task id.</summary>
    public const string Flaky = "flaky";

    /// <summary>A recorded answer proposes to remove acceptance tests (ADR 0257): a person or the master confirms with one button. The id is the task id.</summary>
    public const string AcceptanceRemoval = "at-removal";

    /// <summary>An open GitHub issue the intake skipped for having no configured label (ADR 0279): Import or Ignore. The id is the issue number.</summary>
    public const string SkippedIssue = "skipped-issue";

    public const string SyncId = "sync";

    /// <summary>
    /// The newest task signal of a running pool task. It is something to look at, not something that waits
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
    /// <summary>The changed assertions of existing tests a parked task waits for a person to approve (ADR 0203); null for the other items.</summary>
    public IReadOnlyList<Autopilot.Core.Gate.AssertionChange>? AssertionChanges { get; init; }

    /// <summary>The acceptance tests (number and text) an <see cref="InboxKinds.AcceptanceRemoval"/> item proposes to remove; null for the other items.</summary>
    public IReadOnlyList<ProposedRemoval>? ProposedRemovals { get; init; }

    /// <summary>The https github.com link of a <see cref="InboxKinds.SkippedIssue"/> card; null for the other kinds or an unsafe link (ADR 0297).</summary>
    public string? IssueUrl { get; init; }

    /// <summary>The GitHub login of the author of a skipped issue; null when unknown or for the other kinds.</summary>
    public string? IssueAuthor { get; init; }

    /// <summary>True when GitHub says the author of a skipped issue is a bot.</summary>
    public bool IssueAuthorIsBot { get; init; }

    /// <summary>The start of a skipped issue's text as plain text, cleaned like an import and cut with a marker; null for the other kinds.</summary>
    public string? IssueExcerpt { get; init; }

    /// <summary>The task signal of a <see cref="InboxKinds.Signal"/> item; null for the other kinds.</summary>
    public PoolTaskSignalView? Signal { get; init; }

    /// <summary>True when the pool master may review this question outside the pool; false for the other kinds.</summary>
    public bool MasterReviewEligible { get; init; }

    /// <summary>Why a review left this question to a person or held it; null when there is no current note.</summary>
    public MasterReviewNoteView? MasterReview { get; init; }

    /// <summary>What is left of a parked task in one line (D-069); null for the other kinds.</summary>
    public string? Leftover { get; init; }

    /// <summary>Why the task is still here although the pool master answered it; null when the master never answered it.</summary>
    public MasterAnswerDiagnosis? Master { get; init; }

    /// <summary>
    /// Who must approve the task's change, from the approval tier its gate recorded. Advice only: it
    /// names the missing approvers and changes nothing about merging. Null when the task has no gate report.
    /// </summary>
    public string? Approval { get; init; }

    /// <summary>
    /// Set on a parked task of a tracker project: the task's link in its tracker, or empty when it has none.
    /// The card then says "Answer in its tracker" instead of offering endings that only local tasks have. Null for local tasks.
    /// </summary>
    public string? TrackerUrl { get; init; }

    /// <summary>The win and shipping risk of the task's published change, each with its reason (ADR 0246); null when it has none.</summary>
    public Autopilot.Core.ChangeRatings? Ratings { get; init; }
}

/// <summary>One answer of the pool master today, for the Inbox's "Answered by the master" group.</summary>
public sealed record InboxAnsweredItem(long Id, string WorkItemId, string Title, string Kind, string Question, string Answer, string Reason, DateTimeOffset CreatedAt, bool OutsidePool = false);

/// <summary>What "Save and continue" did: the task with its answer, whether it is in the pool, and the triage job if one started.</summary>
public sealed record AnswerContinueView(TaskDetailView Task, bool InPool, JobRecord? TriageJob, string? Note);

/// <summary>The optional body of a task start: <c>noPublish</c> keeps the draft local (the CLI's <c>--no-publish</c>).</summary>
public sealed record TaskStartBody(bool? NoPublish = null);

