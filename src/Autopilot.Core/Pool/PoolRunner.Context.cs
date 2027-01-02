using System.Globalization;
using System.Text;
using AnswerVerdict = Autopilot.Core.Pool.MasterAnswering.AnswerVerdict;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Triage;

namespace Autopilot.Core.Pool;

public sealed partial class PoolRunner
{
    private sealed partial class RunContext
    {
        private readonly PoolRunner _runner;
        private readonly PoolService pool;
        private readonly RunStore runs;
        private readonly ProjectRunLock runLock;
        private readonly string projectKey;
        private readonly PoolRunOptions _options;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _attempts;
        private readonly int? limit;
        private readonly string reportFolder;
        private readonly CancellationToken ct;

        // The state of one run. These were the locals of RunAsync, captured by its local functions; they are set in
        // SetupAsync, in the order the locals were declared.
        private TimeProvider clock = null!;
        private PoolStateStore? state;
        private bool unattended;
        private IDisposable held = null!;
        private string runId = null!;
        private object eventLock = null!;
        private System.Collections.Concurrent.ConcurrentDictionary<string, string> agentFailed = null!;
        private HashSet<string> otherRelease = null!;
        private HashSet<string> closedDeps = null!;
        private HashSet<string> staleParks = null!;
        // The merge events read once in the current scheduling pass; null until a parked candidate needs them.
        private IReadOnlyDictionary<string, DateTimeOffset>? passMerges;
        private System.Collections.Concurrent.ConcurrentBag<Task> deliveries = null!;
        private List<ImplementResult> done = null!;
        private List<ImplementResult> rejected = null!;
        private List<ImplementResult> needsHuman = null!;
        private List<string> notReached = null!;
        private List<string> stoppedIds = null!;
        private List<ParkedTask> parked = null!;
        private List<PoolDecision> decisions = null!;
        private List<string> bugs = null!;
        private int agentRuns;
        private PoolDecisionLimit decisionLimit = null!;
        private HashSet<string> decisionHeld = null!;
        private HashSet<string> reviewHeld = null!;
        private string? stopped;
        private bool pauseResumable;
        private bool crashed;
        private bool stoppedByPause;
        private bool stoppedByUsageLimit;
        private DateTimeOffset runStartedAt;
        private object budgetLock = null!;
        private List<string> cleanedUp = null!;
        private int pid;
        private IReadOnlyList<string> recovered = null!;
        private Heartbeat beat = null!;
        private PoolSelfCheck? selfCheck;
        private DateTimeOffset nextConflictCheckAt;
        private DateTimeOffset nextMergedCheckAt;
        private DateTimeOffset nextRunningMergedCheckAt;
        private DateTimeOffset nextSourceClaimCheckAt;
        private Task<IReadOnlyList<string>>? sourceClaimTick;
        private DateTimeOffset? deadline;
        private Dictionary<string, PoolTaskInfo> infos = null!;
        private readonly Dictionary<string, DateTimeOffset> infoReadAt = new(StringComparer.Ordinal);
        private static readonly TimeSpan InfoRefreshInterval = TimeSpan.FromSeconds(30);
        private List<string> pending = null!;
        private HashSet<string> handled = null!;
        private HashSet<string> handledGone = null!;
        private Dictionary<Task<Processed>, (string Id, DateTimeOffset Started, int Slot)> running = null!;
        private HashSet<string> finished = null!;
        private HashSet<string> failedIds = null!;
        private HashSet<string> forPerson = null!;
        private Dictionary<string, string> parkedBehind = null!;
        private HashSet<string> rootWaits = null!;
        private HashSet<string> mergeWaits = null!;
        private Dictionary<string, string> unmergedBranches = null!;
        private bool recheckedForWaits;
        private readonly HashSet<string> addedLate = new(StringComparer.Ordinal);
        private int tried;
        private Dictionary<string, string> lastWait = null!;
        private readonly Dictionary<string, (string Reason, DateTimeOffset Started)> waitSpans = new(StringComparer.Ordinal);
        private bool memoryLogged;
        private bool cpuLogged;
        private readonly Queue<(DateTimeOffset At, double Cpu)> cpuSamples = new();
        private string[] queuedNow = null!;
        private System.Collections.Concurrent.ConcurrentDictionary<string, Task> aheadInflight = null!;
        private System.Collections.Concurrent.ConcurrentDictionary<string, bool> startedIds = null!;
        private SemaphoreSlim aheadAnswerGate = null!;
        private bool aheadAnswersOff;
        private CancellationTokenSource stopNow = null!;
        private CancellationTokenSource aheadCts = null!;
        private Task aheadTask = null!;
        private Process.ProcessContainment? containment;
        private PoolParkedRecheck? recheck;
        private System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> mergedAt = null!;
        private System.Collections.Concurrent.ConcurrentQueue<(string Id, long Seq)> putBack = null!;
        private System.Collections.Concurrent.ConcurrentDictionary<string, long> startedSeq = null!;
        private long seq;
        private Dictionary<string, DateTimeOffset> queuedAt = null!;
        private Task recheckTask = null!;
        private bool recheckAgain;
        private TaskSignalActor? signalActor;
        private System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource> taskStops = null!;
        private System.Collections.Concurrent.ConcurrentDictionary<string, string> signalParked = null!;
        // Running tasks the loop stopped because a person closed them or took them out of the pool, with the reason.
        private System.Collections.Concurrent.ConcurrentDictionary<string, string> goneStopped = null!;
        private System.Collections.Concurrent.ConcurrentQueue<(TaskSignal Signal, int Tries)> openSignals = null!;
        private Task signalTask = null!;
        private long signalsNotBefore;

