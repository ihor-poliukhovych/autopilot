using System.Globalization;
using System.Text;
using AnswerVerdict = Autopilot.Core.Pool.MasterAnswering.AnswerVerdict;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Triage;

namespace Autopilot.Core.Pool;

/// <summary>
/// Runs the pool. Up to <c>pool.concurrency</c> agents work at once; tasks whose write paths overlap, or that
/// wait for another task, are started one after the other. It stops on an infrastructure error (Claude Code
/// signed out, a usage limit, a program that cannot start): every later item would fail the same way. Items
/// that were tried leave the pool; items not reached and the item that hit the error stay. Takes the project's
/// run lock first and one lock per task.
/// In unattended mode the pool master answers needs-human questions and classifies failures; what it must
/// not decide is parked for a person and the pool goes on.
/// </summary>
public sealed partial class PoolRunner(
    PoolService pool,
    RunStore runs,
    ProjectRunLock runLock,
    string projectKey,
    Func<string, CancellationToken, Task<ImplementResult>> implement,
    PoolRunOptions? options = null)
{
    public const string ReportFileName = "POOL-REPORT.md";

    /// <summary>A pool pause that only says the budget is used up. It starts the pause reason the Pool page shows.</summary>
    public const string BudgetPausePrefix = "Budget used up";

    private const string StaleRetriageKind = "stale-retriage";

    // How often one pass over a task triages it again because the branch moved while the triage ran.
    private const int MaxMovedBranchRetriages = 3;
    private const string SetupRefusalPrefix = "setup warning:";
    private const string PersonPauseNowStop = "The pool is paused by a person. The running tasks were stopped and their work is saved.";
    private const string PersonPauseStop = "The pool is paused by a person. No new task starts; tasks already started finish.";

    private readonly PoolRunOptions _options = options ?? new PoolRunOptions();

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _attempts = new(StringComparer.Ordinal);
    // ADR 0070: when each task last met a host failure, and how often the pool paused for one task alone.
    private readonly Dictionary<string, DateTimeOffset> _hostFailures = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _hostPauses = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _signInRetries = new(StringComparer.Ordinal);

    /// <summary>
    /// Writes the stage of a running task's slot (see <see cref="PoolStages"/>) with the task's current attempt.
    /// The implement step calls it for the reviewer rounds and the gate; the runner itself writes triage,
    /// implementer and merging. A failing state write never stops the task.
    /// </summary>
    public void ReportStage(string workItemId, string stage)
    {
        try
        {
            int? attempt = _attempts.TryGetValue(workItemId, out var number) ? number : null;
            _options.State?.SetStage(workItemId, stage, attempt, _options.Clock.GetUtcNow());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    /// <summary>Writes the command the gate of a running task executes now (task 919); null when it ended. A failing state write never stops the task.</summary>
    public void ReportStep(string workItemId, Facts.GateStepNote? step)
    {
        try
        {
            _options.State?.SetStep(workItemId, step);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    /// <summary>The id of the pool run in progress (or the last one). Steps of task runs are stored under it.</summary>
    public string? CurrentRunId { get; private set; }

    // Paused: the task just put the pool into an infrastructure or budget pause. The loop learns it from the outcome, not from
    // the stored pause, which a person may already have removed by the time the loop reads the outcome.
    // Task 746: why a dependency holds a task back. Root: the task is parked behind that root (left for a person).
    // ParkedRoot: it waits for a parked root the re-check may still put back.
    private readonly record struct DependencyHold(string Text, string? Root, bool ParkedRoot);

    private sealed record Processed(string Bucket, ImplementResult? Result, string? StopBecause, bool Keep, string? Message = null, bool Paused = false);

    private const string BucketDone = "done";
    private const string BucketReport = "report-ready";
    private const string BucketRejected = "rejected";
    private const string BucketNeedsHuman = "needs-human";
    private const string BucketParked = "parked";

    /// <summary>How often the master is asked about one task signal when it has no room or gives no answer.</summary>
    private const int MaxSignalTries = 3;
    private const string BucketStopped = "stopped";
    private const string BucketSkipped = "skipped";
    // Task 747: the master's decision limit holds the task; it stays queued and waits for the window, it is not parked.
    private const string BucketHeld = "held";

    /// <param name="limit">At most this many items are tried; the rest are listed as not reached.</param>
    /// <param name="reportFolder">Where <c>POOL-REPORT.md</c> is written (the project's workspace folder).</param>
    internal static bool IsDatabaseBusy(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            if (e is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 5 or 6 })
            {
                return true;
            }

            if (e.InnerException is null)
            {
                break;
            }
        }

        return false;
    }

    /// <summary>The store (or service) class that was running when the database was busy, from the stack trace.</summary>
    internal static string StoreNameOf(Exception ex)
    {
        var trace = ex.ToString();
        var match = System.Text.RegularExpressions.Regex.Match(trace, @"Autopilot\.Core\.(?:\w+\.)*(\w*(?:Store|Service|Index)|LocalTaskService)\b[^\s(]*\.");
        return match.Success ? match.Groups[1].Value : "the workspace database";
    }

    public async Task<PoolRunResult> RunAsync(int? limit, string reportFolder, CancellationToken ct)
    {
        if (limit is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "The limit must be greater than 0.");
        }

        var clock = _options.Clock;
        var state = _options.State;
        var unattended = _options.Unattended ?? _options.Config().Unattended;
        using var held = runLock.Acquire(projectKey, "pool run");
        var runId = Guid.NewGuid().ToString("N");
        CurrentRunId = runId;
        if (_options.AgentRuns is { } recorder)
        {
            recorder.PipelineRunId = () => CurrentRunId;
            recorder.Attempt = task => _attempts.TryGetValue(task, out var number) ? number : null;
        }

        var eventLock = new object();
        // The tasks whose agent ended in an error in this run: they are not counted as worked.
        var agentFailed = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        // Task 804: the release scope was fixed when the run was built; only tasks of that release (or, for "none", of no
        // release) are looked at. Others stay in the pool untouched.
        var otherRelease = new HashSet<string>(StringComparer.Ordinal);
        async Task<IReadOnlyList<string>> InReleaseScopeAsync(IReadOnlyList<string> ids, CancellationToken cancel)
        {
            if (string.IsNullOrWhiteSpace(_options.Release))
            {
                return ids;
            }

            var inScope = new List<string>();
            foreach (var id in ids)
            {
                var release = _options.ReleaseOf is { } of ? await of(id, cancel).ConfigureAwait(false) : null;
                if (Autopilot.Core.Config.ReleaseCatalog.Matches(_options.Release, release))
                {
                    inScope.Add(id);
                    otherRelease.Remove(id);
                }
                else
                {
                    otherRelease.Add(id);
                }
            }

            return inScope;
        }

        // A closed or missing task is dropped from the queue with a pool event, so it never starts.
        async Task<IReadOnlyList<string>> DropGoneAsync(IReadOnlyList<string> ids, CancellationToken cancel, Func<string, bool>? busy = null)
        {
            if (_options.Tasks is not { } gate)
            {
                return await InReleaseScopeAsync(ids, cancel).ConfigureAwait(false);
            }

            var kept = new List<string>();
            foreach (var id in ids)
            {
                var running = busy?.Invoke(id) ?? false;
                if (!running && await gate.IsPersonAsync(id, cancel).ConfigureAwait(false) && !await gate.IsGoneAsync(id, cancel).ConfigureAwait(false))
                {
                    // A task labelled person is for a person: no triage, no implement, and it does not stay in the queue.
                    pool.Remove(id);
                    Record(PoolRunEvent.TaskDropped, id, PersonTasks.DroppedDetail);
                    continue;
                }

                if (running || !await gate.IsGoneAsync(id, cancel).ConfigureAwait(false))
                {
                    // Task 804: a task of another release stays queued for its own run; this run never sees it.
                    if (await InReleaseScopeAsync([id], cancel).ConfigureAwait(false) is { Count: > 0 })
                    {
                        kept.Add(id);
                    }

                    continue;
                }

                pool.Remove(id);
                Record(PoolRunEvent.TaskDropped, id, "Removed from the pool: the task is closed or missing.");
            }

            return kept;
        }

        // The parked records of closed or missing tasks are stale (written before a close cleared them): drop them.
        async Task DropGoneParkedAsync(CancellationToken cancel)
        {
            if (_options.Tasks is not { } gate || _options.State is not { } store)
            {
                return;
            }

            foreach (var row in store.Parked())
            {
                if (await gate.IsGoneAsync(row.WorkItemId, cancel).ConfigureAwait(false) && store.Unpark(row.WorkItemId))
                {
                    Record(PoolRunEvent.TaskDropped, row.WorkItemId, "Removed from the parked list: the task is closed or missing.");
                }
            }
        }

        // The tasks that a dependency check looks at and that are closed or missing: a closed task counts as completed,
        // like a merged one, even when a stale parked record of it is still there.
        var closedDeps = new HashSet<string>(StringComparer.Ordinal);

        void Record(PoolRunEvent runEvent, string? taskId = null, string? detail = null)
        {
            if (runEvent == PoolRunEvent.AgentFailed && taskId is not null)
            {
                agentFailed[taskId] = detail ?? string.Empty;
            }
            else if (runEvent == PoolRunEvent.TaskMerged && taskId is not null)
            {
                agentFailed.TryRemove(taskId, out _);
            }

            if (_options.Events is { } events)
            {
                lock (eventLock)
                {
                    events.Append(runId, runEvent, clock.GetUtcNow(), taskId, detail);
                }
            }
        }

        async Task ReleaseCheckAsync()
        {
            if (_options.ReleaseCheck is not { } check)
            {
                return;
            }

            try
            {
                await check(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Closing finished tasks is a courtesy: a git or database error must not stop the run.
            }
        }

        await ReleaseCheckAsync().ConfigureAwait(false);

        if (_options.AppContainerDetector?.Invoke() == true)
        {
            Record(PoolRunEvent.AppContainerWarning, null, Process.AppContainer.RunLogWarning);
        }

        if (_options.FetchBase is { } fetchBase)
        {
            string? fetchWarning = null;
            try
            {
                fetchWarning = await fetchBase(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                fetchWarning = "could not fetch the base branch: " + ex.Message;
            }

            if (fetchWarning is not null)
            {
                Record(PoolRunEvent.FetchWarning, null, fetchWarning);
            }
        }

        // Deliveries run beside the pool: a slow or failing webhook never holds a slot or fails a task.
        var deliveries = new System.Collections.Concurrent.ConcurrentBag<Task>();
        void Notify(string taskId, string state, string? link)
        {
            if (_options.Notifier is not { } notifier)
            {
                return;
            }

            deliveries.Add(Task.Run(async () =>
            {
                try
                {
                    await notifier.NotifyAsync(taskId, state, link, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A notifier must not throw; if it does, the pool still goes on.
                }
            }));
        }

        // The sync command (sync.onChange) runs the same way: beside the pool, its failure caught here.
        void SyncTask(string taskId, string syncEvent, string state, string? branch = null, string? pullRequest = null, string? reason = null)
        {
            if (_options.Sync is not { } publisher)
            {
                return;
            }

            deliveries.Add(Task.Run(async () =>
            {
                try
                {
                    await publisher.PublishAsync(new Autopilot.Core.Sync.TaskSyncEvent(taskId, syncEvent, state, branch, pullRequest, reason), CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A publisher must not throw; if it does, the pool still goes on.
                }
            }));
        }

        if (_options.Sync is { } syncPublisher)
        {
            // What an earlier run left in the sync outbox goes out now, beside the pool.
            deliveries.Add(Task.Run(async () =>
            {
                try
                {
                    await syncPublisher.FlushPendingAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A publisher must not throw; if it does, the pool still goes on.
                }
            }));
        }

        Record(PoolRunEvent.Enqueue);
        Record(PoolRunEvent.Start, null, _options.Release); // task 804: the release this run covers
        await DropGoneParkedAsync(ct).ConfigureAwait(false);
        var queue = (await DropGoneAsync(pool.List().Select(e => e.WorkItemId).ToList(), ct).ConfigureAwait(false)).ToList();
        foreach (var queuedId in queue)
        {
            SyncTask(queuedId, Autopilot.Core.Config.SyncEvents.Queued, "queued");
        }

        var done = new List<ImplementResult>();
        var rejected = new List<ImplementResult>();
        var needsHuman = new List<ImplementResult>();
        var notReached = new List<string>();
        var stoppedIds = new List<string>();
        var parked = new List<ParkedTask>();
        var decisions = new List<PoolDecision>();
        var bugs = new List<string>();
        var agentRuns = 0;
        // Task 747: a sliding window over the stored decisions, not a count per run.
        var decisionLimit = new PoolDecisionLimit(() => _options.Config().Master, state, clock);
        // Tasks the decision limit holds in the queue; each starts again when the window has a free place.
        var decisionHeld = new HashSet<string>(StringComparer.Ordinal);
        // Tasks pool.maxWaitingForYou holds in the queue; they stay queued when the run has nothing else to do.
        var reviewHeld = new HashSet<string>(StringComparer.Ordinal);
        string? stopped = null;
        // True while the stop comes from an infrastructure or budget pause: the run leaves it when the pause ends or is removed.
        var pauseResumable = false;
        var crashed = false;
        var stoppedByPause = false;
        var stoppedByUsageLimit = false;
        var runStartedAt = clock.GetUtcNow();
        var budgetLock = new object();
        var cleanedUp = new List<string>();
        var pid = (_options.CurrentPid ?? (() => Environment.ProcessId))();

        // An earlier run that died (killed, crashed, rebooted) left slots and locks behind. We hold the project
        // now, so whatever it owned is released and its tasks, still in the pool, are tried again.
        var recovered = state?.ReleaseDead(clock.GetUtcNow(), _options.StaleAfter, _options.IsProcessAlive ?? ProjectRunLock.IsAlive, pid) ?? [];
        state?.ClearSlots();
        // Task 747: an older build parked tasks at its per-run decision limit. That limit now holds tasks in the queue,
        // so those parks (and the dependents parked behind them) go back to the pool.
        var unheld = state is null ? [] : PoolDecisionLimit.ReturnParked(state, pool);
        foreach (var back in unheld)
        {
            SyncTask(back, Autopilot.Core.Config.SyncEvents.Queued, "queued");
        }

        using var beat = new Heartbeat(state, pid, clock, _options.HeartbeatInterval, _options.StaleAfter, _options.ChildProcessAlive ?? Process.ChildProcesses.AnyAlive);
        // Autopilot mode watches the pool on a timer (read-only, one pool event per check).
        var selfCheck = state is not null && _options.Events is { } checkEvents
            ? new PoolSelfCheck(state, checkEvents, pool, _options.Config, clock, _options.UsagePercent, _options.RunFolder)
            : null;

        // A pause from an earlier run (infrastructure) holds until its retry time. A budget pause is only a
        // message: the budget itself is checked again below, so a raised limit takes effect at once.
        if (state?.CurrentPause() is { } pause)
        {
            if (PoolStateStore.IsPersonPause(pause))
            {
                stopped = PersonPauseStop;
                stoppedByPause = true;
            }
            else if (pause.Reason.StartsWith(BudgetPausePrefix, StringComparison.Ordinal))
            {
                state.Resume();
                Record(PoolRunEvent.PauseBudget, null, pause.Reason);
                Record(PoolRunEvent.Resume);
            }
            else if (pause.RetryAt is { } retry && retry > clock.GetUtcNow())
            {
                stopped = $"The pool is paused until {retry.ToLocalTime():yyyy-MM-dd HH:mm}: {pause.Reason}";
                stoppedByPause = true;
            }
            else
            {
                state.Resume();
                Record(PoolRunEvent.PauseInfrastructure, null, pause.RetryAt is { } ended
                    ? $"{pause.Reason} Paused {PoolPause.Length(ended, pause.CreatedAt, clock.LocalTimeZone)}."
                    : pause.Reason);
                Record(PoolRunEvent.Resume);
            }
        }

        var startedAt = clock.GetUtcNow();
        DateTimeOffset? deadline = null;
        if (_options.Until is { } until)
        {
            var local = TimeZoneInfo.ConvertTime(startedAt, clock.LocalTimeZone);
            var day = local.Date + until.ToTimeSpan();
            if (day <= local.DateTime)
            {
                day = day.AddDays(1);
            }

            deadline = new DateTimeOffset(day, clock.LocalTimeZone.GetUtcOffset(day));
        }

        // pause: false only says no (the ahead answers): it neither pauses the pool nor records a budget pause.
        string? Reserve(string? workItemId, string kind, bool pause = true)
        {
            lock (budgetLock)
            {
                var config = _options.Config();
                var now = clock.GetUtcNow();

                // ADR 0127: this is the last place before every Claude Code step (triage, implement, retry, research, master).
                // While a usage limit pause holds, no step starts and no run is counted, whichever slot got here first.
                if (state?.CurrentPause() is { IsUsageLimit: true, RetryAt: { } holdsUntil } limited && holdsUntil > now)
                {
                    return UsageLimit.PausedText(limited.RetryAt, clock.LocalTimeZone);
                }

                if (config.Budget.MaxAgentRuns is { } max)
                {
                    var used = state?.AgentRunsInLastDay(now) ?? agentRuns;
                    if (used >= max)
                    {
                        var reason = $"The budget of {max} agent runs in 24 hours is used up.";
                        return pause ? BudgetStop(reason, state?.BudgetResetsAt(now, max)) : reason;
                    }
                }

                if (_options.UsagePercent?.Invoke() is { } percent && percent >= config.Budget.StopAtUsagePercent)
                {
                    var reason = $"Subscription usage is {percent:0}%, at or above the limit of {config.Budget.StopAtUsagePercent}%.";
                    return pause ? BudgetStop(reason, null) : reason;
                }

                agentRuns++;
                state?.CountAgentRun(workItemId, kind, now);
                return null;
            }
        }

        string? BudgetProblem()
        {
            lock (budgetLock)
            {
                var config = _options.Config();
                var now = clock.GetUtcNow();
                if (config.Budget.MaxAgentRuns is { } max && (state?.AgentRunsInLastDay(now) ?? agentRuns) >= max)
                {
                    return BudgetStop($"The budget of {max} agent runs in 24 hours is used up.", state?.BudgetResetsAt(now, max));
                }

                return _options.UsagePercent?.Invoke() is { } percent && percent >= config.Budget.StopAtUsagePercent
                    ? BudgetStop($"Subscription usage is {percent:0}%, at or above the limit of {config.Budget.StopAtUsagePercent}%.", null)
                    : null;
            }
        }

        // A used-up budget is a pool state, not a task failure: the pool says so (with the time the budget has room
        // again, when known) and stops; the task that was about to run stays queued.
        string BudgetStop(string reason, DateTimeOffset? resetsAt)
        {
            if (unattended)
            {
                var when = resetsAt is { } at ? $", resets at {TimeZoneInfo.ConvertTime(at, clock.LocalTimeZone):yyyy-MM-dd HH:mm}" : string.Empty;
                state?.Pause($"{BudgetPausePrefix}{when}. {reason}", resetsAt, clock.GetUtcNow());
                Record(PoolRunEvent.PauseBudget, null, reason);
            }

            return reason;
        }

        var infos = new Dictionary<string, PoolTaskInfo>(StringComparer.Ordinal);
        // ADR 0075: tasks whose pipeline has started go before the others; each group keeps the pool-list order.
        var pending = PoolOrder.StartedFirst(queue, state?.StartedTasks() ?? new HashSet<string>());
        var handled = new HashSet<string>(StringComparer.Ordinal);
        // Handled tasks that were seen out of the pool; one that shows up in the pool again was put back by a person.
        var handledGone = new HashSet<string>(StringComparer.Ordinal);
        var running = new Dictionary<Task<Processed>, (string Id, DateTimeOffset Started, int Slot)>();
        var finished = new HashSet<string>(StringComparer.Ordinal);
        var failedIds = new HashSet<string>(StringComparer.Ordinal);
        // Task 746: tasks of this run left for a person (needs-human, rejected, or parked where no store keeps the park),
        // and the dependents this run parked behind a root, with that root.
        var forPerson = new HashSet<string>(StringComparer.Ordinal);
        var parkedBehind = new Dictionary<string, string>(StringComparer.Ordinal);
        // The tasks that wait for a root the re-check may still put back, and whether a re-check was started for them.
        var rootWaits = new HashSet<string>(StringComparer.Ordinal);
        var recheckedForWaits = false;
        var tried = 0;
        var lastWait = new Dictionary<string, string>(StringComparer.Ordinal);

        // Queued tasks are triaged ahead of time in the background, so their expected paths are known early.
        var queuedNow = Array.Empty<string>();
        var aheadInflight = new System.Collections.Concurrent.ConcurrentDictionary<string, Task>(StringComparer.Ordinal);
        var startedIds = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        using var aheadAnswerGate = new SemaphoreSlim(1, 1);
        var aheadAnswersOff = false;
        Task AheadWaitAsync(string id) => aheadInflight.TryGetValue(id, out var ahead) ? ahead : Task.CompletedTask;
        // "Pause now" cancels this: the running tasks stop their agents and commit their edits, as on Ctrl+C.
        using var stopNow = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var aheadCts = CancellationTokenSource.CreateLinkedTokenSource(stopNow.Token);
        var aheadTask = _options.Tasks is null ? Task.CompletedTask : Task.Run(() => TriageAheadAsync(aheadCts.Token), CancellationToken.None);

        // Autopilot mode: after each merge and at each self-check the master looks at the parked tasks again, one
        // at a time in the background; what it puts back is taken into this run's queue again.
        var recheck = state is not null && _options.Tasks is { } recheckTasks
            ? new PoolParkedRecheck(state, pool, recheckTasks, _options.Config, clock, _options.Master, _options.RiskPaths)
            : null;
        var mergedAt = new System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        // Each put-back and each start gets the next number, so a put-back is never cleaned up after its task started.
        var putBack = new System.Collections.Concurrent.ConcurrentQueue<(string Id, long Seq)>();
        var startedSeq = new System.Collections.Concurrent.ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        long seq = 0;
        // The time each task was last seen added to the queue, to notice a task a person put back.
        var queuedAt = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var recheckTask = Task.CompletedTask;
        var recheckAgain = false;

        // ADR 0054: a task signal with the verdict "problem" becomes one decision of the master while Autopilot mode is
        // on, in the background. A park stops only that task's run, through its own cancellation source.
        var signalActor = state is not null
            ? new TaskSignalActor(state, pool, _options.Tasks, _options.Master, _options.Config, () => _options.RiskPaths?.Invoke() ?? [], clock)
            : null;
        var taskStops = new System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);
        var signalParked = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var openSignals = new System.Collections.Concurrent.ConcurrentQueue<(TaskSignal Signal, int Tries)>();
        var signalTask = Task.CompletedTask;
        long signalsNotBefore = 0;

        try
        {
        while (!ct.IsCancellationRequested)
        {
            if (!stopNow.IsCancellationRequested && state?.CurrentPause() is { } hardPause && PoolStateStore.StopsRunningTasks(hardPause))
            {
                stopped = PersonPauseNowStop;
                stoppedByPause = true;
                await stopNow.CancelAsync().ConfigureAwait(false);
            }

            // A pause that stopped new tasks (infrastructure, budget) ends by itself: when its time has passed or a person
            // removed it (Resume now, "pool resume"), the run records Resume and starts new tasks again.
            if (pauseResumable && stopped is not null && !stopNow.IsCancellationRequested && state is not null)
            {
                var pausedNow = state.CurrentPause();
                if (pausedNow is null || (!PoolStateStore.IsPersonPause(pausedNow) && pausedNow.RetryAt is { } due && due <= clock.GetUtcNow()))
                {
                    if (pausedNow is not null)
                    {
                        state.Resume();
                    }

                    Record(PoolRunEvent.Resume);
                    foreach (var again in stoppedIds)
                    {
                        handled.Remove(again);
                        failedIds.Remove(again);
                        finished.Remove(again);
                        notReached.RemoveAll(n => n.StartsWith(again + ": stopped here.", StringComparison.Ordinal));
                    }

                    stoppedIds.Clear();
                    stopped = null;
                    stoppedByPause = false;
                    stoppedByUsageLimit = false;
                    pauseResumable = false;
                }
                else if (PoolStateStore.IsPersonPause(pausedNow))
                {
                    pauseResumable = false;
                }
            }

            // Task 663: while a pause record exists, every waiting task says so instead of "all N slot(s) are busy".
            HoldForPause();

            // A task this run already handled that is back in the queue with a newer time was put back by a person
            // ("pool unpark", "pool add"): it is taken like a put-back of the master. One still parked stays for a person.
            var readded = new List<string>();
            foreach (var entry in pool.List())
            {
                if (queuedAt.TryGetValue(entry.WorkItemId, out var seenAt) && entry.AddedAt > seenAt && handled.Contains(entry.WorkItemId))
                {
                    readded.Add(entry.WorkItemId);
                }

                queuedAt[entry.WorkItemId] = entry.AddedAt;
            }

            if (readded.Count > 0)
            {
                var parkedNow = state?.Parked().Select(p => p.WorkItemId).ToHashSet(StringComparer.Ordinal) ?? [];
                foreach (var again in readded.Where(r => !parkedNow.Contains(r)))
                {
                    putBack.Enqueue((again, Interlocked.Increment(ref seq)));
                }
            }

            // Tasks the master put back since the last turn may run again in this run. A task that runs, or was
            // started after its put-back, already counts as put back: its state is left alone.
            while (putBack.TryDequeue(out var entry))
            {
                var back = entry.Id;
                if (running.Values.Any(r => r.Id == back) || (startedSeq.TryGetValue(back, out var startSeq) && startSeq > entry.Seq))
                {
                    continue;
                }

                handled.Remove(back);
                failedIds.Remove(back);
                forPerson.Remove(back);
                parkedBehind.Remove(back);
                finished.Remove(back);
                infos.Remove(back);
                parked.RemoveAll(p => p.WorkItemId == back);
                needsHuman.RemoveAll(r => r.WorkItemId == back);
            }

            // Read the queue again: a task added, unparked or moved by a person takes effect at once, and a task
            // removed while it waits is never started. Tasks this run already started or parked are not added again.
            await DropGoneParkedAsync(ct).ConfigureAwait(false);
            var inPool = (await DropGoneAsync(pool.List().Select(e => e.WorkItemId).ToList(), ct, id => running.Values.Any(r => r.Id == id)).ConfigureAwait(false)).ToList();
            // A task this run handled and removed from the pool that is in the pool again (unparked, retried from the
            // site, added again) was put back by a person: it is a new task for this run and gets a slot like any other.
            var inPoolSet = inPool.ToHashSet(StringComparer.Ordinal);
            foreach (var h in handled.ToList())
            {
                if (running.Values.Any(r => r.Id == h))
                {
                    continue;
                }

                if (!inPoolSet.Contains(h))
                {
                    handledGone.Add(h);
                }
                else if (handledGone.Remove(h))
                {
                    handled.Remove(h);
                    failedIds.Remove(h);
                    forPerson.Remove(h);
                    parkedBehind.Remove(h);
                    finished.Remove(h);
                    infos.Remove(h);
                    parked.RemoveAll(p => p.WorkItemId == h);
                    needsHuman.RemoveAll(r => r.WorkItemId == h);
                    lastWait.Remove(h);
                }
            }

            var current = inPool.Where(id => !handled.Contains(id) && !running.Values.Any(r => r.Id == id)).ToList();
            foreach (var gone in pending.Except(current, StringComparer.Ordinal).ToList())
            {
                state?.ClearSlot(gone);
                lastWait.Remove(gone);
            }

            pending = PoolOrder.StartedFirst(current, state?.StartedTasks() ?? new HashSet<string>());

            // Fill the free slots, in run order (started tasks first, ADR 0075), with tasks that may start now.
            if (stopped is null)
            {
                var slots = Math.Clamp(_options.Config().Concurrency, 1, PoolConfig.MaxConcurrency);
                reviewHeld.Clear();

                // A task whose paths are only the project's writable paths may have been triaged since (by its own
                // run, which holds a slot while it triages): look again, so tasks with disjoint paths start together.
                foreach (var known in infos.Where(p => p.Value.PathSource == PathSource.Project).Select(p => p.Key).ToList())
                {
                    infos.Remove(known);
                    await InfoAsync(known).ConfigureAwait(false);
                }

                for (var i = 0; i < pending.Count && stopped is null;)
                {
                    var id = pending[i];
                    if (limit is { } max && tried >= max)
                    {
                        break;
                    }

                    // A person may pause the pool while it runs: no new task starts, the started ones finish.
                    if (state?.CurrentPause() is { } personPause && PoolStateStore.IsPersonPause(personPause))
                    {
                        stopped = PersonPauseStop;
                        stoppedByPause = true;
                        break;
                    }

                    if (deadline is { } end && clock.GetUtcNow() >= end)
                    {
                        stopped = $"The stop time {_options.Until:HH\\:mm} was reached.";
                        break;
                    }

                    if (BudgetProblem() is { } problem)
                    {
                        stopped = problem;
                        // Unattended, BudgetProblem has just written the budget pause: the run may resume from it. Not
                        // read back from the store, where a person may already have removed it ("Resume now"); the top
                        // of the loop then resumes at once, and a person pause set since ends the run there.
                        pauseResumable = unattended && state is not null;
                        break;
                    }

                    // Task 747: a task the master's decision limit holds waits in the queue until the window has room.
                    if (decisionHeld.Contains(id))
                    {
                        if (!decisionLimit.HasRoom())
                        {
                            SetWait(id, decisionLimit.WaitText());
                            i++;
                            continue;
                        }

                        decisionHeld.Remove(id);
                    }

                    var info = await InfoAsync(id).ConfigureAwait(false);
                    await RefreshClosedDependenciesAsync(info, ct).ConfigureAwait(false);
                    var wait = WaitReason(id, info, out var heldBy);
                    rootWaits.Remove(id);
                    if (wait is not null)
                    {
                        var setupRefusal = wait.StartsWith(SetupRefusalPrefix, StringComparison.Ordinal);
                        if (setupRefusal || heldBy is { Root: not null })
                        {
                            var why = setupRefusal ? wait[SetupRefusalPrefix.Length..].Trim() : wait;
                            // A setup refusal carries the setup task's own words, which decide what the re-check does with it.
                            parked.Add(setupRefusal
                                ? Park(id, null, why, ParkCodes.ForText(why, ParkCode.SetupRefused))
                                : Park(id, null, why, ParkCode.DependencyParked));
                            if (!setupRefusal)
                            {
                                // Its own dependents follow it to the same root (task 746).
                                parkedBehind[id] = heldBy!.Value.Root!;
                            }

                            Record(PoolRunEvent.TaskParked, id, setupRefusal ? "setup warning" : "dependency failed");
                            pending.RemoveAt(i);
                            handled.Add(id);
                            state?.ClearSlot(id);
                            pool.Remove(id);
                            handledGone.Add(id);
                            continue;
                        }

                        if (heldBy is { ParkedRoot: true })
                        {
                            rootWaits.Add(id);
                        }

                        SetWait(id, wait);
                        i++;
                        continue;
                    }

                    // pool.maxWaitingForYou: too many tasks wait for a person, so no new task starts. The task stays queued
                    // (never parked) with a wait text; running tasks go on. 0 is off and reads nothing.
                    if (_options.Config().MaxWaitingForYou is > 0 and var youLimit)
                    {
                        var youNow = WaitingForYou();
                        if (youNow >= youLimit)
                        {
                            reviewHeld.Add(id);
                            SetWait(id, PoolWaiting.ReviewLimitText(youNow, youLimit));
                            i++;
                            continue;
                        }
                    }

                    if (running.Count >= slots)
                    {
                        SetWait(id, state?.CurrentPause() is { } slotPause ? PoolWaiting.PauseText(slotPause, clock.LocalTimeZone) : $"all {slots} slot(s) are busy");
                        i++;
                        continue;
                    }

                    // The first agent always starts; one more waits while the machine is over a limit.
                    if (running.Count > 0 && BusyReason() is { } busy)
                    {
                        SetWait(id, busy);
                        i++;
                        continue;
                    }

                    pending.RemoveAt(i);
                    handled.Add(id);
                    startedIds[id] = true;
                    startedSeq[id] = Interlocked.Increment(ref seq);
                    tried++;
                    lastWait.Remove(id);
                    var started = clock.GetUtcNow();

                    // The lowest slot number no running task holds, so the numbers shown are the real slots.
                    var slot = Enumerable.Range(1, slots).First(n => running.Values.All(r => r.Slot != n));
                    // Task 817: the time it was queued, parked or paused until now is not its own.
                    state?.EndTaskIdle(id, started);
                    state?.SetSlot(id, "running", $"slot {slot}", started);
                    Record(PoolRunEvent.SlotGranted, id, $"slot {slot}");
                    SyncTask(id, Autopilot.Core.Config.SyncEvents.Started, "started");
                    signalParked.TryRemove(id, out _);
                    ClearPersonStop(id);
                    var taskStop = CancellationTokenSource.CreateLinkedTokenSource(stopNow.Token);
                    taskStops[id] = taskStop;
                    running[Work(id, unattended, (w, k) => Reserve(w, k), decisions, bugs, cleanedUp, decisionLimit, Record, AheadWaitAsync, taskStop.Token)] = (id, started, slot);
                }
            }

            // A run that takes no new tasks on purpose says so on the slot row of each queued task.
            var holdReason = stopped is not null
                ? $"starts after the current tasks: the run takes no new tasks ({stopped.TrimEnd('.')})"
                : limit is { } cap && tried >= cap ? $"starts after the current tasks: the run's limit of {cap} task(s) is reached" : null;
            // While a pause record exists, the pause text stays on every slot (set by HoldForPause); it is not overwritten.
            if (holdReason is not null && state?.CurrentPause() is null)
            {
                foreach (var queued in pending)
                {
                    SetWait(queued, holdReason);
                }
            }

            // The tasks that still wait (the others have their slot) are the ones worth triaging ahead of time.
            Volatile.Write(ref queuedNow, [.. pending]);

            if (running.Count == 0)
            {
                // A re-check of the parked tasks may still put tasks back: wait for it and look at the queue again.
                if (!recheckTask.IsCompleted || !putBack.IsEmpty)
                {
                    await recheckTask.ConfigureAwait(false);
                    continue;
                }

                // Tasks that wait for a root the re-check may still put back (task 746), and the tasks that wait for them,
                // stay queued; the re-check is asked once in this run whether the root can come back now.
                var waitingForRoot = RootWaiters();
                var waitingForLimit = Waiters(decisionHeld);
                if (waitingForRoot.Count > 0 && !recheckedForWaits && stopped is null)
                {
                    recheckedForWaits = true;
                    Recheck();
                    if (!recheckTask.IsCompleted)
                    {
                        await recheckTask.ConfigureAwait(false);
                        continue;
                    }
                }

                // Tasks the decision limit holds (task 747), and their dependents, stay queued.
                // Tasks pool.maxWaitingForYou holds, and their dependents, stay queued the same way.
                var waitingForReview = Waiters(reviewHeld);
                // Task 804: so do the tasks that wait for a task of another release; only that release's run can merge it.
                var waitingForRelease = Waiters(pending.Where(p => infos.TryGetValue(p, out var known) && known.DependsOn.Any(QueuedForOtherRelease)).ToHashSet(StringComparer.Ordinal));
                bool StaysQueued(string p) => waitingForRoot.Contains(p) || waitingForLimit.Contains(p) || waitingForReview.Contains(p) || waitingForRelease.Contains(p);
                var limitReached = limit is { } m && tried >= m;

                // Unattended, a run with nothing else to do waits for the master's decision window, as for a slot: the
                // held tasks start as soon as it has room. Not past --until; a pause or Ctrl+C still ends the run.
                var waitForWindow = unattended && stopped is null && !limitReached && waitingForLimit.Count > 0 && pending.All(StaysQueued)
                    && decisionLimit.HasRoomBy(deadline);
                if (!waitForWindow)
                {
                    if (pending.Any(p => !StaysQueued(p)) && stopped is null && !limitReached)
                    {
                        // Nothing runs and nothing can start: tasks that wait on each other.
                        foreach (var id in pending.Where(p => !StaysQueued(p)).ToList())
                        {
                            parked.Add(Park(id, null, "It waits for tasks that can never finish first (a dependency cycle).", ParkCode.DependencyCycle));
                            Record(PoolRunEvent.TaskParked, id, "dependency cycle");
                            handled.Add(id);
                            state?.ClearSlot(id);
                            pool.Remove(id);
                            handledGone.Add(id);
                        }

                        pending.RemoveAll(p => !StaysQueued(p));
                    }

                    break;
                }
            }

            // While tasks wait for a slot, look again now and then: a person may have raised the concurrency.
            // The pool also beats now and then, so a run that dies is noticed.
            beat.Touch();

            if (selfCheck?.Tick(runId) is not null)
            {
                Recheck();
            }

            foreach (var signal in selfCheck?.TakeSignals() ?? [])
            {
                openSignals.Enqueue((signal, 0));
            }

            ActOnSignals();
            await StopByPersonAsync().ConfigureAwait(false);

            var waiting = new List<Task>(running.Keys);
            waiting.Add(Task.Delay(Min(_options.PollInterval, _options.HeartbeatInterval), ct));

            var woken = await Task.WhenAny(waiting).ConfigureAwait(false);
            if (woken is not Task<Processed> completed)
            {
                continue;
            }

            var (doneId, doneStarted, _) = running[completed];
            running.Remove(completed);
            state?.ClearSlot(doneId);
            if (taskStops.TryRemove(doneId, out var doneStop))
            {
                doneStop.Dispose();
            }

            Processed outcome;
            try
            {
                outcome = await completed.ConfigureAwait(false);
                if (signalParked.TryRemove(doneId, out _) && outcome.Bucket != BucketParked)
                {
                    // The run ended by itself before the stop reached it: its own outcome stands, the park does not.
                    state?.Unpark(doneId);
                    if (outcome.Keep)
                    {
                        pool.Add(doneId);
                    }
                }
            }
            catch (OperationCanceledException) when (!stopNow.IsCancellationRequested && signalParked.TryRemove(doneId, out var signalReason))
            {
                // The master parked the task after a task signal: its run was stopped, its work is saved on its branch.
                _options.AgentRuns?.StopRunning(doneId, signalReason == PoolStateStore.PersonSlotStopReason ? "stopped by a person" : "stopped by the pool master");
                outcome = new Processed(BucketParked, new ImplementResult(doneId, ImplementOutcome.Failed, signalReason), null, false, signalReason);
            }
            catch (OperationCanceledException) when (stopNow.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                _options.AgentRuns?.StopRunning(doneId, "stopped by a person (Pause now)");
                outcome = new Processed(BucketStopped, null, PersonPauseNowStop, true, "Stopped by \"Pause now\": the work is saved and the next run goes on from it.");
            }

            // Task 817: from now on the task is not worked on, until it gets a slot again.
            state?.StartTaskIdle(doneId, IdleKind(outcome), clock.GetUtcNow());
            finished.Add(doneId);
            switch (outcome.Bucket)
            {
                case BucketStopped:
                    var firstStop = stopped is null;
                    stopped ??= outcome.StopBecause;
                    if (firstStop && unattended && (outcome.Paused || (state?.CurrentPause() is { } stopPause && !PoolStateStore.IsPersonPause(stopPause))))
                    {
                        pauseResumable = true;
                    }

                    if (pauseResumable)
                    {
                        stoppedIds.Add(doneId);
                    }

                    if (unattended && outcome.Message == Evals.UsageLimit.Reason)
                    {
                        stoppedByPause = true;
                        stoppedByUsageLimit = true;
                    }

                    notReached.Add($"{doneId}: stopped here. {outcome.Message ?? outcome.StopBecause}");
                    failedIds.Add(doneId);
                    break;
                case BucketSkipped:
                    notReached.Add($"{doneId}: {outcome.Message}");
                    break;
                case BucketHeld:
                    // Task 747: the task stays in the pool and waits for the master's decision window; nothing is parked
                    // and its dependents keep waiting for it. It starts again in this run once the window frees a place.
                    // Its next start is the same task again, so it is not counted twice against --limit.
                    handled.Remove(doneId);
                    finished.Remove(doneId);
                    tried--;
                    decisionHeld.Add(doneId);
                    lastWait.Remove(doneId);
                    SetWait(doneId, outcome.Message ?? decisionLimit.WaitText());
                    break;
                case BucketReport:
                    // The report is written and the task stays open for a person; the pool is done with it.
                    pool.Remove(doneId);
                    handledGone.Add(doneId);
                    break;
                default:
                    runs.Record(outcome.Result!, doneStarted, null, _options.ResolveModels?.Invoke(doneId));
                    pool.Remove(doneId);
                    handledGone.Add(doneId);
                    switch (outcome.Bucket)
                    {
                        case BucketDone:
                            done.Add(outcome.Result!);
                            mergedAt[doneId] = clock.GetUtcNow();
                            // The event says where the merge went ("Merged into <branch> as <sha>"): the Tasks page shows the task as Merged from it.
                            Record(PoolRunEvent.TaskMerged, doneId, outcome.Message);
                            await ReleaseCheckAsync().ConfigureAwait(false);
                            Recheck();
                            break;
                        case BucketNeedsHuman:
                            needsHuman.Add(outcome.Result!);
                            failedIds.Add(doneId);
                            forPerson.Add(doneId);
                            break;
                        case BucketParked:
                            parked.Add(new ParkedTask(doneId, null, outcome.Message ?? outcome.Result!.Message, clock.GetUtcNow()));
                            Record(PoolRunEvent.TaskParked, doneId, outcome.Message ?? outcome.Result!.Message);
                            failedIds.Add(doneId);
                            if (state is null)
                            {
                                // Without a store nothing puts the task back: its dependents are parked behind it.
                                forPerson.Add(doneId);
                            }

                            // Autopilot mode looks at a new park at once: used-up retries and "already done" need no merge.
                            Recheck();
                            break;
                        default:
                            rejected.Add(outcome.Result!);
                            failedIds.Add(doneId);
                            forPerson.Add(doneId);
                            break;
                    }

                    Notify(doneId, outcome.Bucket switch
                    {
                        // Merged, but the gate left notes (warnings or a high-risk finding) a person should look at.
                        BucketDone when outcome.Result?.Decision is { } d && (d.HighRisk || d.Warnings.Count > 0) => WebhookEvents.DoneNeedsCheck,
                        BucketDone => WebhookEvents.Done,
                        BucketNeedsHuman or BucketParked => WebhookEvents.NeedsHuman,
                        _ => WebhookEvents.Failed,
                    }, outcome.Result?.Location);

                    switch (outcome.Bucket)
                    {
                        case BucketDone:
                            if (!string.IsNullOrWhiteSpace(outcome.Result?.Location))
                            {
                                SyncTask(doneId, Autopilot.Core.Config.SyncEvents.PullRequest, "pull-request", outcome.Result?.BranchName, outcome.Result?.Location);
                            }

                            SyncTask(doneId, Autopilot.Core.Config.SyncEvents.Merged, "merged", outcome.Result?.BranchName, outcome.Result?.Location, outcome.Message);
                            SyncTask(doneId, Autopilot.Core.Config.SyncEvents.Done, "done", outcome.Result?.BranchName, outcome.Result?.Location);
                            break;
                        case BucketNeedsHuman:
                        case BucketParked:
                            SyncTask(doneId, Autopilot.Core.Config.SyncEvents.NeedsHuman, "needs-human", outcome.Result?.BranchName, outcome.Result?.Location,
                                outcome.Message ?? outcome.Result?.Message);
                            break;
                        default:
                            SyncTask(doneId, Autopilot.Core.Config.SyncEvents.Failed, "failed", outcome.Result?.BranchName, outcome.Result?.Location,
                                outcome.Message ?? outcome.Result?.Message);
                            break;
                    }

                    break;
            }
        }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Whatever went wrong, the report is still written and the exit code follows the result.
            stopped ??= IsDatabaseBusy(ex)
                ? $"Infrastructure stop: database busy in {StoreNameOf(ex)}. Another process held the workspace database longer than the wait ({ex.Message}). Start the pool again."
                : $"The pool stopped on an unexpected error: {ex.GetType().Name}: {ex.Message}";
            crashed = true;
        }
        finally
        {
            // Stopped from outside (Ctrl+C): each task stops its agent and commits what it had not committed. The
            // process must not exit before that is done.
            if (ct.IsCancellationRequested && running.Count > 0)
            {
                await Process.ProcessRunner.WaitAtMostAsync(Task.WhenAll(running.Keys), TimeSpan.FromMinutes(1)).ConfigureAwait(false);
                foreach (var cut in running.Values)
                {
                    state?.StartTaskIdle(cut.Id, TaskWaitKinds.Queued, clock.GetUtcNow());
                }
            }
        }

        // A slow webhook gets a short grace period at the end of the run, never more.
        await Process.ProcessRunner.WaitAtMostAsync(Task.WhenAll(deliveries), TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        await recheckTask.ConfigureAwait(false);
        await signalTask.ConfigureAwait(false);
        foreach (var left in taskStops.Values)
        {
            left.Dispose();
        }

        await aheadCts.CancelAsync().ConfigureAwait(false);
        await aheadTask.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        try
        {
            state?.ClearSlots();
        }
        catch (Exception ex) when (stopped is not null && IsDatabaseBusy(ex))
        {
            // The stop is already an infrastructure stop for a busy database; the slots go stale and the next run clears them.
        }

        // "All tasks were worked" only when tasks were worked (done, parked or sent to a person). A run whose agent
        // failed and that worked nothing ends as failed, with the reason.
        var worked = done.Count(r => !agentFailed.ContainsKey(r.WorkItemId))
            + parked.Count(p => !agentFailed.ContainsKey(p.WorkItemId))
            + needsHuman.Count(r => !agentFailed.ContainsKey(r.WorkItemId));
        if (!agentFailed.IsEmpty && worked == 0)
        {
            var first = agentFailed.OrderBy(kv => kv.Key, StringComparer.Ordinal).First();
            Record(PoolRunEvent.Fail, null, $"The agent could not run: {first.Value}");
        }
        else if (!stoppedByUsageLimit)
        {
            // A run a usage limit stopped stays paused: its tasks were not all worked.
            Record(PoolRunEvent.WorkFinished);
        }

        Record(PoolRunEvent.RunFinished, null, stopped);
        foreach (var id in pending)
        {
            notReached.Add(stopped is not null
                ? $"{id}: not started. {stopped}"
                : limit is { } reached && tried >= reached ? $"{id}: not started, the limit of {limit} was reached."
                : $"{id}: not started, it {(lastWait.TryGetValue(id, out var waited) ? waited : "waits for a task that is parked")}; it stays queued.");
        }

        // A usage limit ends the run; a scheduled start goes on with the queue after the reset. Not past --until.
        if (unattended && _options.ScheduleRestart is { } scheduleRestart
            && state?.CurrentPause() is { Reason: Evals.UsageLimit.Reason, RetryAt: { } restartAt }
            && (deadline is null || restartAt < deadline))
        {
            var left = limit is { } cap ? cap - (done.Count + rejected.Count + parked.Count + needsHuman.Count) : (int?)null;
            if (left is null or > 0)
            {
                string? problem;
                try
                {
                    problem = await scheduleRestart(restartAt, left, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    problem = ex.Message;
                }

                var when = TimeZoneInfo.ConvertTime(restartAt, clock.LocalTimeZone).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                stopped = problem is null
                    ? $"{stopped} The pool is scheduled to start again after {when}."
                    : $"{stopped} No start could be scheduled ({problem}). Start the pool by hand after {when}.";
            }
        }

        var result = new PoolRunResult(done, rejected, needsHuman, notReached, stopped, Path.Combine(reportFolder, ReportFileName))
        {
            Parked = parked,
            Decisions = decisions,
            Bugs = bugs,
            AgentRuns = agentRuns,
            Unattended = unattended,
            Recovered = recovered,
            CleanedUp = cleanedUp,
        };
        Directory.CreateDirectory(reportFolder);
        var finishedAt = clock.GetUtcNow();
        var report = Report(result, finishedAt);
        await File.WriteAllTextAsync(result.ReportPath!, report, ct).ConfigureAwait(false);
        if (_options.History is { } history)
        {
            var end = crashed ? PoolRunEnd.Failed
                : stopped is null ? PoolRunEnd.Done
                : stoppedByPause ? PoolRunEnd.Paused
                : PoolRunEnd.Stopped;
            history.Add(new PoolRunHistoryRecord(
                runId, projectKey, runStartedAt, finishedAt, end,
                _options.IntegrationBranch?.Invoke(), _options.FinalPrUrl?.Invoke(),
                done.Count, rejected.Count, parked.Count, needsHuman.Count, agentRuns,
                _options.UsagePercent?.Invoke(), report));
        }

        return result;

        // Task 852: a person stopped one slot from the task panel. The park is stored first; stopping the run makes the
        // task leave its slot as parked (interrupted), the way a park after a task signal does. The other slots go on.
        async Task StopByPersonAsync()
        {
            if (state is null)
            {
                return;
            }

            IReadOnlyList<string> asked;
            try
            {
                asked = state.TakeSlotStops();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A failing read never stops the pool: the person can ask again.
                return;
            }

            foreach (var id in asked)
            {
                if (!taskStops.TryGetValue(id, out var stop) || signalParked.ContainsKey(id))
                {
                    continue;
                }

                try
                {
                    state.Park(id, null, PoolStateStore.PersonSlotStopReason, clock.GetUtcNow(), ParkCode.Interrupted);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Without its park stored the task is not stopped: it keeps running and the person can ask again.
                    continue;
                }

                signalParked[id] = PoolStateStore.PersonSlotStopReason;
                try
                {
                    await stop.CancelAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    // The task ended at this moment; the loop sorts its outcome out.
                }
            }
        }

        void ClearPersonStop(string id)
        {
            try
            {
                state?.ClearSlotStop(id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // An old request that stays is dropped at the next turn, when the task is not running.
            }
        }

        // Starts a re-check of the parked tasks (rules in PoolParkedRecheck) when Autopilot mode may put tasks back.
        // Only one runs at a time; a call while one runs makes it look once more when it is done.
        // Hands the open task signals to the master, one background pass at a time. Nothing happens while the run is
        // attended or stopped; the actor itself does nothing while Autopilot mode is off.
        void ActOnSignals()
        {
            if (signalActor is null || openSignals.IsEmpty || !signalTask.IsCompleted || clock.GetUtcNow().UtcTicks < Interlocked.Read(ref signalsNotBefore))
            {
                return;
            }

            if (!unattended || stopped is not null)
            {
                openSignals.Clear();
                return;
            }

            var count = openSignals.Count;
            signalTask = Task.Run(() => ActOnSignalsAsync(count, aheadCts.Token), CancellationToken.None);
        }

        async Task ActOnSignalsAsync(int count, CancellationToken token)
        {
            for (var i = 0; i < count && openSignals.TryDequeue(out var open); i++)
            {
                try
                {
                    var result = await signalActor!.DecideAsync(open.Signal,
                        task =>
                        {
                            if (!decisionLimit.TryReserve())
                            {
                                return false;
                            }

                            if (Reserve(task, "master", pause: false) is not null)
                            {
                                decisionLimit.Unused();
                                return false;
                            }

                            return true;
                        },
                        (task, decided) =>
                        {
                            if (decided)
                            {
                                decisionLimit.Made(task);
                            }
                            else
                            {
                                decisionLimit.Unused();
                            }
                        },
                        token).ConfigureAwait(false);
                    if (result.Decision is { } decision)
                    {
                        lock (decisions) { decisions.Add(decision); }
                    }

                    if (result.Outcome == SignalOutcomes.Park)
                    {
                        // The park is stored; stopping the run makes the task leave its slot as parked.
                        signalParked[open.Signal.TaskId] = result.Message;
                        if (taskStops.TryGetValue(open.Signal.TaskId, out var stop))
                        {
                            try
                            {
                                await stop.CancelAsync().ConfigureAwait(false);
                            }
                            catch (ObjectDisposedException)
                            {
                                // The task ended at this moment; the loop sorts its outcome out.
                            }
                        }
                    }
                    else if (result.Again && open.Tries + 1 < MaxSignalTries)
                    {
                        // No room for a decision, or no answer: asked again after the shortest self-check interval.
                        openSignals.Enqueue((open.Signal, open.Tries + 1));
                        Interlocked.Exchange(ref signalsNotBefore, (clock.GetUtcNow() + TimeSpan.FromMinutes(PoolConfig.MinSelfCheckMinutes)).UtcTicks);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A failing decision never stops the pool: the signal stays written and shown.
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        void Recheck()
        {
            var config = _options.Config();
            if (recheck is null || !unattended || !config.Master.Enabled || _options.Master is null || stopped is not null)
            {
                return;
            }

            lock (putBack)
            {
                if (!recheckTask.IsCompleted)
                {
                    recheckAgain = true;
                    return;
                }

                recheckTask = Task.Run(() => RecheckAsync(aheadCts.Token), CancellationToken.None);
            }
        }

        async Task RecheckAsync(CancellationToken token)
        {
            while (true)
            {
                try
                {
                    // Each put-back is handed over at once, before its task is in the queue again.
                    await recheck!.RunAsync(MergedSince, (w, k) => Reserve(w, k, pause: false),
                        decisionLimit, token,
                        decision =>
                        {
                            lock (decisions) { decisions.Add(decision); }
                            putBack.Enqueue((decision.WorkItemId, Interlocked.Increment(ref seq)));
                        }).ConfigureAwait(false);

                    // Autopilot mode: the master also decides the process-improvement questions of the Inbox (ADR 0059).
                    if (_options.Master is { } inboxMaster && state is not null && _options.Tasks is { } inboxTasks)
                    {
                        var made = await new ProcessImprovementReview(state, pool, inboxTasks, _options.Config, clock, inboxMaster)
                            .RunAsync((w, k) => Reserve(w, k, pause: false), decisionLimit, token).ConfigureAwait(false);
                        lock (decisions) { decisions.AddRange(made); }
                        var checks = await new WeeklyCheckReview(state, pool, inboxTasks, _options.Config, clock, inboxMaster)
                            .RunAsync((w, k) => Reserve(w, k, pause: false), decisionLimit, token).ConfigureAwait(false);
                        lock (decisions) { decisions.AddRange(checks); }
                    }
                }
                catch (Exception)
                {
                    // A failing re-check never stops the pool: the tasks stay parked for a person.
                }

                lock (putBack)
                {
                    if (!recheckAgain || token.IsCancellationRequested)
                    {
                        return;
                    }

                    recheckAgain = false;
                }
            }
        }

        bool MergedSince(string id, DateTimeOffset since) =>
            (mergedAt.TryGetValue(id, out var at) && at > since)
            || (_options.Events?.MergesAndParks().Any(e => e.Event == PoolRunEvent.TaskMerged && e.TaskId == id && e.At > since) ?? false);

        // Triages the queued tasks that have no valid stored triage, in queue order, up to pool.triage.concurrency
        // at a time. Each triage counts against the budget. Ends when the run ends, is cancelled or stops.
        async Task TriageAheadAsync(CancellationToken token)
        {
            var tasks = _options.Tasks!;
            var attempted = new HashSet<string>(StringComparer.Ordinal);
            var dependencies = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            var active = new List<Task>();

            // A task whose depends-on task is still in the pool is not triaged ahead: the code it builds on is not there
            // yet, so triage could only ask a person to wait. It is triaged once its dependencies have left the pool.
            async Task<bool> WaitsForDependencyAsync(string id)
            {
                if (!dependencies.TryGetValue(id, out var ids))
                {
                    try
                    {
                        ids = (await tasks.DescribeAsync(id, token).ConfigureAwait(false))?.DependsOn ?? [];
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        ids = [];
                    }

                    dependencies[id] = ids;
                }

                if (ids.Count == 0)
                {
                    return false;
                }

                var queued = pool.List().Select(e => e.WorkItemId).ToHashSet(StringComparer.Ordinal);
                return ids.Any(queued.Contains);
            }

            try
            {
                while (!token.IsCancellationRequested && stopped is null)
                {
                    active.RemoveAll(t => t.IsCompleted);
                    var width = Math.Max(1, _options.Config().Triage.Concurrency);
                    var queued = Volatile.Read(ref queuedNow);
                    var started = false;
                    if (active.Count < width)
                    {
                        foreach (var id in queued)
                        {
                            if (attempted.Contains(id) || await WaitsForDependencyAsync(id).ConfigureAwait(false))
                            {
                                continue;
                            }

                            attempted.Add(id);

                            // Task 861: a task the integration branch already holds gets no agent, also not an early triage.
                            if (await tasks.IntegratedAsync(id, token).ConfigureAwait(false) is not null
                                || (await tasks.TriageStateAsync(id, token).ConfigureAwait(false)).State != PoolTriageState.Missing
                                || _options.TaskLock?.TriageHolder(projectKey, id) is not null)
                            {
                                continue;
                            }

                            // Announce first, then look whether the task's own run has begun: either that run sees
                            // this triage and waits for it, or this step sees the run and leaves the task alone.
                            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                            aheadInflight[id] = done.Task;
                            if (startedIds.ContainsKey(id) || Reserve(id, "triage") is not null)
                            {
                                var budgetOut = !startedIds.ContainsKey(id);
                                aheadInflight.TryRemove(id, out _);
                                done.SetResult();
                                if (budgetOut)
                                {
                                    return;
                                }

                                continue;
                            }

                            var triage = TriageOneAsync(id, done, token);
                            active.Add(triage);
                            started = true;
                            break;
                        }
                    }

                    if (!started)
                    {
                        _options.TriageAheadIdle?.Invoke(queued, active.Count(t => !t.IsCompleted));
                        await Task.Delay(Min(_options.PollInterval, TimeSpan.FromMilliseconds(200)), token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception)
            {
                // A failing look-ahead never stops the pool: a task is triaged by its own run when it is not yet.
            }
            finally
            {
                try { await Task.WhenAll(active).ConfigureAwait(false); } catch (Exception) { }
            }
        }

        async Task TriageOneAsync(string id, TaskCompletionSource done, CancellationToken token)
        {
            try
            {
                var triage = await _options.Tasks!.RetriageAsync(id, token).ConfigureAwait(false);
                // "Already done" is not a question to answer: the task's own run parks it, and the re-check verifies it.
                if (triage.State == PoolTriageState.NeedsHuman && !triage.AlreadyDone)
                {
                    await AnswerAheadAsync(id, triage, token).ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // The task's own run triages it again and reports what is wrong.
            }
            finally
            {
                aheadInflight.TryRemove(id, out _);
                done.TrySetResult();
            }
        }

        // Autopilot mode: the master answers a question background triage just asked, one at a time, within the
        // run's budget and decision cap and the same stayHuman and always-ask rules, and the task is triaged again.
        // A question it must not answer stays in the Inbox; a used-up budget or a master that is down ends the ahead
        // answers without pausing the pool (the task's own run deals with it then).
        async Task AnswerAheadAsync(string id, PoolTriage triage, CancellationToken token)
        {
            var config = _options.Config();
            if (!unattended || !config.Master.Enabled || _options.Master is not { } master || Volatile.Read(ref aheadAnswersOff)
                || PoolSettingsResolver.Resolve(config, state?.Override(), state?.AutopilotMode()).AnswerHumanQuestions?.Value != true)
            {
                return;
            }

            await aheadAnswerGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref aheadAnswersOff) || stopped is not null)
                {
                    return;
                }

                var tasks = _options.Tasks!;
                var info = await tasks.DescribeAsync(id, token).ConfigureAwait(false);
                string? NoPause(string? task, string kind) => Reserve(task, kind, pause: false);
                var parsed = Autopilot.Core.Tasks.TriageQuestion.Resolve(triage.Detail, triage.Options, triage.Recommended);
                var verdict = await AnswerAsync(id, info, triage.Detail, parsed.Options, parsed.Recommended is { } zero ? zero + 1 : null, master, config, NoPause, decisions,
                    decisionLimit, tasks, token).ConfigureAwait(false);
                // The decision limit (task 747) holds every further answer until the window frees a place: the task's own
                // run answers it then.
                if (verdict.Stop is not null || verdict.Down is not null || verdict.Held is not null)
                {
                    Volatile.Write(ref aheadAnswersOff, true);
                    return;
                }

                if (verdict.Park is not null)
                {
                    // Left to a person (stayHuman, the safety net): the question stays in the Inbox.
                    return;
                }

                if (Reserve(id, "triage", pause: false) is not null)
                {
                    Volatile.Write(ref aheadAnswersOff, true);
                    return;
                }

                await tasks.RetriageAsync(id, token).ConfigureAwait(false);
            }
            finally
            {
                aheadAnswerGate.Release();
            }
        }

        async Task<PoolTaskInfo> InfoAsync(string id)
        {
            if (!infos.TryGetValue(id, out var info))
            {
                PoolTaskInfo? described = null;
                try
                {
                    described = _options.Tasks is { } tasks ? await tasks.DescribeAsync(id, ct).ConfigureAwait(false) : null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A task that cannot be read is tried alone; its own run records what is wrong.
                }

                info = described ?? new PoolTaskInfo(id, string.Empty, ["**"], []);
                infos[id] = info;
            }

            return info;
        }

        bool QueuedForOtherRelease(string task) => otherRelease.Contains(task) && pool.List().Any(e => e.WorkItemId == task);

        // The pending tasks that wait for a root the re-check may still put back, directly or through another such task.
        HashSet<string> RootWaiters() => Waiters(rootWaits);

        // The pending tasks in roots, and the pending tasks that wait for one of them, directly or through another such task.
        HashSet<string> Waiters(IReadOnlySet<string> roots)
        {
            var held = new HashSet<string>(pending.Where(roots.Contains), StringComparer.Ordinal);
            for (var grew = true; grew;)
            {
                grew = false;
                foreach (var id in pending)
                {
                    if (!held.Contains(id) && infos.TryGetValue(id, out var waiting) && waiting.DependsOn.Any(held.Contains))
                    {
                        grew = held.Add(id) || grew;
                    }
                }
            }

            return held;
        }

        // Looks up the dependencies of a task (and the roots its parked dependents wait behind) that have a parked record
        // and tells which of them are closed. A dependency without a record holds nothing back, so it needs no look.
        async Task RefreshClosedDependenciesAsync(PoolTaskInfo info, CancellationToken cancel)
        {
            closedDeps.Clear();
            if (_options.Tasks is not { } gate || state is null)
            {
                return;
            }

            var rows = state.Parked().ToDictionary(p => p.WorkItemId, StringComparer.Ordinal);
            var candidates = new HashSet<string>(info.DependsOn, StringComparer.Ordinal);
            candidates.UnionWith(parkedBehind.Values);
            candidates.UnionWith(rows.Values.Where(p => ParkCodes.CodeOf(p) == ParkCode.DependencyParked)
                .Select(p => ParkCodes.DependencyOf(p.Reason)).OfType<string>());
            foreach (var candidate in candidates.Where(c => rows.ContainsKey(c) || parkedBehind.ContainsKey(c)))
            {
                if (await gate.IsGoneAsync(candidate, cancel).ConfigureAwait(false))
                {
                    closedDeps.Add(candidate);
                }
            }
        }

        string? WaitReason(string id, PoolTaskInfo info, out DependencyHold? heldBy)
        {
            heldBy = null;
            if (_options.SetupTask?.Invoke() is { } setupId && !string.Equals(setupId, id, StringComparison.Ordinal))
            {
                return $"{SetupRefusalPrefix} The project was added without a passing build and test. Task {setupId} \"Set up build and test\" must be merged first, or turn the setup warning off on the Pool page.";
            }

            foreach (var dependency in info.DependsOn)
            {
                if (HoldOf(dependency) is { } hold)
                {
                    heldBy = hold;
                    return hold.Text;
                }
            }

            var pool = _options.Config();
            var strict = string.Equals(pool.Overlap, PoolOverlapModes.Strict, StringComparison.OrdinalIgnoreCase);
            foreach (var other in running.Values.Select(r => r.Id))
            {
                // Outside strict mode a task whose paths are not known never waits and is never waited for.
                if (infos.TryGetValue(other, out var otherInfo)
                    && (strict || (info.PathSource != PathSource.Project && otherInfo.PathSource != PathSource.Project))
                    && PathOverlap.Find(info.Paths, otherInfo.Paths, pool.Overlap, pool.SerialPaths) is { } overlap)
                {
                    var why = PathOverlap.Describe(overlap);
                    var unknown = info.PathSource == PathSource.Project ? id : otherInfo.PathSource == PathSource.Project ? other : null;
                    return unknown is null
                        ? $"shares files with task {other} ({why})"
                        : $"shares files with task {other} ({why}); the expected paths of task {unknown} are not known yet, so the project's writable paths stand in";
                }
            }

            return null;
        }

        // The reason names the limit, not the reading, so it does not change at every look.
        string? BusyReason()
        {
            if (_options.MachineLoad is not { } machine)
            {
                return null;
            }

            var limits = _options.Config().Resources;
            var load = machine.Read();
            if (load.CpuPercent is { } cpu && limits.MaxCpuPercent < 100 && cpu > limits.MaxCpuPercent)
            {
                return $"machine busy: CPU is over {limits.MaxCpuPercent}%";
            }

            return load.MemoryPercent is { } memory && limits.MaxMemoryPercent < 100 && memory > limits.MaxMemoryPercent
                ? $"machine busy: memory is over {limits.MaxMemoryPercent}%"
                : null;
        }

        // Task 663: the pause text for every task still pending and every stored waiting slot. Depends-on and decision
        // limit reasons are classified before the pause by PoolWaiting, so they keep their own text there.
        void HoldForPause()
        {
            if (state?.CurrentPause() is not { } paused)
            {
                return;
            }

            var text = PoolWaiting.PauseText(paused, clock.LocalTimeZone);
            var keep = state.Slots()
                .Where(s => s.State == "waiting" && s.Detail is { } d
                    && (d.StartsWith("waits for task ", StringComparison.Ordinal) || d.StartsWith(PoolDecisionLimit.WaitPrefix, StringComparison.Ordinal)))
                .Select(s => s.WorkItemId)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var waiting in pending.Where(p => !keep.Contains(p)).ToList())
            {
                SetWait(waiting, text);
            }

            foreach (var slot in state.Slots().Where(s => s.State == "waiting" && !keep.Contains(s.WorkItemId)))
            {
                SetWait(slot.WorkItemId, text);
            }
        }

        // pool.maxWaitingForYou: the number of tasks the Pool page counts under "Waiting for you", worked out from what the
        // run has (parked records, agent failures, tasks that need an answer) with the one classifier the page uses.
        int WaitingForYou()
        {
            var parkedNow = (state?.Parked() ?? []).ToList();
            foreach (var p in parked.Where(p => parkedNow.TrueForAll(k => k.WorkItemId != p.WorkItemId)))
            {
                parkedNow.Add(p);
            }

            var failures = new Dictionary<string, string>(state?.AgentFailures() ?? new Dictionary<string, string>(), StringComparer.Ordinal);
            foreach (var (failedId, why) in agentFailed)
            {
                failures.TryAdd(failedId, why);
            }

            var answers = needsHuman.Select(r => r.WorkItemId).ToHashSet(StringComparer.Ordinal);
            var ids = pending.Concat(parkedNow.Select(p => p.WorkItemId)).Concat(failures.Keys).Concat(answers).Distinct(StringComparer.Ordinal);
            var queue = ids.Select(id => (id, (string?)(answers.Contains(id) ? "needs an answer" : null)));
            var reasons = PoolWaiting.ClassifyQueue(queue, parkedNow, state?.Slots() ?? [], state?.CurrentPause(), unattended && _options.Config().Master.Enabled, failures);
            return PoolWaiting.Count(reasons).You;
        }

        void SetWait(string id, string reason)
        {
            if (!lastWait.TryGetValue(id, out var last) || last != reason)
            {
                lastWait[id] = reason;
                state?.SetSlot(id, "waiting", reason, clock.GetUtcNow());
                state?.StartTaskIdle(id, reason.StartsWith(PoolDecisionLimit.WaitPrefix, StringComparison.Ordinal) ? TaskWaitKinds.Held
                    : state.CurrentPause() is { IsUsageLimit: true } ? TaskWaitKinds.UsageLimit
                    : TaskWaitKinds.Queued, clock.GetUtcNow());
            }
        }

        string IdleKind(Processed outcome) =>
            outcome.Bucket == BucketParked ? TaskWaitKinds.Parked
            : outcome.Message == Evals.UsageLimit.Reason || state?.CurrentPause() is { IsUsageLimit: true } ? TaskWaitKinds.UsageLimit
            : outcome.Bucket == BucketHeld ? TaskWaitKinds.Held
            : TaskWaitKinds.Queued;

        // Task 746: what a dependency holds a task back with, or null when it does not (it merged, or the pool does not
        // know it). A dependency counts as done only when it is not queued, not running and not parked, in this run or
        // an earlier one. A parked dependency is followed through the dependents parked behind a root to that root: while
        // the re-check may still put the root back, the task waits; when the root is left for a person, the task is parked
        // behind the same root.
        DependencyHold? HoldOf(string dependency)
        {
            // A closed dependency is completed, as a merged one is (its parked record, if any, is stale).
            if (closedDeps.Contains(dependency))
            {
                return null;
            }

            bool Queued(string task) => pending.Contains(task) || running.Values.Any(r => r.Id == task);
            if (Queued(dependency))
            {
                return new($"waits for task {dependency} (depends-on)", null, false);
            }

            // Task 804: queued but not this run's to start. It is not done, so its dependent waits for it.
            if (QueuedForOtherRelease(dependency))
            {
                return new($"waits for task {dependency} (depends-on): it is queued for another release", null, false);
            }

            var rows = state?.Parked().ToDictionary(p => p.WorkItemId, StringComparer.Ordinal) ?? [];
            var root = dependency;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (seen.Add(root))
            {
                var next = parkedBehind.TryGetValue(root, out var behind) ? behind
                    : rows.TryGetValue(root, out var row) && ParkCodes.CodeOf(row) == ParkCode.DependencyParked ? ParkCodes.DependencyOf(row.Reason)
                    : null;
                if (next is null)
                {
                    break;
                }

                root = next;
            }

            var via = root == dependency ? null : dependency;
            if (via is not null && closedDeps.Contains(root))
            {
                // The root is closed: the re-check puts the task parked behind it back.
                return new($"waits for task {dependency} (depends-on): it is parked until task {root} has merged", null, false);
            }

            if (via is not null && Queued(root))
            {
                return new($"waits for task {dependency} (depends-on): it is parked until task {root}, which is queued again, has merged", null, false);
            }

            if (forPerson.Contains(root))
            {
                return new(ParkTexts.DependencyFailed(root, via), root, false);
            }

            if (!rows.TryGetValue(root, out var rootRow))
            {
                // The root is not parked: it merged (the re-check puts the parked task in between back), or it was put back
                // and is about to be queued again. A dependency that did not start in this run holds nothing back.
                return via is not null ? new($"waits for task {dependency} (depends-on): it is parked until task {root} has merged", null, false)
                    : failedIds.Contains(root) ? new($"waits for task {root} (depends-on)", null, false)
                    : null;
            }

            var config = _options.Config();
            var recheckable = recheck is not null && unattended && config.Master.Enabled && _options.Master is not null;
            return recheckable && recheck!.MayPutBack(rootRow)
                ? new($"waits for task {root} (depends-on): it is parked, and the pool may still put it back", null, true)
                : new(ParkTexts.DependencyFailed(root, via), root, false);
        }

        ParkedTask Park(string id, string? category, string reason, ParkCode code)
        {
            var at = clock.GetUtcNow();
            state?.Park(id, category, reason, at, code);
            return new ParkedTask(id, category, reason, at, ParkCodes.Name(code));
        }
    }

    private Processed Integrated(ImplementResult result, IntegrationResult? merged)
    {
        if (merged is null || merged.Merged)
        {
            return new Processed(BucketDone, result, null, false, merged?.Message);
        }

        var code = ParkCodes.ForText(merged.Message, ParkCode.Interrupted);
        _options.State?.Park(result.WorkItemId, null, merged.Message, _options.Clock.GetUtcNow(), code);
        if (code is ParkCode.MergeUndone or ParkCode.MergeUndoneInfrastructure or ParkCode.MergeUndoneNotReady)
        {
            // Task 681: a regression link only; the park and the re-check are not changed by it.
            _options.State?.RecordRegression(result.WorkItemId, merged.Message.StartsWith(IntegrationService.VerifyFailedPrefix, StringComparison.Ordinal)
                ? Runs.RegressionKinds.VerifyFailed
                : Runs.RegressionKinds.MergeUndone);
        }

        return new Processed(BucketParked, result, null, false, merged.Message);
    }

    // The rules of answering a question are in MasterAnswering, which the review of Inbox questions outside the pool uses too.
    private MasterAnswering? _answering;

    private MasterAnswering Answering => _answering ??= new MasterAnswering(_options);

    private Task<AnswerVerdict> AnswerAsync(
        string id, PoolTaskInfo? info, string question, IReadOnlyList<string> options, int? recommended, IPoolMaster master, PoolConfig config,
        Func<string?, string, string?> reserve, List<PoolDecision> decisions, PoolDecisionLimit decisionLimit, IPoolTasks tasks, CancellationToken ct) =>
        Answering.AnswerAsync(id, info, question, options, recommended, master, config, reserve, decisions, decisionLimit, tasks, ct);

    private async Task<FailureVerdict> ClassifyAsync(string id, ImplementResult result, IPoolMaster master, PoolConfig config, Func<string?, string, string?> reserve, CancellationToken ct)
    {
        if (reserve(id, "master") is { } problem)
        {
            return new FailureVerdict(FailureKind.Budget, string.Empty, problem, null);
        }

        var info = _options.Tasks is { } tasks ? await tasks.DescribeAsync(id, ct).ConfigureAwait(false) : null;
        var failure = new FailureInfo(id, info?.Title ?? id, result.Outcome.ToString(), result.Message, Excerpt(result.Message));
        var verdict = await master.ClassifyFailureAsync(failure, ct).ConfigureAwait(false);

        // Task 745: a master run that gave no answer is asked again after a pause; the task's retries are not touched.
        for (var retry = 0; verdict.Kind == FailureKind.Helper && retry < config.OnFailure.PolicyFor(StepFailureKind.HelperFailure).Retries; retry++)
        {
            await WaitAsync(FreeWait(StepFailureKind.HelperFailure, retry), ct).ConfigureAwait(false);
            if (reserve(id, "master") is { } again)
            {
                return new FailureVerdict(FailureKind.Budget, string.Empty, again, null);
            }

            verdict = await master.ClassifyFailureAsync(failure, ct).ConfigureAwait(false);
        }

        if (verdict.Kind is not (FailureKind.Helper or FailureKind.Budget))
        {
            _options.State?.ClearHelperPauses(id);
        }

        return verdict;
    }

    private static bool IsInfrastructure(string? failure) => MasterAnswering.IsInfrastructure(failure);

    private PoolDecision Store(string id, string kind, string question, string answer, string reason, string? category, bool selfAnsweredForHuman = false,
        string? chosenOption = null, IReadOnlyList<string>? options = null, long? carriedFrom = null) =>
        Answering.Store(id, kind, question, answer, reason, category, selfAnsweredForHuman, chosenOption, options, carriedFrom);

    // The earlier decision a new question repeats by the meaning of its options (task 844); the stored ones, else this run's.
    private TriageRepeat.Carry? CarryOver(string id, string question, IReadOnlyList<string> options) => Answering.CarryOver(id, question, options);

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
