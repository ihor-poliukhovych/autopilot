using Autopilot.Core.Config;

namespace Autopilot.Core.Pool;

public static class SelfCheckVerdicts
{
    public const string Ok = "ok";
    public const string Warning = "warning";
    public const string Problem = "problem";
}

/// <summary>
/// One self-check: the verdict, the facts, the reason for the worst finding and the suggested action (both null
/// when all is ok) and the line written to the pool events.
/// </summary>
public sealed record SelfCheckResult(string Verdict, IReadOnlyList<string> Facts, string? Reason, string? Action, DateTimeOffset At, string? Target = null)
{
    /// <summary>The facts as one line, without the verdict.</summary>
    public string Summary => string.Join("; ", Facts);

    /// <summary>The event detail: "Self-check: verdict. facts. Why: reason. Action: action. Open: target."</summary>
    public string Line => $"{PoolSelfCheck.Prefix} {Verdict}. {Summary}."
        + (Reason is null ? string.Empty : $" {PoolSelfCheck.WhyMarker}{Reason}.")
        + (Action is null ? string.Empty : $" {PoolSelfCheck.ActionMarker}{Action}.")
        + (Target is null ? string.Empty : $" {PoolSelfCheck.TargetMarker}{Target}.");
}

/// <summary>
/// The watchdog of Autopilot mode. While the mode is on, <see cref="Tick"/> runs a check once per
/// <c>pool.selfCheckMinutes</c> and writes one pool event "Self-check: ...". It is plain code, no model call, and it
/// only reads: the pool, its tasks, pauses and settings stay as they are.
/// On the same interval, in both modes, it also looks at every running task and writes a task signal when one looks
/// stuck (<see cref="TaskSignalSensor"/>, ADR 0054); that needs <c>runFolder</c>, the run folder of a task.
/// </summary>
public sealed class PoolSelfCheck(
    PoolStateStore state,
    PoolRunEventStore events,
    PoolService pool,
    Func<PoolConfig> config,
    TimeProvider clock,
    Func<double?>? usagePercent = null,
    Func<string, string?>? runFolder = null,
    Func<IReadOnlyList<Facts.ListedProcess>>? orphans = null,
    int orphanLimit = PoolSelfCheck.DefaultOrphanLimit)
{
    /// <summary>More than this many dotnet/testhost processes that no worktree owns is a warning (ADR 0333).</summary>
    public const int DefaultOrphanLimit = 20;

    public const string Prefix = "Self-check:";
    internal const string WhyMarker = "Why: ";
    internal const string ActionMarker = "Action: ";
    internal const string TargetMarker = "Open: ";

    /// <summary>No merge for this long while work waits is a warning; twice as long is a problem.</summary>
    public static readonly TimeSpan NoMergeThreshold = TimeSpan.FromHours(1);

    /// <summary>A slot held only by "machine busy" for this long is a warning, once per stretch.</summary>
    public static readonly TimeSpan MachineBusyThreshold = TimeSpan.FromHours(1);

    private static readonly System.Text.RegularExpressions.Regex MachineLimit =
        new(@"(CPU|memory) is over (\d+)%", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // In memory between checks: task ids with no slot row (and since when), and the machine-busy stretch.
    private readonly Dictionary<string, DateTimeOffset> _unseenSince = new(StringComparer.Ordinal);
    private DateTimeOffset? _busySince;
    private DateTimeOffset? _busySaidAt;

    /// <summary>This many tasks parked in a row since the last merge is a problem.</summary>
    public const int FailuresInARowLimit = 3;

    private readonly DateTimeOffset _startedAt = clock.GetUtcNow();
    private DateTimeOffset? _nextAt;
    private DateTimeOffset? _lastCheckAt;
    private readonly TaskSignalSensor? _sensor = runFolder is null ? null : new TaskSignalSensor(state, events, config, runFolder);
    private DateTimeOffset? _nextSignalsAt;
    private readonly List<TaskSignal> _newSignals = [];

    /// <summary>When the next check is due. Null while Autopilot mode is off.</summary>
    public DateTimeOffset? NextAt => _nextAt;

    /// <summary>Is Autopilot mode on: the workspace switch, or the old project key while that was never switched.</summary>
    public static bool ModeOn(PoolConfig settings, bool? workspaceMode) =>
        PoolSettingsResolver.Resolve(settings, null, workspaceMode).AnswerHumanQuestions?.Value == true;

    /// <summary>Runs a check when one is due and Autopilot mode is on. Returns it, or null when nothing was done.</summary>
    public SelfCheckResult? Tick(string runId)
    {
        var settings = config();
        var now = clock.GetUtcNow();
        var interval = TimeSpan.FromMinutes(Math.Max(settings.SelfCheckMinutes, PoolConfig.MinSelfCheckMinutes));
        TickSignals(runId, now, interval);
        if (!ModeOn(settings, state.AutopilotMode()))
        {
            _nextAt = null;
            return null;
        }

        if (_nextAt is null)
        {
            // The first check comes one interval after the timer starts (pool start or the mode turned on).
            _nextAt = now + interval;
            _lastCheckAt ??= now;
            return null;
        }

        if (now < _nextAt)
        {
            return null;
        }

        var result = Check(settings, now);
        events.Append(runId, PoolRunEvent.SelfCheck, now, null, result.Line);
        _lastCheckAt = now;
        _nextAt = now + interval;
        return result;
    }

    /// <summary>
    /// The task signals written since the last call, oldest first. The caller (the pool run) hands the ones with the
    /// verdict "problem" to the pool master while Autopilot mode is on; the self-check itself never acts on them.
    /// </summary>
    public IReadOnlyList<TaskSignal> TakeSignals()
    {
        if (_newSignals.Count == 0)
        {
            return [];
        }

        TaskSignal[] taken = [.. _newSignals];
        _newSignals.Clear();
        return taken;
    }

    // The sensor for single tasks runs in both modes, on the interval of the self-check: a signal is a fact about a
    // task, and it is written and shown also when nothing acts on it.
    private void TickSignals(string runId, DateTimeOffset now, TimeSpan interval)
    {
        if (_sensor is null)
        {
            return;
        }

        if (_nextSignalsAt is null)
        {
            _nextSignalsAt = now + interval;
            return;
        }

        if (now < _nextSignalsAt)
        {
            return;
        }

        _nextSignalsAt = now + interval;
        _newSignals.AddRange(_sensor.Check(runId, now));
    }

    /// <summary>The newest self-check of any run read back from its event, or null when there is none.</summary>
    public static SelfCheckResult? Latest(PoolRunEventStore events)
    {
        ArgumentNullException.ThrowIfNull(events);
        return events.LatestOfKind(PoolRunEvent.SelfCheck) is { Detail: { } detail } record ? Parse(detail, record.At) : null;
    }

    /// <summary>Reads a "Self-check:" line back. Null when the text is not one.</summary>
    public static SelfCheckResult? Parse(string line, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (!line.StartsWith(Prefix + " ", StringComparison.Ordinal))
        {
            return null;
        }

        var rest = line[(Prefix.Length + 1)..];
        var dot = rest.IndexOf('.', StringComparison.Ordinal);
        if (dot <= 0)
        {
            return null;
        }

        var verdict = rest[..dot];
        rest = rest[(dot + 1)..].Trim();
        string? action = null;
        string? reason = null;
        string? target = null;
        var o = rest.LastIndexOf(" " + TargetMarker, StringComparison.Ordinal);
        if (o >= 0 && !rest[(o + 1 + TargetMarker.Length)..].Trim().TrimEnd('.').Contains(' ', StringComparison.Ordinal))
        {
            target = rest[(o + 1 + TargetMarker.Length)..].Trim().TrimEnd('.');
            rest = rest[..o];
        }

        var a = rest.LastIndexOf(" " + ActionMarker, StringComparison.Ordinal);
        if (a >= 0)
        {
            action = rest[(a + 1 + ActionMarker.Length)..].TrimEnd('.');
            rest = rest[..a];
        }

        var w = rest.LastIndexOf(" " + WhyMarker, StringComparison.Ordinal);
        if (w >= 0)
        {
            reason = rest[(w + 1 + WhyMarker.Length)..].TrimEnd('.');
            rest = rest[..w];
        }

        var facts = rest.TrimEnd('.').Split("; ", StringSplitOptions.RemoveEmptyEntries);
        return new SelfCheckResult(verdict, facts, reason, action, at, target);
    }

    private SelfCheckResult Check(PoolConfig settings, DateTimeOffset now)
    {
        var verdict = SelfCheckVerdicts.Ok;
        string? reason = null;
        string? action = null;
        string? target = null;
        var facts = new List<string>();

        // The worst finding gives the verdict, the reason, the action and where to do it; the first of equal rank wins.
        void Raise(string level, string why, string what, string? open)
        {
            if (Rank(level) > Rank(verdict))
            {
                verdict = level;
                reason = why;
                action = what;
                target = open;
            }
        }

        // Running or paused.
        var pause = state.CurrentPause();
        facts.Add(pause is null ? "pool running" : $"pool paused ({pause.Reason})");
        if (pause is not null)
        {
            Raise(SelfCheckVerdicts.Warning, $"the pool is paused: {pause.Reason}", "resume the pool on the Pool page when the cause is fixed", null);
        }

        // Idle slots and why.
        var slots = state.Slots();
        var runningIds = slots.Where(s => s.State == "running").Select(s => s.WorkItemId).ToHashSet(StringComparer.Ordinal);
        var capacity = Math.Clamp(PoolSettingsResolver.Resolve(settings, state.Override()).Concurrency.Value, 1, PoolConfig.MaxConcurrency);
        var idle = Math.Max(0, capacity - runningIds.Count);
        var parkedIds = state.Parked().Select(p => p.WorkItemId).ToHashSet(StringComparer.Ordinal);
        var waitingIds = pool.List().Select(e => e.WorkItemId).Where(id => !runningIds.Contains(id) && !parkedIds.Contains(id)).ToList();
        if (idle == 0 || waitingIds.Count == 0)
        {
            _unseenSince.Clear();
            _busySince = null;
            _busySaidAt = null;
        }

        if (idle == 0)
        {
            facts.Add($"idle slots 0 of {capacity}");
        }
        else if (waitingIds.Count == 0)
        {
            facts.Add($"idle slots {idle} of {capacity} (empty queue)");
        }
        else
        {
            var held = slots.Where(s => s.State == "waiting").Select(s => s.Detail ?? string.Empty).ToList();
            var why = new List<string>();
            if (held.Any(d => d.Contains("shares files", StringComparison.OrdinalIgnoreCase)))
            {
                why.Add("file overlap");
            }

            if (held.Any(d => d.Contains("depends-on", StringComparison.OrdinalIgnoreCase)))
            {
                why.Add("dependencies");
            }

            if (held.Any(d => d.Contains("decision window", StringComparison.OrdinalIgnoreCase) || d.Contains("decision limit", StringComparison.OrdinalIgnoreCase)))
            {
                why.Add("decision limit");
            }

            if (held.Any(d => d.Contains("machine busy", StringComparison.OrdinalIgnoreCase)))
            {
                why.Add("machine busy");
            }

            if (held.Any(d => d.Contains("slot(s) are busy", StringComparison.OrdinalIgnoreCase)))
            {
                why.Add("all slots busy");
            }

            if (held.Any(d => d.StartsWith(PoolWaiting.InFlightLimitPrefix, StringComparison.Ordinal)))
            {
                why.Add("cap on tasks in flight");
            }

            // A run that is stopping or has reached its task limit says so on purpose: expected. Any other "stopped" hold needs a person.
            const string StoppingPrefix = "starts after the current tasks: the run takes no new tasks (";
            const string LimitPrefix = "starts after the current tasks: the run's limit of";
            if (held.Any(d => d.StartsWith(StoppingPrefix, StringComparison.OrdinalIgnoreCase)))
            {
                why.Add("the run is stopping");
            }

            if (held.Any(d => d.StartsWith(LimitPrefix, StringComparison.OrdinalIgnoreCase)))
            {
                why.Add("task limit reached");
            }

            var noNewTasks = slots.Where(s => s.State == "waiting" && s.Detail is { } d
                && (d.StartsWith("starts after", StringComparison.OrdinalIgnoreCase) || d.Contains("stopped", StringComparison.OrdinalIgnoreCase))
                && !d.StartsWith(StoppingPrefix, StringComparison.OrdinalIgnoreCase) && !d.StartsWith(LimitPrefix, StringComparison.OrdinalIgnoreCase))
                .Select(s => s.WorkItemId).ToList();
            if (noNewTasks.Count > 0)
            {
                why.Add("the run takes no new tasks");
            }

            // A queued task with no slot row at all has not been looked at by the run yet. It is a warning only when it was
            // also unseen at the previous check, so the run had one whole interval to look at it.
            var rowIds = slots.Select(s => s.WorkItemId).ToHashSet(StringComparer.Ordinal);
            var unseen = waitingIds.Where(id => !rowIds.Contains(id)).ToList();
            foreach (var gone in _unseenSince.Keys.Where(k => !unseen.Contains(k, StringComparer.Ordinal)).ToList())
            {
                _unseenSince.Remove(gone);
            }

            foreach (var id in unseen)
            {
                _unseenSince.TryAdd(id, now);
            }

            var unseenLong = unseen.Where(id => _unseenSince[id] < now).ToList();
            if (unseen.Count > 0)
            {
                why.Add(unseenLong.Count > 0 ? "not yet seen by the run" : "not yet seen by the run, first check");
            }

            if (pause is not null)
            {
                why.Insert(0, $"paused: {pause.Reason.TrimEnd('.')}");
            }

            var unknownIds = new List<string>();
            if (why.Count == 0)
            {
                why.Add("reason not known");
                unknownIds.AddRange(waitingIds);
            }

            facts.Add($"idle slots {idle} of {capacity} ({string.Join(", ", why)}; {waitingIds.Count} waiting)");

            // Machine busy: remember since when a waiting slot row has held it at every check.
            var busy = held.FirstOrDefault(d => d.Contains("machine busy", StringComparison.OrdinalIgnoreCase));
            if (busy is null)
            {
                _busySince = null;
                _busySaidAt = null;
            }
            else
            {
                _busySince ??= now;
                var busyFor = now - _busySince.Value;
                if (busyFor >= MachineBusyThreshold && pause is null)
                {
                    var limit = MachineLimit.Match(busy);
                    var isCpu = !limit.Success || limit.Groups[1].Value == "CPU";
                    var limitPercent = limit.Success ? limit.Groups[2].Value : (isCpu ? PoolResourceConfig.DefaultMaxCpuPercent : PoolResourceConfig.DefaultMaxMemoryPercent).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    var key = isCpu ? "maxCpuPercent" : "maxMemoryPercent";
                    if (_busySaidAt is null)
                    {
                        _busySaidAt = now;
                        Raise(SelfCheckVerdicts.Warning,
                            $"{idle} of {capacity} slots {(idle == 1 ? "has" : "have")} stayed free for {Format(busyFor)} because {(isCpu ? "CPU" : "memory")} is over its {limitPercent}% limit (pool.resources.{key})",
                            "lower the load on this machine or raise the limit", $"settings:pool:{key}");
                    }
                    else
                    {
                        facts.Add($"machine busy {Format(busyFor)} ({(isCpu ? "CPU" : "memory")} over {limitPercent}%), said at {_busySaidAt.Value:HH:mm}");
                    }
                }
            }

            if (pause is null)
            {
                var more = (List<string> ids) => ids.Count > 1 ? $" (and {ids.Count - 1} more)" : string.Empty;
                var who = $"{idle} of {capacity} slots {(idle == 1 ? "is" : "are")} idle";
                if (unseenLong.Count > 0)
                {
                    var first = unseenLong[0];
                    Raise(SelfCheckVerdicts.Warning, $"{who} and task #{first} has waited {Format(now - _unseenSince[first])} without the run looking at it{more(unseenLong)}",
                        "open the task and see why the run does not start it", $"task:{first}");
                }

                if (unknownIds.Count > 0)
                {
                    var first = unknownIds[0];
                    Raise(SelfCheckVerdicts.Warning, $"{who} and the run gives no reason why task #{first} waits{more(unknownIds)}",
                        "open the task and see why it waits", $"task:{first}");
                }

                if (noNewTasks.Count > 0)
                {
                    var first = noNewTasks[0];
                    Raise(SelfCheckVerdicts.Warning, $"{who} and the run takes no new tasks though it is not paused or stopping{more(noNewTasks)}",
                        "open the task and check why the run takes no new tasks", $"task:{first}");
                }
            }
        }

        // Time since the last merge into the integration branch, and failures in a row after it.
        var history = events.MergesAndParks();
        var lastMergeIndex = -1;
        for (var i = history.Count - 1; i >= 0; i--)
        {
            if (history[i].Event == PoolRunEvent.TaskMerged)
            {
                lastMergeIndex = i;
                break;
            }
        }

        var lastMerge = lastMergeIndex >= 0 ? history[lastMergeIndex].At : (DateTimeOffset?)null;
        var sinceMerge = now - (lastMerge ?? _startedAt);
        facts.Add(lastMerge is null ? $"no merge yet (watching for {Format(sinceMerge)})" : $"last merge {Format(sinceMerge)} ago");
        // Tasks run or wait only since this run started: the idle time between runs, before it, is not "no merge".
        var sinceWork = lastMerge is { } merged && merged > _startedAt ? now - merged : now - _startedAt;
        var hasWork = runningIds.Count > 0 || waitingIds.Count > 0;
        if (hasWork && pause is null)
        {
            if (sinceWork >= NoMergeThreshold * 2)
            {
                Raise(SelfCheckVerdicts.Problem, $"no merge for {Format(sinceWork)} while tasks run or wait",
                    "open the Pipeline page and look for a task that is stuck or keeps failing", "pipeline");
            }
            else if (sinceWork >= NoMergeThreshold)
            {
                Raise(SelfCheckVerdicts.Warning, $"no merge for {Format(sinceWork)} while tasks run or wait",
                    "open the Pipeline page and look at the running tasks", "pipeline:running");
            }
        }

        var failures = history.Skip(lastMergeIndex + 1).Count(e => e.Event == PoolRunEvent.TaskParked);
        facts.Add($"failures in a row {failures}");
        if (failures >= FailuresInARowLimit)
        {
            Raise(SelfCheckVerdicts.Problem, $"{failures} tasks failed in a row since the last merge",
                "read the reasons of the parked tasks; the integration branch or the gate may be broken", "pipeline");
        }

        // Tasks parked since the last check.
        var since = _lastCheckAt ?? _startedAt;
        facts.Add($"parked since the last check {state.Parked().Count(p => p.ParkedAt > since)}");

        // The budget against the cap.
        var budget = new List<string>();
        if (settings.Budget.MaxAgentRuns is { } max and > 0)
        {
            var used = state.AgentRunsInLastDay(now);
            budget.Add($"{used} of {max} agent runs in 24 hours");
            if (used >= max)
            {
                Raise(SelfCheckVerdicts.Problem, "the daily budget of agent runs is used up",
                    "raise pool.budget.maxAgentRuns in the pool settings or wait for the 24-hour window", "settings:pool");
            }
            else if (used * 10 >= max * 8)
            {
                Raise(SelfCheckVerdicts.Warning, $"{used} of {max} agent runs of the daily budget are used",
                    "check the budget in the pool settings", "settings:pool");
            }
        }

        var cap = PoolSettingsResolver.Resolve(settings, state.Override()).BudgetStopPercent.Value;
        if (usagePercent?.Invoke() is { } percent)
        {
            budget.Add($"usage {percent:0}% of the {cap}% cap");
            if (percent >= cap)
            {
                Raise(SelfCheckVerdicts.Problem, "the usage limit is reached", "wait for the usage window to reset or raise the cap", "settings:pool");
            }
            else if (percent >= cap * 0.8)
            {
                Raise(SelfCheckVerdicts.Warning, $"usage is at {percent:0}% of the {cap}% cap", "check the usage cap in the pool settings", "settings:pool");
            }
        }

        facts.Add("budget " + (budget.Count == 0 ? "no cap set" : string.Join(", ", budget)));

        // Leftover dotnet/testhost processes that no worktree owns slow every build; name them so the leak can be told apart.
        if (orphans is not null)
        {
            IReadOnlyList<Facts.ListedProcess> left;
            try { left = orphans(); }
            catch (Exception) { left = []; }

            facts.Add($"dotnet processes without a live owner {left.Count}");
            if (left.Count > orphanLimit)
            {
                var named = string.Join(", ", left.Take(5).Select(Facts.DotnetProcesses.Describe)) + (left.Count > 5 ? $" and {left.Count - 5} more" : string.Empty);
                Raise(SelfCheckVerdicts.Warning, $"{left.Count} dotnet processes have no live parent and no live worktree (more than {orphanLimit}): {named}",
                    "look at what they are and what started them (a cut-off gate run, a build server or a test host); the check cannot tell them from a build you started yourself, so end none without looking", null);
            }
        }

        return new SelfCheckResult(verdict, facts, reason, action, now, target);
    }

    private static int Rank(string verdict) => verdict switch
    {
        SelfCheckVerdicts.Problem => 2,
        SelfCheckVerdicts.Warning => 1,
        _ => 0,
    };

    private static string Format(TimeSpan span) =>
        span.TotalHours >= 1 ? $"{(int)span.TotalHours} h {span.Minutes} min" : $"{(int)span.TotalMinutes} min";
}
