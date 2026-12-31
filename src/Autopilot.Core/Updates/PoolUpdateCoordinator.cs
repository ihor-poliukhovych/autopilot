using System.Text.Json;
using Autopilot.Core.Jobs;
using Autopilot.Core.Pool;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Updates;

/// <summary>How a pool run was started: what to run again to start it the same way (same program, project and options).</summary>
public sealed record PoolRunCommand(int Pid, string File, IReadOnlyList<string> Arguments, string WorkingDirectory, bool IsStartScript = false, DateTimeOffset? Deadline = null)
{
    /// <summary>The command line a person can paste. A start script (<c>pool.startCommand</c>) is always quoted by its path.</summary>
    public string Line => IsStartScript ? "\"" + File + "\"" : string.Join(' ', new[] { File }.Concat(Arguments).Select(SharedFormats.QuoteCommandPart));
}

/// <summary>Remembers, per project, the command of the pool run that is going, so an update can start it again.</summary>
public static class PoolRunCommandStore
{
    private static string Name(string projectKey) => "pool.runCommand." + projectKey;

    public static void Save(Workspace.Workspace workspace, string projectKey, PoolRunCommand command) =>
        new WorkspaceSettings(workspace).Set(Name(projectKey), JsonSerializer.Serialize(command));

    public static PoolRunCommand? Load(Workspace.Workspace workspace, string projectKey)
    {
        if (new WorkspaceSettings(workspace).Get(Name(projectKey)) is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            // A run recorded by an earlier version has the repository here; every pool run starts in the workspace folder now (ADR 0338).
            var run = JsonSerializer.Deserialize<PoolRunCommand>(json);
            return run is { IsStartScript: false }
                ? run with { WorkingDirectory = Scheduling.JobDefaults.WorkingDirectory(workspace) }
                : run;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>A project whose work an update waits for or stops: what runs, and whether the pool run can be started again.</summary>
public sealed record RunningPool(string Key, string Reason, bool IsPool, int Agents, int Tasks, bool Merging, bool Restartable, string? Command);

/// <summary>A pool the update paused: whether a person had paused it already, and how its run was started.</summary>
public sealed record PausedPool(string Key, bool WasPaused, PoolRunCommand? Command);

/// <summary>What happened to one pool after the update: started again, or the exact command for a person.</summary>
public sealed record PoolRestartResult(string Key, bool Restarted, string? Command);

/// <summary>What Update does while work runs.</summary>
public enum PoolUpdateMode
{
    /// <summary>Refuse, with the sentence that names what runs.</summary>
    Refuse,

    /// <summary>Pause the pool, wait for the agents, update, start the pool again.</summary>
    Wait,

    /// <summary>Stop the agents (after a merge in progress), update, start the pool again.</summary>
    Stop,
}

/// <summary>How an update with pools ended: the update's own result, the pools and whether a person cancelled the wait.</summary>
public sealed record PoolUpdateOutcome(UpdateResult Result, IReadOnlyList<PoolRestartResult> Pools, bool Cancelled);

/// <summary>Outside parts of the coordinator; tests replace them.</summary>
public sealed class PoolUpdateOptions
{
    public Func<int, bool> IsProcessAlive { get; init; } = ProjectRunLock.IsAlive;

    public Func<DateTimeOffset> Now { get; init; } = () => TimeProvider.System.GetUtcNow();

    public required IJobLauncher Launcher { get; init; }

    /// <summary>The process of the update itself; a pause it leaves is abandoned once that process is gone.</summary>
    public int OwnPid { get; init; } = Environment.ProcessId;

    /// <summary>Stops one process and its children. Used on the recorded pid of a pool run only.</summary>
    public required IProcessKiller Killer { get; init; }

    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How long a pool run may take to end by itself after "pause now", before its recorded pid is stopped.</summary>
    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(90);

    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = (span, ct) => Task.Delay(span, ct);
}

/// <summary>
/// Makes Update work while a pool runs. <b>Wait</b>: pause the pool (the same as Pause on the Pool page), wait until the agents
/// end, update, then resume and start the run again. <b>Stop</b>: pause, wait for a merge in progress, pause now, wait for the
/// run to end (the recorded pid of the run is stopped only after a timeout), update, start it again. Never a guessed pid.
/// </summary>
public sealed class PoolUpdateCoordinator(Workspace.Workspace workspace, PoolUpdateOptions options)
{
    public const string PoolRunOwner = "pool run";

    /// <summary>The pools this update paused, so a pause a person sets meanwhile is told apart and kept.</summary>
    private readonly HashSet<string> _pausedHere = new(StringComparer.Ordinal);

    /// <summary>The pools whose pause this update left to another one that still holds it.</summary>
    private readonly HashSet<string> _handedOver = new(StringComparer.Ordinal);

    /// <summary>The pools left out of the update helper's starts because another update held them.</summary>
    private readonly HashSet<string> _notInHelper = new(StringComparer.Ordinal);

    /// <summary>How this update is named on the pauses it holds: its process, and itself within the process.</summary>
    private readonly string _holder = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{options.OwnPid}:{Guid.NewGuid():N}");

    /// <summary>Everything that would be interrupted, with the numbers the popover shows.</summary>
    public IReadOnlyList<RunningPool> Running()
    {
        var now = options.Now();
        var list = new List<RunningPool>();
        foreach (var busy in UpdateGuard.Busy(workspace, options.IsProcessAlive, now))
        {
            var state = new PoolStateStore(workspace, busy.Key);
            var pid = PoolPid(busy.Key, state, now);
            var isPool = pid is not null;
            var slots = isPool ? state.Slots().Where(s => s.State == "running").ToList() : [];
            var merging = slots.Any(s => s.Stage is PoolStages.Merging or PoolStages.MergeWait);
            var command = PoolRunCommandStore.Load(workspace, busy.Key);
            var restartable = isPool && command is not null && command.Pid == pid;
            list.Add(new RunningPool(busy.Key, busy.Reason, isPool, slots.Count, slots.Select(s => s.WorkItemId).Distinct(StringComparer.Ordinal).Count(), merging, restartable, restartable ? command!.Line : null));
        }

        return list;
    }

    /// <summary>Pauses the pools among <paramref name="running"/> the way the Pool page does (no new task; started ones finish).</summary>
    public IReadOnlyList<PausedPool> Pause(IEnumerable<RunningPool> running, Action<string> log)
    {
        var paused = new List<PausedPool>();
        foreach (var pool in running.Where(p => p.IsPool))
        {
            var state = new PoolStateStore(workspace, pool.Key);
            // A pause another update set is not a person's: that update still runs, or it crashed and left it.
            var current = state.CurrentPause();
            var holders = current is not null && state.IsUpdatePause ? state.UpdatePauseHolders : null;
            var was = holders is null && current is not null && PoolStateStore.IsPersonPause(current);
            state.PauseByPerson(options.Now());
            if (!was)
            {
                state.MarkUpdatePause([.. (holders ?? []).Where(IsHolding), _holder]);
            }

            _pausedHere.Add(pool.Key);
            _handedOver.Remove(pool.Key);
            _notInHelper.Remove(pool.Key);
            paused.Add(new PausedPool(pool.Key, was, pool.Restartable ? PoolRunCommandStore.Load(workspace, pool.Key) : null));
            log($"Paused the pool of project {pool.Key}: it starts no new task.");
        }

        return paused;
    }

    /// <summary>
    /// Waits until nothing runs. A merge into the integration branch, its post-merge check, and a job are waited for.
    /// Returns false when cancelled; <paramref name="progress"/> is told what still runs each time it changes.
    /// </summary>
    public async Task<bool> WaitAsync(Action<string> log, Action<IReadOnlyList<RunningPool>>? progress, CancellationToken ct)
    {
        string? last = null;
        while (true)
        {
            var running = Running();
            progress?.Invoke(running);
            if (running.Count == 0)
            {
                return true;
            }

            var text = Describe(running);
            if (text != last)
            {
                log(text);
                last = text;
            }

            try
            {
                await options.Delay(options.Poll, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }

            if (ct.IsCancellationRequested)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Stops the pool runs: waits for a merge in progress first, then "pause now" (the agents stop, their work is saved) and a
    /// wait for the run to end by itself. Only when it does not, the recorded pid of the pool run is stopped, and never in the
    /// middle of a merge. Returns false when cancelled.
    /// </summary>
    public async Task<bool> StopAsync(IReadOnlyList<PausedPool> paused, Action<string> log, Action<IReadOnlyList<RunningPool>>? progress, CancellationToken ct)
    {
        var merging = false;
        while (Running().Any(p => p.Merging))
        {
            if (!merging)
            {
                log("A merge into the integration branch (or its check) is in progress; waiting for it before the agents are stopped.");
                merging = true;
            }

            progress?.Invoke(Running());
            try { await options.Delay(options.Poll, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
        }

        var now = options.Now();
        foreach (var pool in paused)
        {
            var state = new PoolStateStore(workspace, pool.Key);
            var holders = state.IsUpdatePause ? state.UpdatePauseHolders : null;
            state.PauseByPerson(now, now: true);
            if (holders is not null)
            {
                state.MarkUpdatePause([.. holders]);
            }

            log($"Stopped the agents of project {pool.Key} (pause now). Their work is saved.");
        }

        var deadline = options.Now() + options.StopTimeout;
        while (true)
        {
            var pools = Running().Where(p => p.IsPool).ToList();
            progress?.Invoke(pools);
            if (pools.Count == 0)
            {
                return true;
            }

            if (pools.Any(p => p.Merging))
            {
                // A merge began after all: it is waited for like any other, the timeout restarts.
                deadline = options.Now() + options.StopTimeout;
            }
            else if (options.Now() >= deadline)
            {
                foreach (var pool in pools)
                {
                    if (new ProjectRunLock(workspace, options.IsProcessAlive).Holder(pool.Key) is { Owner: PoolRunOwner } holder)
                    {
                        log($"The pool run of project {pool.Key} did not end in time; stopping its recorded process {holder.Pid}.");
                        // The killed run cannot say why it ended: the next start reads this note.
                        try { new PoolStateStore(workspace, pool.Key).NoteStop(holder.Pid, "stopped by an update (deploy)", options.Now()); }
                        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException) { /* The note is a courtesy; the kill below must still happen. */ }
                        options.Killer.Kill(holder.Pid);
                    }
                }

                deadline = options.Now() + options.StopTimeout;
            }

            try { await options.Delay(options.Poll, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
        }
    }

    /// <summary>
    /// Lifts the pause the update made and starts each pool run again the way it was started. A pool that was paused by a
    /// person before stays paused. A run that is still going (a cancel) is left alone. Where the run cannot be started
    /// (it was started by something else) the result carries the exact command, so the pool is never silently off.
    /// </summary>
    /// <param name="launch">False when the update helper starts the runs after it has installed (Windows): the pause is lifted, the runs are not started here.</param>
    public IReadOnlyList<PoolRestartResult> Restore(IReadOnlyList<PausedPool> paused, Action<string> log, bool launch = true)
    {
        var results = new List<PoolRestartResult>();
        foreach (var pool in paused)
        {
            var state = new PoolStateStore(workspace, pool.Key);
            if (pool.WasPaused)
            {
                log($"The pool of project {pool.Key} was paused before the update, so it stays paused.");
                continue;
            }

            if (PersonPausedSince(pool.Key, state))
            {
                log($"A person paused the pool of project {pool.Key} during the update, so it stays paused.");
                continue;
            }

            if (HandOver(pool.Key, state))
            {
                log($"Another update still holds the pool of project {pool.Key} paused; the pool is started when that one ends.");
                continue;
            }

            // From here on this update is the only one: the pause in place is its to lift or replace.
            var replaceable = state.CurrentPause();
            state.EndUpdatePause();
            if (!launch && _notInHelper.Contains(pool.Key))
            {
                state.Resume();
                var line = pool.Command?.Line ?? $"autopilot pool run --project {pool.Key}";
                log($"The pool of project {pool.Key} is not among the starts of the update helper, because another update held it then. Start it yourself: {line}");
                results.Add(new PoolRestartResult(pool.Key, false, line));
                continue;
            }

            if (PoolPid(pool.Key, state, options.Now()) is not null)
            {
                state.Resume();
                log($"The pool of project {pool.Key} is running again.");
                continue;
            }

            // The setting is read and the script checked again here, right before the start (ADR 0293).
            var script = PoolStartScript.Resolve(workspace, pool.Key);
            if (script.IsUnreadable)
            {
                state.Resume();
                results.Add(NotStarted(pool.Key, script, launch, log));
                continue;
            }

            if (script.Refusal is not null)
            {
                state.HoldStart(script.Refusal, options.Now(), replaceable);
                results.Add(NotStarted(pool.Key, script, launch, log));
                continue;
            }

            if (script.IsSet)
            {
                var repository = Repository(pool);
                var run = new PoolRunCommand(0, script.Path!, [], repository, IsStartScript: true);
                if (!launch)
                {
                    state.Resume();
                    log($"The pool run of project {pool.Key} starts again when the update has installed: {run.Line}");
                    results.Add(new PoolRestartResult(pool.Key, true, run.Line));
                    continue;
                }

                var start = PoolScriptStarter.TryStart(workspace, pool.Key, repository, options.Launcher, options.IsProcessAlive, options.Now(),
                    () => state.Resume(), replaceable);
                if (start is { Outcome: ScriptStartOutcome.Refused or ScriptStartOutcome.Skipped })
                {
                    if (start.Outcome == ScriptStartOutcome.Skipped)
                    {
                        state.Resume();
                    }

                    results.Add(NotStarted(pool.Key, start.Script, launch, log));
                    continue;
                }

                // Null: the setting was removed this very moment, and the pool starts the plain way below.
                if (start is { Outcome: ScriptStartOutcome.AlreadyStarting })
                {
                    log($"The pool of project {pool.Key} is not running yet: its start script was launched a moment ago and no pool run has started. Check the pool in a while.");
                    results.Add(new PoolRestartResult(pool.Key, false, null));
                    continue;
                }

                if (start is not null)
                {
                    log($"Started the pool run of project {pool.Key} again (process {start.Pid}): {run.Line}");
                    results.Add(new PoolRestartResult(pool.Key, true, run.Line));
                    continue;
                }
            }

            state.Resume();
            if (!launch && pool.Command is { } later)
            {
                log($"The pool run of project {pool.Key} starts again when the update has installed: {later.Line}");
                log(WithoutEnvironment(pool.Key, later.Line));
                results.Add(new PoolRestartResult(pool.Key, true, later.Line));
                continue;
            }

            if (pool.Command is { } command && launch)
            {
                try
                {
                    var pid = options.Launcher.Launch(command.File, command.Arguments, command.WorkingDirectory);
                    log($"Started the pool run of project {pool.Key} again (process {pid}): {command.Line}");
                    log(WithoutEnvironment(pool.Key, command.Line));
                    results.Add(new PoolRestartResult(pool.Key, true, command.Line));
                    continue;
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
                {
                    log($"Could not start the pool run of project {pool.Key}: {ex.Message}");
                }
            }

            var manual = pool.Command?.Line ?? $"autopilot pool run --project {pool.Key}";
            log($"The pool run of project {pool.Key} was not started by this app, so it does not start again by itself. Start it yourself: {manual}");
            results.Add(new PoolRestartResult(pool.Key, false, manual));
        }

        return results;
    }

    /// <summary>
    /// For the self-update, which starts the new build's own program and so cannot run a start script: such a pool is held
    /// paused and the reason is logged. False when the project has no start script.
    /// </summary>
    public bool HoldIfStartScript(PausedPool pool, Action<string> log)
    {
        var script = PoolStartScript.Resolve(workspace, pool.Key);
        if (script.IsPlain)
        {
            return false;
        }

        var state = new PoolStateStore(workspace, pool.Key);
        if (script.IsUnreadable)
        {
            if (!PersonPausedSince(pool.Key, state) && !HandOver(pool.Key, state))
            {
                state.EndUpdatePause();
                state.Resume();
            }

            log($"The pool of project {pool.Key} was not started this time: {script.Refusal}. The next automatic start tries again.");
        }
        else if (!PersonPausedSince(pool.Key, state))
        {
            var why = script.Refusal ?? $"a self-update does not run a start script; start the pool with {script.Setting} yourself";
            state.HoldStart(why, options.Now(), state.CurrentPause());
            // This pause is no longer this update's: another one that still holds the pool ends it as if it were alone.
            if (!state.LeaveUpdatePause(_holder, IsHolding))
            {
                state.EndUpdatePause();
            }

            log($"The pool of project {pool.Key} was not started: {why}. It stays stopped.");
        }

        return true;
    }

    private bool PersonPausedSince(string key, PoolStateStore state) =>
        _pausedHere.Contains(key) && state.PersonPausedOverUpdate();

    private bool IsHolding(string holder) =>
        int.TryParse(holder.Split(':')[0], System.Globalization.CultureInfo.InvariantCulture, out var pid) && (pid == options.OwnPid || options.IsProcessAlive(pid));

    private bool HandOver(string key, PoolStateStore state) =>
        _handedOver.Contains(key) || (state.LeaveUpdatePause(_holder, IsHolding) && _handedOver.Add(key));

    private bool HeldByAnother(string key)
    {
        var held = new PoolStateStore(workspace, key).UpdatePauseHolders.Any(h => h != _holder && IsHolding(h));
        if (held)
        {
            _notInHelper.Add(key);
        }

        return held;
    }

    /// <summary>
    /// True when the self-update may lift the pause it set on a pool: no person paused it since, and no other update holds it.
    /// </summary>
    public bool ReleasePause(string key, Action<string> log)
    {
        var state = new PoolStateStore(workspace, key);
        if (state.PersonPausedOverUpdate())
        {
            log($"A person paused the pool of project {key} during the update, so it stays paused.");
            return false;
        }

        if (HandOver(key, state))
        {
            log($"Another update still holds the pool of project {key} paused, so it stays paused.");
            return false;
        }

        state.EndUpdatePause();
        return true;
    }

    /// <summary>
    /// Lifts the pauses of updates that are gone without having lifted them (a closed terminal, a crash). Nothing is started here.
    /// </summary>
    public void FreeAbandonedPauses(Action<string> log)
    {
        IReadOnlyList<ProjectRecord> projects;
        try
        {
            projects = new ProjectRegistry(workspace).List();
        }
        catch (WorkspaceTooNewException)
        {
            // Pool state this older build cannot read: there is no pause it could lift (see UpdateGuard).
            return;
        }

        foreach (var project in projects)
        {
            var state = new PoolStateStore(workspace, project.Key);
            var holders = state.UpdatePauseHolders;
            if (holders.Count == 0 || holders.Any(IsHolding) || state.CurrentPause() is not { } pause || !PoolStateStore.IsPersonPause(pause))
            {
                continue;
            }

            state.EndUpdatePause();
            state.Resume();
            log($"Lifted the pause an update that did not finish left on the pool of project {project.Key}.");
        }
    }

    private string Repository(PausedPool pool) =>
        new ProjectRegistry(workspace).Get(pool.Key)?.RepositoryFolder ?? pool.Command?.WorkingDirectory ?? workspace.Root;

    private static PoolRestartResult NotStarted(string key, PoolStartScriptResult script, bool launch, Action<string> log)
    {
        var helper = launch ? string.Empty : " An update helper that is already written may still start it.";
        if (!script.IsSet)
        {
            log($"The pool of project {key} was not started: {script.Refusal}. No pause is kept: the next automatic start tries again, or start it as you usually do.{helper}");
            return new PoolRestartResult(key, false, null);
        }

        var byHand = script.ByHand ?? $"autopilot pool run --project {key}";
        log($"The pool of project {key} was not started: {script.Refusal}. It stays stopped (paused), so nothing starts it without its start script. Fix it, or start it by hand: {byHand}{helper}");
        return new PoolRestartResult(key, false, byHand);
    }

    /// <summary>The warning for a restart without <c>pool.startCommand</c>. Names the project; never an environment value.</summary>
    private string WithoutEnvironment(string key, string line) =>
        $"The pool of project {key} was started without the environment of the earlier run: variables a script set for it are not kept. "
        + $"To keep them, set pool.startCommand to your start script in {workspace.ProjectFolder(key)}. Or stop it and start it by hand: {line}";

    public static string LogPath(UpdateService service) => Path.Combine(service.UpdatesFolder, "pool-update.log");

    /// <summary>The steps taken for the pools in the last update (kept in the updates folder, so the page can show them after a restart).</summary>
    public static IReadOnlyList<string> ReadLog(UpdateService service)
    {
        try
        {
            using var stream = new FileStream(LogPath(service), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// The whole flow: with <see cref="PoolUpdateMode.Refuse"/> or nothing running it is <see cref="UpdateService.ApplyAsync(UpdateInfo, Action{string}?, UpdateRestart?, CancellationToken)"/>.
    /// Otherwise pause, wait or stop, update, and start the pools again (also when the update fails; the old version still works).
    /// <paramref name="cancel"/> ends the wait: the pools are resumed and nothing is updated.
    /// </summary>
    public async Task<PoolUpdateOutcome> ApplyAsync(UpdateService service, UpdateInfo info, UpdateRestart? restart, PoolUpdateMode mode,
        Action<string>? progress, Action<IReadOnlyList<RunningPool>>? onRunning, CancellationToken cancel)
    {
        Directory.CreateDirectory(service.UpdatesFolder);
        File.WriteAllText(LogPath(service), string.Empty);
        void Log(string line)
        {
            File.AppendAllText(LogPath(service), line + Environment.NewLine);
            progress?.Invoke(line);
        }

        foreach (var line in service.DescribeSource(info))
        {
            Log(line);
        }

        FreeAbandonedPauses(Log);
        var running = Running();
        if (mode == PoolUpdateMode.Refuse || running.Count == 0)
        {
            return new PoolUpdateOutcome(await service.ApplyAsync(info, progress, restart, CancellationToken.None).ConfigureAwait(false), [], false);
        }

        // Everything that can refuse is checked before the first pool is paused, so a refusal costs the pools nothing.
        if (await service.PreflightAsync(Log, cancel).ConfigureAwait(false) is { } refusal)
        {
            File.WriteAllText(service.LogPath, UpdateService.ResultPrefix + (refusal.State == UpdateState.Manual ? "manual " : "refused ") + refusal.Message + Environment.NewLine);
            return new PoolUpdateOutcome(refusal, [], false);
        }

        Log(mode == PoolUpdateMode.Wait ? "Update when the agents finish: pausing the pool." : "Update now: stopping the agents.");
        var paused = Pause(running, Log);
        var done = mode == PoolUpdateMode.Stop
            ? await StopAsync(paused, Log, onRunning, cancel).ConfigureAwait(false)
            : true;
        done = done && await WaitAsync(Log, onRunning, cancel).ConfigureAwait(false);
        if (!done)
        {
            Log("Cancelled. The update did not run.");
            var cancelled = new UpdateResult(UpdateState.Refused, "Cancelled. Nothing was updated and the pool goes on.");
            var restored = Restore(paused, Log, true);
            // The page reads how the update ended from this log.
            File.WriteAllText(service.LogPath, UpdateService.ResultPrefix + "refused " + cancelled.Message + Environment.NewLine);
            return new PoolUpdateOutcome(cancelled, restored, true);
        }

        var again = paused.Where(p => !p.WasPaused && !PersonPausedSince(p.Key, new PoolStateStore(workspace, p.Key)) && !HeldByAnother(p.Key))
            .Select(p => PoolStartScript.Resolve(workspace, p.Key) switch
            {
                { IsPlain: true } => p.Command,
                { Path: { } path } => new PoolRunCommand(0, path, [], Repository(p), IsStartScript: true),
                _ => null,
            }).OfType<PoolRunCommand>().ToList();
        var withPools = again.Count == 0 ? restart : (restart ?? new UpdateRestart(string.Empty, [])) with { AlsoStart = again };
        Log("The agents have ended. Updating.");
        var result = await service.ApplyAsync(info, progress, withPools, false, CancellationToken.None).ConfigureAwait(false);
        var pools = Restore(paused, Log, result.State != UpdateState.Scheduled);
        return new PoolUpdateOutcome(result, pools, false);
    }

    /// <summary>The line the log and the popover show while waiting: "Waiting for 3 agents in 1 project: dev-autopilot."</summary>
    public static string Describe(IReadOnlyList<RunningPool> running)
    {
        var agents = running.Sum(p => p.Agents);
        var parts = new List<string>();
        if (agents > 0)
        {
            parts.Add($"{agents} running agent{(agents == 1 ? string.Empty : "s")}");
        }

        if (running.Any(p => p.Merging))
        {
            parts.Add("a merge in progress");
        }

        if (running.Any(p => !p.IsPool))
        {
            parts.Add("a run or job");
        }

        if (parts.Count == 0)
        {
            parts.Add("the pool run to end");
        }

        return "Waiting for " + string.Join(", ", parts) + " (" + string.Join(", ", running.Select(p => p.Key)) + ").";
    }

    private int? PoolPid(string key, PoolStateStore state, DateTimeOffset now)
    {
        if (new ProjectRunLock(workspace, options.IsProcessAlive).Holder(key) is { Owner: PoolRunOwner } holder)
        {
            return holder.Pid;
        }

        var beat = state.Beats().Where(b => options.IsProcessAlive(b.Pid) && now - b.At <= PoolStateStore.DefaultStaleAfter).Select(b => (int?)b.Pid).FirstOrDefault();
        return beat;
    }
}