        public RunContext(PoolRunner runner, PoolService pool, RunStore runs, ProjectRunLock runLock, string projectKey, int? limit, string reportFolder, CancellationToken ct)
        {
            _runner = runner;
            this.pool = pool;
            this.runs = runs;
            this.runLock = runLock;
            this.projectKey = projectKey;
            _options = runner._options;
            _attempts = runner._attempts;
            this.limit = limit;
            this.reportFolder = reportFolder;
            this.ct = ct;
        }

        public async Task<PoolRunResult> RunAsync()
        {
            try
            {
                // ADR 0190: every agent and gate process of this run starts inside one containment. It is made current before
                // SetupAsync, so the look-ahead triage started there and every task started later see the same one.
                if (_options.ContainmentFolder is not null || _options.ContainmentBackend is not null)
                {
                    if (_options.ContainmentFolder is { } folder)
                    {
                        Process.ProcessContainment.SweepDead(folder, _options.ContainmentBackend);
                    }

                    containment = new Process.ProcessContainment(_options.ContainmentBackend, _options.ContainmentFolder);
                    Process.ProcessContainment.Use(containment);
                }

                await SetupAsync().ConfigureAwait(false);
                await LoopAsync().ConfigureAwait(false);
                return await FinishAsync().ConfigureAwait(false);
            }
            finally
            {
                // Stop, pause now, an error or the normal end: nothing this run started stays alive.
                containment?.Dispose();
                Process.ProcessContainment.Use(null);
                // What were `using` locals of the one big method, disposed in the reverse order of their declaration.
                aheadCts?.Dispose();
                stopNow?.Dispose();
                aheadAnswerGate?.Dispose();
                beat?.Dispose();
                held?.Dispose();
            }
        }

