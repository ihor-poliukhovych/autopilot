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

public sealed partial class PoolOperations
{
    // ---------- unattended pool: settings, decisions, parked tasks, integration ----------

    private static Autopilot.Core.Config.PoolConfig ReadPool(ProjectScope scope) => scope.Settings.Read().Config.Pool;

    public async Task<PoolStatusView> StatusAsync(ProjectScope scope, CancellationToken ct)
    {
        var view = scope.Settings.Read();
        var pool = view.Config.Pool;
        var state = new PoolStateStore(scope.Workspace, scope.Project.Key) { ProcessStartedAt = scope.Options.ProcessStartedAt ?? PoolStateStore.ReadProcessStart };

        // A run that was killed leaves its slots 'working': a run with no sign of life for a few minutes is dead.
        state.ReleaseDead(scope.Options.Clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, scope.Options.IsProcessAlive ?? ProjectRunLock.IsAlive, Environment.ProcessId);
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
            // The warning is for the branch the latest run uses (its release's), not for another one.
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

        // Running slots left behind by a pool that died are not running; the page says they were left over.
        var alive = TaskOperations.PoolAlive(scope, state);
        var oldBeat = alive ? state.LiveWithOldBeat(scope.Options.Clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, scope.Options.IsProcessAlive ?? ProjectRunLock.IsAlive, Environment.ProcessId) : null;
        var allSlots = state.Slots();
        var leftOver = alive ? 0 : allSlots.Count(s => s.State is "running" or "interrupted");
        var slotList = allSlots.Where(s => alive || s.State != "running").ToList();
        var runViews = TaskOperations.RunViews(scope, allSlots.Select(s => s.WorkItemId));
        var currentPause = await PoolRestarts.MarkAsync(scope, state.CurrentPause(), ct).ConfigureAwait(false);
        var personPause = PersonPauseStatus(currentPause, slotList);
        var now = scope.Options.Clock.GetUtcNow();

        // Whom each task waits for. Merged and running tasks do not wait.
        var releases = IntegrationService.StoredReleases(scope.Workspace, scope.Project.Key)
            .Select(r => new ReleaseIntegrationView(r.Release, Integration(scope, view.Config, r.Release).Info())).ToList();
        var merged = MergedOf(integration, releases, events, runEvents);
        var left = queue.Where(q => !merged.Contains(q.Id)).ToList();
        var waiting = WaitingOf(pool, state, left, parked, slotList, currentPause, now);
        var closed = ClosedIds(scope);
        var integrated = integration.Merges.Concat(releases.SelectMany(r => r.Integration.Merges)).Select(m => m.WorkItemId).ToHashSet(StringComparer.Ordinal);
        var waitCounts = PoolWaiting.Count(waiting);

        // Percent done (merged of planned, the bar's numbers) and the finish estimate from the merge rate of this run.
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
            [.. slotList.Select(s => new PoolSlotView(s.WorkItemId, titles.GetValueOrDefault(s.WorkItemId, s.WorkItemId), s.State, s.State == "waiting" && currentPause is not null && !KeepsOwnWait(s.Detail) ? PoolWaiting.PauseText(currentPause) : s.Detail, s.Since, s.Stage, s.Attempt, s.StageSince, PoolSlotText.Describe(s, now), RunText(runViews, s.WorkItemId), s.InGate))],
            currentPause,
            parked,
            state.Decisions(50),
            state.RevertedCount(),
            integration,
            scope.Lock.Holder(scope.Project.Key) is not null)
        {
            SelfAnswered = SelfAnsweredAudit.List(state),
            AgentFailure = snapshot.State.Status == PoolRunStatus.Failed && runEvents.LastOrDefault(e => e.Event == PoolRunEvent.AgentFailed) is { } failed
                ? new PoolAgentFailureView(failed.TaskId, failed.Detail ?? string.Empty, Autopilot.Core.Evals.InfrastructureErrors.IsAccountProblem(failed.Detail) && failed.Detail != Autopilot.Core.Evals.PlanEnded.Reason)
                : null,
            Status = personPause?.Status ?? snapshot.State.Status.ToString(),
            SubStatus = personPause?.SubStatus ?? snapshot.State.Sub.ToString(),
            Progress = new PoolRunProgressView(snapshot.Progress.Done, snapshot.Progress.Total, snapshot.Progress.Parked),
            Timeline = [.. runEvents.Select(e => new PoolTimelineEntryView(e.At, e.Event.ToString(), e.Event == PoolRunEvent.TaskSignal ? TaskSignal.Parse(e)?.Line ?? e.Detail : e.Detail) { TaskId = e.TaskId })],
            Queue = queue,
            Plan = string.Equals(pool.Overlap, Autopilot.Core.Config.PoolOverlapModes.Strict, StringComparison.OrdinalIgnoreCase) ? state.Plan() : null,
            AgentRunsToday = state.AgentRunsInLastDay(scope.Options.Clock.GetUtcNow()),
            MergedTaskIds = integration.Branch is null ? events.MergedTaskIds() : [],
            Finished = PoolFinishedView.From(runEvents, slotList.Where(s => s.State == "running").Select(s => s.WorkItemId).ToHashSet(StringComparer.Ordinal), titles, now),
            Release = runEvents.FirstOrDefault(e => e.Event == PoolRunEvent.Start)?.Detail,
            StartedBy = runEvents.FirstOrDefault(e => e.Event == PoolRunEvent.AutoStart)?.Detail,
            ReleaseIntegrations = releases,
            Warning = RunWarning(runEvents),
            IntegrationRemote = remoteState is { InSync: false } ? remoteState.Message : null,
            Publisher = PoolPublisherView.For(view.Config, scope.Runs.LastRuns().Values, integrated.Concat(closed).ToHashSet(StringComparer.Ordinal), titles),
            AutoMerge = PoolAutoMergeView.For(new Autopilot.Core.PullRequests.AutoMergeStore(scope.Workspace.ProjectFolder(scope.Project.Key)), titles),
            Ratings = PoolRatingView.For(new Autopilot.Core.PullRequests.ChangeRatingStore(scope.Workspace.ProjectFolder(scope.Project.Key)),
                integrated.Concat(events.MergedTaskIds()).Concat(closed).ToHashSet(StringComparer.Ordinal), titles),
            SelfCheck = SelfCheckView(pool, state.AutopilotMode(), events, scope.Options.Clock.GetUtcNow(), alive, start, idle: !alive && queue.Count == 0),
            TaskSignals = TaskSignalViews(events, scope.Options.Clock.GetUtcNow()),
            InboxSignals = TaskOperations.SignalItems(scope, entries, scope.Options.Clock.GetUtcNow()).Count,
            Waiting = [.. waiting.Select(PoolWaitView.Of)],
            WaitCounts = waitCounts,
            Estimate = estimate,
            PoolAlive = alive,
            LeftOver = leftOver,
            HeartbeatOld = oldBeat is not null,
            SettingsChangedAfterStart = PoolSettingsNotice.ChangedAfterStart(alive, start, view.Path),
            NoRunLine = oldBeat is { } old ? $"Pool run: {PoolStateStore.LiveWithOldBeatText(old.Pid, old.At)}." : alive ? null : NoRunLineOf(left, parked, scope),
        };
    }

    /// <summary>The tasks that are merged, so they wait for nothing. The Pool page and the home page both use it.</summary>
    internal static HashSet<string> MergedOf(IntegrationInfo integration, IReadOnlyList<ReleaseIntegrationView> releases, PoolRunEventStore events, IReadOnlyList<PoolRunEventRecord> runEvents) =>
        integration.Merges.Concat(releases.SelectMany(r => r.Integration.Merges)).Select(m => m.WorkItemId)
            .Concat(integration.Branch is null ? events.MergedTaskIds() : [])
            .Concat(runEvents.Where(e => e.Event == PoolRunEvent.TaskMerged && e.TaskId is not null).Select(e => e.TaskId!))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>Whom each queued task waits for. The Pool page and the home page both use it, so their numbers agree.</summary>
    internal static List<PoolWaitReason> WaitingOf(Autopilot.Core.Config.PoolConfig pool, PoolStateStore state, IReadOnlyList<PoolQueueTaskView> left, IReadOnlyList<ParkedTask> parked,
        IReadOnlyList<PoolSlot> slots, PoolPause? pause, DateTimeOffset now)
    {
        var masterAnswers = pool.Unattended && pool.Master.Enabled;
        // A question the master answers waits for its decision window while the limit is reached.
        var decisionWindow = masterAnswers && !PoolDecisionLimit.HasRoom(state, pool.Master, now)
            ? PoolDecisionLimit.Text(pool.Master, PoolDecisionLimit.FreeAt(state, pool.Master, now), TimeZoneInfo.Local)
            : null;
        return PoolWaiting.ClassifyQueue(left.Select(q => (q.Id, (string?)q.Readiness)), parked, slots, pause, masterAnswers, state.AgentFailures(), decisionWindow);
    }

    /// <summary>The closed tasks of the project by the id the pool knows them by: the task number, or the tracker's id for a tracker project.</summary>
    internal static HashSet<string> ClosedIds(ProjectScope scope) =>
        new LocalTaskService(scope.Workspace, scope.Project.Key).Refs().Where(t => t.Closed).Select(t => PoolIdOf(scope, t)).ToHashSet(StringComparer.Ordinal);

    internal static string PoolIdOf(ProjectScope scope, LocalTaskRef task) =>
        scope.Project.TaskSource != Autopilot.Core.Workspace.ProjectRegistry.LocalSource && task.ExternalId is { } external
            ? external
            : task.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The state of the task's current run as the pages say it: a run that has not ended and has no live worker reads "Stopped".</summary>
    private static string? RunText(IReadOnlyDictionary<string, Autopilot.Core.Runs.TaskRunView> runs, string id) =>
        runs.TryGetValue(id, out var run) ? run.Shown.ToString() : null;

    // A depends-on or decision-limit wait holds after the pool resumes, so a pause does not replace it.
    private static bool KeepsOwnWait(string? detail) =>
        detail is not null && (detail.StartsWith("waits for task ", StringComparison.Ordinal) || detail.StartsWith(PoolDecisionLimit.WaitPrefix, StringComparison.Ordinal));

    /// <summary>
    /// The queue in the pool's planned order (pool entries in run order, started tasks first as ADR 0075 says, then parked
    /// tasks no longer in it), each with one readiness word.
    /// </summary>
    internal static List<PoolQueueTaskView> QueueOf(ProjectScope scope, PoolStateStore state, IReadOnlyList<ParkedTask> parked, IReadOnlyDictionary<string, WorkItemListEntry> entries, IReadOnlySet<string>? closedTasks = null)
    {
        var parkedIds = parked.Select(p => p.WorkItemId).ToHashSet(StringComparer.Ordinal);
        var started = state.StartedTasks();
        var poolEntries = scope.Pool.RunOrder(started);
        var inPool = poolEntries.Select(e => e.WorkItemId).ToList();
        var urgent = poolEntries.Where(e => e.Urgent).Select(e => e.WorkItemId).ToHashSet(StringComparer.Ordinal);
        var ids = inPool.Concat(parkedIds.Where(id => !inPool.Contains(id, StringComparer.Ordinal))).ToList();

        // The task list leaves closed tasks out, so an id without an entry is looked up: a closed task leaves the queue
        // (with a pool event), a missing one stays and says so, and no row shows the bare number as its title.
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        var dropped = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in ids.Where(id => !entries.ContainsKey(id)))
        {
            if (scope.LocalTasks is null || !LocalTaskService.TryParseNumber(id, out var number))
            {
                continue;
            }

            // A caller that knows the closed tasks only counts: it looks nothing up one by one and changes nothing.
            if (closedTasks is not null)
            {
                if (closedTasks.Contains(id))
                {
                    dropped.Add(id);
                }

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

        if (dropped.Count > 0 && closedTasks is null)
        {
            var events = new PoolRunEventStore(scope.Workspace, scope.Project.Key);
            var runId = events.LatestRunId();
            foreach (var id in dropped)
            {
                scope.Pool.Remove(id);
                state.Unpark(id);
                if (runId is not null)
                {
                    events.Append(runId, PoolRunEvent.TaskDropped, scope.Options.Clock.GetUtcNow(), id, "Removed from the pool: the task is closed.");
                }
            }

            parkedIds.ExceptWith(dropped);
        }

        var inPoolSet = inPool.Where(id => !dropped.Contains(id)).ToHashSet(StringComparer.Ordinal);
        return [.. ids.Where(id => !dropped.Contains(id)).Select(id =>
        {
            entries.TryGetValue(id, out var entry);
            return new PoolQueueTaskView(id, entry?.Title ?? titles.GetValueOrDefault(id) ?? id, Readiness(id, entry, parkedIds, inPoolSet), inPoolSet.Contains(id) && started.Contains(id), urgent.Contains(id));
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
        state.ReleaseDead(scope.Options.Clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, scope.Options.IsProcessAlive ?? ProjectRunLock.IsAlive, Environment.ProcessId);
        var entries = (await scope.CreatePageList().ListAsync(ct).ConfigureAwait(false)).ToDictionary(e => e.Id, StringComparer.Ordinal);
        var titles = entries.ToDictionary(e => e.Key, e => e.Value.Title, StringComparer.Ordinal);

        var events = new PoolRunEventStore(scope.Workspace, scope.Project.Key);
        var runId = events.LatestRunId();
        var runMerges = (runId is null ? [] : events.Read(runId)).Where(e => e.Event == PoolRunEvent.TaskMerged).ToList();
        var merges = which == PoolTaskList.ScopeAll ? events.OfKind(PoolRunEvent.TaskMerged) : runMerges;

        // Running slots left behind by a pool that died are not running.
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

    private static string? NoRunLineOf(IReadOnlyList<PoolQueueTaskView> left, IReadOnlyList<Autopilot.Core.Pool.ParkedTask> parked, ProjectScope scope)
    {
        var parkedIds = parked.Select(p => p.WorkItemId).ToHashSet(StringComparer.Ordinal);
        var waiting = left.Select(q => q.Id).Where(id => !parkedIds.Contains(id)).ToHashSet(StringComparer.Ordinal);
        return PoolNoRun.Line(waiting.Count, waiting.Count == 0 ? null : new PoolService(scope.Workspace, scope.Project.Key).List().Where(e => waiting.Contains(e.WorkItemId)).Select(e => e.AddedAt).DefaultIfEmpty().Min());
    }

    /// <summary>The task signals of the pool status: those of the last 24 hours, newest first.</summary>
    public static IReadOnlyList<PoolTaskSignalView> TaskSignalViews(PoolRunEventStore events, DateTimeOffset now) =>
        [.. TaskSignal.Since(events, now.AddHours(-24)).Reverse().Select(PoolTaskSignalView.Of)];

    /// <summary>The self-check part of the status: null while Autopilot mode is off.</summary>
    public static PoolSelfCheckView? SelfCheckView(Autopilot.Core.Config.PoolConfig pool, bool? workspaceMode, PoolRunEventStore events, DateTimeOffset now, bool poolAlive = false, DateTimeOffset? runStartedAt = null, bool idle = false)
    {
        if (!PoolSelfCheck.ModeOn(pool, workspaceMode))
        {
            return null;
        }

        var interval = TimeSpan.FromMinutes(Math.Max(pool.SelfCheckMinutes, Autopilot.Core.Config.PoolConfig.MinSelfCheckMinutes));
        var last = PoolSelfCheck.Latest(events);
        return new PoolSelfCheckView(
            (int)interval.TotalMinutes,
            last is null ? null : new PoolSelfCheckEntryView(last.At, last.Verdict, last.Summary, last.Reason, last.Action, last.Target),
            last is null ? null : last.At + interval,
            !idle && IsStale(last?.At, interval, now, poolAlive, runStartedAt),
            idle);
    }

    /// <summary>
    /// "No check since then" means the timer is not working. A live pool takes its first check one interval after it
    /// starts, so the time since the last check counts from the later of that check and the start of this run: a pool
    /// that started 10 minutes ago is not stale because the last check is from yesterday. A pool that is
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

        var resources = new System.Text.Json.Nodes.JsonObject();
        if (body.MaxCpuPercent is { } cpu)
        {
            resources["maxCpuPercent"] = cpu is < 1 or > 100
                ? throw new ArgumentException($"pool.resources.maxCpuPercent is {cpu}. Use a number from 1 to 100.") : cpu;
        }

        if (body.MaxMemoryPercent is { } mem)
        {
            resources["maxMemoryPercent"] = mem is < 1 or > 100
                ? throw new ArgumentException($"pool.resources.maxMemoryPercent is {mem}. Use a number from 1 to 100.") : mem;
        }

        if (resources.Count > 0) { pool["resources"] = resources; }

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
            MaxCpuPercent = p.Resources.MaxCpuPercent,
            MaxMemoryPercent = p.Resources.MaxMemoryPercent,
            Effective = effective,
            Override = overrides,
        };
    }

    /// <summary>Undoes a decision of the pool master: its answer leaves the task, the task goes back in the pool.</summary>
    public bool RevertDecision(ProjectScope scope, long id) =>
        SelfAnsweredAudit.Undo(new PoolStateStore(scope.Workspace, scope.Project.Key), scope.Pool, scope.LocalTasks, id, LocalTaskService.DefaultAuthor(), scope.Options.Clock.GetUtcNow(), scope.Triage);

    public bool Unpark(ProjectScope scope, string id)
    {
        var result = PoolUnpark.Run(scope.Workspace, scope.Project.Key, id);
        if (result.WasParked && !result.Unparked && result.Blocked.Count > 0)
        {
            throw new Autopilot.Core.Workspace.WorkspaceException(result.Message(id));
        }

        return result.Unparked;
    }

    /// <summary>Retry with a note: the note is a comment, the task gets fresh retries and goes back in the pool (D-069).</summary>
    public bool RetryParked(ProjectScope scope, string id, string? note, bool byMaster = false, string? reason = null) =>
        End(scope, id, (tasks, state, number) => ParkedEndings.RetryWithNote(tasks, state, scope.Pool, number, note ?? string.Empty, LocalTaskService.DefaultAuthor(), Actor(byMaster), reason));

    /// <summary>Approves the changed assertions of existing tests the gate held the task for; the task goes back to the gate (ADR 0203).</summary>
    public bool ApproveAssertionChanges(ProjectScope scope, string id)
    {
        // The approval lives in Autopilot, so a tracker project has it too: its copy of the item, held under the tracker id.
        void Approve(LocalTaskService tasks, PoolStateStore state, int number)
        {
            try
            {
                ParkedEndings.ApproveAssertionChanges(tasks, state, scope.Pool, new Autopilot.Core.Gate.AssertionApprovalStore(scope.Workspace.ProjectFolder(scope.Project.Key)), number, id, LocalTaskService.DefaultAuthor(), scope.Options.Clock.GetUtcNow());
            }
            catch (InvalidOperationException ex)
            {
                throw new ConflictException(ex.Message);
            }
        }

        if (scope.LocalTasks is not null)
        {
            return End(scope, id, Approve);
        }

        var copies = new LocalTaskService(scope.Workspace, scope.Project.Key);
        var copy = copies.FindByExternalId(id) ?? throw new NotFoundException($"There is no task {id}.");
        var parked = new PoolStateStore(scope.Workspace, scope.Project.Key);
        if (!parked.Parked().Any(p => p.WorkItemId == id))
        {
            return false;
        }

        Approve(copies, parked, copy.Number);
        return true;
    }

    /// <summary>
    /// Confirms the acceptance test removal a recorded answer proposed (ADR 0257): the proposed tests leave the list, the task text and
    /// the history name them. A decision of the pool master is stored with its reason.
    /// </summary>
    public async Task<bool> ConfirmAcceptanceRemovalAsync(ProjectScope scope, string id, bool byMaster, string? reason, CancellationToken ct)
    {
        if (scope.LocalTasks is not { } tasks || !LocalTaskService.TryParseNumber(id, out var number))
        {
            throw new ConflictException($"Task {id} is not a workspace task.");
        }

        try
        {
            var removed = await AcceptanceRemoval.ConfirmProposedAsync(tasks, scope.Triage, number, byMaster ? "pool master" : LocalTaskService.DefaultAuthor(), ct).ConfigureAwait(false);
            if (byMaster)
            {
                new PoolStateStore(scope.Workspace, scope.Project.Key).AddDecision(id, "answer", "Acceptance test removal",
                    "Removed acceptance test " + string.Join(", ", removed.Select(r => r.Number)), string.IsNullOrWhiteSpace(reason) ? "No reason given." : reason, null, scope.Options.Clock.GetUtcNow());
            }

            return true;
        }
        catch (InvalidOperationException ex)
        {
            throw new ConflictException(ex.Message);
        }
    }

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
    /// A person stops one task that runs in a pool slot. The pool run stops that slot's agent at its next turn
    /// and parks the task as interrupted ("Stopped by a person"); the other slots go on. False when the task does not run
    /// in a slot of a live pool run.
    /// </summary>
    public bool StopSlot(ProjectScope scope, string id)
    {
        var state = new PoolStateStore(scope.Workspace, scope.Project.Key);
        return TaskOperations.PoolAlive(scope, state) && state.RequestSlotStop(id, scope.Options.Clock.GetUtcNow());
    }

    /// <summary>
    /// Pauses the pool at a person's request; with <paramref name="now"/> the running tasks are stopped too.
    /// Idempotent; returns the same status as the other pool endpoints.
    /// </summary>
    public Task<PoolStatusView> PauseAsync(ProjectScope scope, bool now, CancellationToken ct)
    {
        new PoolStateStore(scope.Workspace, scope.Project.Key).PauseByPerson(scope.Options.Clock.GetUtcNow(), now);
        return StatusAsync(scope, ct);
    }

    /// <summary>
    /// The status and sub-status a person pause shows: "Paused" with "finishing current tasks" while a task still
    /// runs, and no sub-status once none does. Any pause record counts (person, infrastructure, usage limit,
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

        // The job is gone, so nothing clears its failure file: the Inbox item and the doctor line would stay.
        Autopilot.Core.Scheduling.ScheduleFailureMarkers.Clear(scope.Workspace.Root, scope.Project.Key, Autopilot.Core.Scheduling.ScheduleFailureMarkers.ResumeJob);

        if (scope.Lock.Holder(scope.Project.Key) is not null)
        {
            return new PoolResumeView(lifted, unscheduled, false, null, "Pause lifted. The running pool goes on with the next task.");
        }

        var events = new PoolRunEventStore(scope.Workspace, scope.Project.Key);
        if (events.LatestRunId() is { } runId
            && PoolRunStatusFolder.Fold(events.Read(runId)).State.Sub is PoolRunSubStatus.PausedInfrastructure or PoolRunSubStatus.PausedBudget)
        {
            events.Append(runId, PoolRunEvent.Resume, scope.Options.Clock.GetUtcNow(), detail: "Resumed by a person.");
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

    internal static IntegrationService Integration(ProjectScope scope, Autopilot.Core.Config.AutopilotConfig config, string? release = null)
    {
        var repo = scope.Project.RepositoryFolder;
        return IntegrationService.ForRelease(scope.Workspace, scope.Project.Key, new Autopilot.Core.Git.GitClient(repo, config.Identity is { } id ? new Autopilot.Core.Git.GitIdentity(id.Name, id.Email) : null),
            config, Autopilot.Core.Git.GitClient.DefaultWorktreeRoot(repo), release)
            ?? throw new ArgumentException($"\"{release}\" is not a defined release and has no integration branch.");
    }
}
