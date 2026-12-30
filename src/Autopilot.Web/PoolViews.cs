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

/// <summary>The read-only summary of a pool run for one task group.</summary>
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

    /// <summary>Why the scheduler could not be read; when set, whether it is installed is unknown.</summary>
    public string? Unknown { get; init; }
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

    /// <summary>pool.resources.maxCpuPercent, 1 to 100. Null leaves it as it is.</summary>
    public int? MaxCpuPercent { get; init; }

    /// <summary>pool.resources.maxMemoryPercent, 1 to 100. Null leaves it as it is.</summary>
    public int? MaxMemoryPercent { get; init; }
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

    /// <summary>pool.resources.maxCpuPercent: no new agent starts while the machine's CPU is above this.</summary>
    public int MaxCpuPercent { get; init; } = Autopilot.Core.Config.PoolResourceConfig.DefaultMaxCpuPercent;

    /// <summary>pool.resources.maxMemoryPercent: no new agent starts while the machine's memory is above this.</summary>
    public int MaxMemoryPercent { get; init; } = Autopilot.Core.Config.PoolResourceConfig.DefaultMaxMemoryPercent;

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
public sealed record AutopilotModeView(bool Enabled, string Source, IReadOnlyList<string> StayHuman, IReadOnlyList<string>? StayHumanWhenOn = null);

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

public sealed record PoolSelfCheckView(int IntervalMinutes, PoolSelfCheckEntryView? Last, DateTimeOffset? NextAt, bool Stale, bool Idle = false);

public sealed record PoolSelfCheckEntryView(DateTimeOffset At, string Verdict, string Summary, string? Reason, string? Action, string? Target = null);

/// <summary>The pool-level override to store. A null field clears that field's override.</summary>
public sealed record PoolOverrideBody(bool? Unattended, int? Concurrency, bool? MasterEnabled, int? BudgetStopPercent, bool? IntegrationEnabled);

/// <param name="Since">When the task started (its total start).</param>
/// <param name="Stage">What the task does now (triage, build, review round N, approve, merging); null when unknown.</param>
/// <param name="Attempt">The attempt number; null when unknown.</param>
/// <param name="StageSince">When the stage began; null when unknown.</param>
/// <param name="Run">The state of the task's current run in the run model (ADR 0202), such as "Approving" or "Stopped"; null when the task has no run row.</param>
/// <param name="StepText">What the running slot does now, e.g. "gate: test, 42 min (timeout 120 min)"; null when it has no stage.</param>
public sealed record PoolSlotView(string Id, string Title, string State, string? Detail, DateTimeOffset Since, string? Stage = null, int? Attempt = null, DateTimeOffset? StageSince = null, string? StepText = null, string? Run = null, bool InGate = false);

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

    /// <summary>True when autopilot.json was written after the running pool started; the Pool page then shows <see cref="Autopilot.Core.Pool.PoolSettingsNotice.Text"/>.</summary>
    public bool SettingsChangedAfterStart { get; init; }

    /// <summary>True when the run is alive but its heartbeat is old; <see cref="NoRunLine"/> then says so with the last heartbeat time.</summary>
    public bool HeartbeatOld { get; init; }

    /// <summary>Tasks a pool that is not alive left behind in its slots (running or interrupted); 0 while the pool is alive.</summary>
    public int LeftOver { get; init; }

    /// <summary>"No pool run is alive; 1 task waits in the pool since 23:11." when no run is alive and tasks wait; otherwise null.</summary>
    public string? NoRunLine { get; init; }

    /// <summary>Set when the latest run ended because the agent could not run: its reason, the task and whether signing in again may fix it.</summary>
    public PoolAgentFailureView? AgentFailure { get; init; }

    /// <summary>The status of the latest pool run (Planned when there is none).</summary>
    public string Status { get; init; } = nameof(PoolRunStatus.Planned);

    /// <summary>The sub-status of the latest pool run ("None" when it has none).</summary>
    public string SubStatus { get; init; } = nameof(PoolRunSubStatus.None);

    public PoolRunProgressView Progress { get; init; } = new(0, 0, 0);

    /// <summary>The events of the latest pool run, in the order they were appended.</summary>
    public IReadOnlyList<PoolTimelineEntryView> Timeline { get; init; } = [];

    /// <summary>With <c>pool.overlap: strict</c> (ADR 0237): the planned order, the waves of parallel tasks and each wait reason; otherwise null.</summary>
    public PoolPlan? Plan { get; init; }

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

    /// <summary>What started the latest run when it was not a person or the schedule, e.g. "auto-start after task 7 was queued" (ADR 0204); null otherwise.</summary>
    public string? StartedBy { get; init; }

    /// <summary>The integration branches of the releases that have one; <c>Integration</c> is the project's own.</summary>
    public IReadOnlyList<ReleaseIntegrationView> ReleaseIntegrations { get; init; } = [];

    /// <summary>A warning about how the latest run was started (for example inside an app container); null when there is none.</summary>
    public string? Warning { get; init; }

    /// <summary>What differs between the local integration branch and its remote copy (as last fetched); null when they are equal or there is no remote.</summary>
    public string? IntegrationRemote { get; init; }

    /// <summary>Where the drafts go (the publisher) and the drafts that are still local branches, not pushed.</summary>
    public PoolPublisherView? Publisher { get; init; }

    /// <summary>ADR 0235: the auto-merge decision of each published pull request, by task id, with its reason.</summary>
    public IReadOnlyList<PoolAutoMergeView> AutoMerge { get; init; } = [];

    /// <summary>ADR 0246: the waiting published pull requests with their win and shipping risk, high win and low risk first.</summary>
    public IReadOnlyList<PoolRatingView> Ratings { get; init; } = [];

    /// <summary>Every task that waits (not running, not merged), with whom it waits for, in queue order.</summary>
    public IReadOnlyList<PoolWaitView> Waiting { get; init; } = [];

    /// <summary>How many waiting tasks are in each group; only <c>You</c> needs a person.</summary>
    public PoolWaitCounts WaitCounts { get; init; } = new(0, 0, 0, 0);

    /// <summary>Percent done and the finish estimate.</summary>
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
public sealed record PoolQueueTaskView(string Id, string Title, string Readiness, bool Started = false, bool Urgent = false);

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


/// <summary>What a manual "Resume now" did.</summary>
/// <param name="Resumed">A pause record was lifted.</param>
/// <param name="ScheduleRemoved">A scheduled start after a usage limit was removed.</param>
/// <param name="Started">A new pool run was started; <paramref name="Pid"/> is its process.</param>
/// <param name="Message">One sentence for the person.</param>
public sealed record PoolResumeView(bool Resumed, bool ScheduleRemoved, bool Started, int? Pid, string Message);