        private async Task SetupAsync()
        {
            clock = _options.Clock;
            state = _options.State;
            unattended = _options.Unattended ?? _options.Config().Unattended;
            held = runLock.Acquire(projectKey, "pool run");
            runId = Guid.NewGuid().ToString("N");
            _runner.CurrentRunId = runId;
            if (_options.AgentRuns is { } recorder)
            {
                recorder.PipelineRunId = () => _runner.CurrentRunId;
                recorder.Attempt = task => _attempts.TryGetValue(task, out var number) ? number : null;
            }

            eventLock = new object();
            // The tasks whose agent ended in an error in this run: they are not counted as worked.
            agentFailed = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            // The release scope was fixed when the run was built; only tasks of that release (or, for "none", of no
            // release) are looked at. Others stay in the pool untouched.
            otherRelease = new HashSet<string>(StringComparer.Ordinal);

            // The tasks that a dependency check looks at and that are closed or missing: a closed task counts as completed,
            // like a merged one, even when a stale parked record of it is still there.
            closedDeps = new HashSet<string>(StringComparer.Ordinal);
            // Of those tasks, the ones that finished after their parked entry was written.
            staleParks = new HashSet<string>(StringComparer.Ordinal);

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
            deliveries = new System.Collections.Concurrent.ConcurrentBag<Task>();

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
            Record(PoolRunEvent.Start, null, _options.Release); // the release this run covers
            if (_options.StartedBy is { Length: > 0 } startedBy)
            {
                Record(PoolRunEvent.AutoStart, null, startedBy); // ADR 0204
            }

            await DropGoneParkedAsync(ct).ConfigureAwait(false);
            var queue = (await DropGoneAsync(pool.List().Select(e => e.WorkItemId).ToList(), ct).ConfigureAwait(false)).ToList();
            foreach (var queuedId in queue)
            {
                SyncTask(queuedId, Autopilot.Core.Config.SyncEvents.Queued, "queued");
            }

            done = new List<ImplementResult>();
            rejected = new List<ImplementResult>();
            needsHuman = new List<ImplementResult>();
            notReached = new List<string>();
            stoppedIds = new List<string>();
            parked = new List<ParkedTask>();
            decisions = new List<PoolDecision>();
            bugs = new List<string>();
            agentRuns = 0;
            // A sliding window over the stored decisions, not a count per run.
            decisionLimit = new PoolDecisionLimit(() => _options.Config().Master, state, clock);
            // Tasks the decision limit holds in the queue; each starts again when the window has a free place.
            decisionHeld = new HashSet<string>(StringComparer.Ordinal);
            // Tasks pool.maxWaitingForYou holds in the queue; they stay queued when the run has nothing else to do.
            reviewHeld = new HashSet<string>(StringComparer.Ordinal);
            stopped = null;
            // True while the stop comes from an infrastructure or budget pause: the run leaves it when the pause ends or is removed.
            pauseResumable = false;
            crashed = false;
            stoppedByPause = false;
            stoppedByUsageLimit = false;
            runStartedAt = clock.GetUtcNow();
            budgetLock = new object();
            cleanedUp = new List<string>();
            pid = (_options.CurrentPid ?? (() => Environment.ProcessId))();

            // An earlier run that died (killed, crashed, rebooted) left slots and locks behind. We hold the project
            // now, so whatever it owned is released and its tasks, still in the pool, are tried again.
            recovered = state?.ReleaseDead(clock.GetUtcNow(), _options.StaleAfter, _options.IsProcessAlive ?? ProjectRunLock.IsAlive, pid) ?? [];
            state?.ClearSlots();
            // An older build parked tasks at its per-run decision limit. That limit now holds tasks in the queue,
            // so those parks (and the dependents parked behind them) go back to the pool.
            var unheld = state is null ? [] : PoolDecisionLimit.ReturnParked(state, pool);
            foreach (var back in unheld)
            {
                SyncTask(back, Autopilot.Core.Config.SyncEvents.Queued, "queued");
            }

            beat = new Heartbeat(state, pid, clock, _options.HeartbeatInterval, _options.StaleAfter, _options.ChildProcessAlive ?? Process.ChildProcesses.AnyAlive);
            // Autopilot mode watches the pool on a timer (read-only, one pool event per check).
            selfCheck = state is not null && _options.Events is { } checkEvents
                ? new PoolSelfCheck(state, checkEvents, pool, _options.Config, clock, _options.UsagePercent, _options.RunFolder, () => Facts.DotnetProcesses.Orphans(Facts.DotnetProcesses.Read()))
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
            deadline = null;
            if (_options.Until is { } until)
            {
                var local = TimeZoneInfo.ConvertTime(startedAt, clock.LocalTimeZone);
                var day = local.Date + until.ToTimeSpan();
                if (day <= local.DateTime)
                {
                    day = day.AddDays(1);
                }

                deadline = _options.UntilAt ?? new DateTimeOffset(day, clock.LocalTimeZone.GetUtcOffset(day));
            }

            _options.OnStarted?.Invoke(deadline);

            infos = new Dictionary<string, PoolTaskInfo>(StringComparer.Ordinal);
            // ADR 0075: tasks whose pipeline has started go before the others; each group keeps the pool-list order.
            pending = PoolOrder.StartedFirst(queue, state?.StartedTasks() ?? new HashSet<string>());
            handled = new HashSet<string>(StringComparer.Ordinal);
            // Handled tasks that were seen out of the pool; one that shows up in the pool again was put back by a person.
            handledGone = new HashSet<string>(StringComparer.Ordinal);
            running = new Dictionary<Task<Processed>, (string Id, DateTimeOffset Started, int Slot)>();
            finished = new HashSet<string>(StringComparer.Ordinal);
            failedIds = new HashSet<string>(StringComparer.Ordinal);
            // Tasks of this run left for a person (needs-human, rejected, or parked where no store keeps the park),
            // and the dependents this run parked behind a root, with that root.
            forPerson = new HashSet<string>(StringComparer.Ordinal);
            parkedBehind = new Dictionary<string, string>(StringComparer.Ordinal);
            // The tasks that wait for a root the re-check may still put back, and whether a re-check was started for them.
            rootWaits = new HashSet<string>(StringComparer.Ordinal);
            mergeWaits = new HashSet<string>(StringComparer.Ordinal);
            unmergedBranches = new Dictionary<string, string>(StringComparer.Ordinal);
            recheckedForWaits = false;
            addedLate.Clear();
            tried = 0;
            lastWait = new Dictionary<string, string>(StringComparer.Ordinal);

            // Queued tasks are triaged ahead of time in the background, so their expected paths are known early.
            queuedNow = Array.Empty<string>();
            aheadInflight = new System.Collections.Concurrent.ConcurrentDictionary<string, Task>(StringComparer.Ordinal);
            startedIds = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
            aheadAnswerGate = new SemaphoreSlim(1, 1);
            aheadAnswersOff = false;
            // "Pause now" cancels this: the running tasks stop their agents and commit their edits, as on Ctrl+C.
            stopNow = CancellationTokenSource.CreateLinkedTokenSource(ct);
            aheadCts = CancellationTokenSource.CreateLinkedTokenSource(stopNow.Token);
            aheadTask = _options.Tasks is null ? Task.CompletedTask : Task.Run(() => TriageAheadAsync(aheadCts.Token), CancellationToken.None);

            // Autopilot mode: after each merge and at each self-check the master looks at the parked tasks again, one
            // at a time in the background; what it puts back is taken into this run's queue again.
            recheck = state is not null && _options.Tasks is { } recheckTasks
                ? new PoolParkedRecheck(state, pool, recheckTasks, _options.Config, clock, _options.Master, _options.RiskPaths)
                : null;
            mergedAt = new System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            // Each put-back and each start gets the next number, so a put-back is never cleaned up after its task started.
            putBack = new System.Collections.Concurrent.ConcurrentQueue<(string Id, long Seq)>();
            startedSeq = new System.Collections.Concurrent.ConcurrentDictionary<string, long>(StringComparer.Ordinal);
            seq = 0;
            // The time each task was last seen added to the queue, to notice a task a person put back.
            queuedAt = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            recheckTask = Task.CompletedTask;
            recheckAgain = false;

            // ADR 0054: a task signal with the verdict "problem" becomes one decision of the master while Autopilot mode is
            // on, in the background. A park stops only that task's run, through its own cancellation source.
            signalActor = state is not null
                ? new TaskSignalActor(state, pool, _options.Tasks, _options.Master, _options.Config, () => _options.RiskPaths?.Invoke() ?? [], clock)
                : null;
            taskStops = new System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);
            signalParked = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            goneStopped = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
            openSignals = new System.Collections.Concurrent.ConcurrentQueue<(TaskSignal Signal, int Tries)>();
            signalTask = Task.CompletedTask;
            signalsNotBefore = 0;
        }

        private async Task<PoolRunResult> FinishAsync()
        {
            // A slow webhook gets a short grace period at the end of the run, never more.
            await Process.ProcessRunner.WaitAtMostAsync(Task.WhenAll(deliveries), TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            await recheckTask.ConfigureAwait(false);
            if (sourceClaimTick is { } tick)
            {
                try
                {
                    await tick.ConfigureAwait(false); // The check has its own time limit.
                }
                catch (Exception)
                {
                    // Nothing runs any more, so a failed or cancelled check changes nothing.
                }
            }

            await signalTask.ConfigureAwait(false);
            foreach (var left in taskStops.Values)
            {
                left.Dispose();
            }

            await aheadCts.CancelAsync().ConfigureAwait(false);
            await aheadTask.ConfigureAwait(false);
            if (!crashed)
            {
                state?.LogStopped(clock.GetUtcNow(), pid, ct.IsCancellationRequested ? "stopped by a person (Ctrl+C)"
                    : stopped is { } why ? why
                    : limit is { } reached && tried >= reached ? $"the limit of {limit} tasks was reached"
                    : "nothing left to do");
            }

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

            // A usage limit or an ended plan ends the run; a scheduled start goes on with the queue after the reset. Not past --until.
            if (unattended && _options.ScheduleRestart is { } scheduleRestart
                && state?.CurrentPause() is { AccountEndsByItself: true, RetryAt: { } restartAt }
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

            // ADR 0309: the pool does not wait inside the run. An unattended pool that paused itself for a fixed time and ended
            // says plainly that nothing starts it again, unless a restart was scheduled above.
            if (unattended && stopped is not null && !stopped.Contains(NothingRestartsText, StringComparison.Ordinal)
                && !stopped.Contains("scheduled to start again", StringComparison.Ordinal)
                && state?.CurrentPause() is { RetryAt: not null })
            {
                stopped = $"{stopped} {NothingRestartsText}";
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
        }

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
                    // A task of another release stays queued for its own run; this run never sees it.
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

        // The usage of the claude sign-ins (ADR 0331) is read here, in the loop of the pool and in the background, never in the
        // path of a run. The reader itself lets one process of the workspace ask per interval; a failure is a log line and nothing else.
        Task? signInUsageRefresh;

        void RefreshSignInUsage()
        {
            if (_options.SignInUsage is not { } reader || signInUsageRefresh is { IsCompleted: false })
            {
                return;
            }

            signInUsageRefresh = Task.Run(async () =>
            {
                try
                {
                    await reader.RefreshAsync(ct, line => state?.AppendPoolLog(line)).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    state?.AppendPoolLog($"The usage of the Claude sign-ins could not be read: {ex.Message}");
                }
            }, CancellationToken.None);
        }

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

        async Task ConflictCheckAsync()
        {
            if (_options.ConflictCheck is not { } check || clock.GetUtcNow() < nextConflictCheckAt)
            {
                return;
            }

            nextConflictCheckAt = clock.GetUtcNow() + _options.ConflictCheckInterval;
            try
            {
                await check(runId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Putting a conflicting task back is a courtesy: a gh or database error must not stop the run.
            }
        }

        /// <summary>Closes queued tasks whose pull request is merged. True when the given task was closed.</summary>
        async Task<bool> MergedCheckAsync(IReadOnlyCollection<string> ids, bool autoMergeOnly)
        {
            if (_options.MergedCheck is not { } check || ids.Count == 0)
            {
                return false;
            }

            try
            {
                var closed = await check(ids, autoMergeOnly, ct).ConfigureAwait(false);
                foreach (var id in closed)
                {
                    state?.ClearSlot(id);
                    lastWait.Remove(id);
                }

                return closed.Count > 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Closing a merged task early is a courtesy: a gh or database error must not stop the run.
                return false;
            }
        }

        async Task<bool> CiReworkSkippedAsync(string id)
        {
            if (_options.CiReworkCheck is not { } check)
            {
                return false;
            }

            try
            {
                if (!await check(id, ct).ConfigureAwait(false))
                {
                    return false;
                }

                state?.ClearSlot(id);
                lastWait.Remove(id);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The look is a courtesy: when it fails the run starts as before.
                return false;
            }
        }

        async Task MergedTurnCheckAsync()
        {
            if (_options.MergedCheck is null || clock.GetUtcNow() < nextMergedCheckAt)
            {
                return;
            }

            nextMergedCheckAt = clock.GetUtcNow() + _options.MergedCheckInterval;
            var ids = pool.List().Select(e => e.WorkItemId).Where(id => !running.Values.Any(r => r.Id == id)).ToList();
            await MergedCheckAsync(ids, autoMergeOnly: true).ConfigureAwait(false);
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
    }
}
