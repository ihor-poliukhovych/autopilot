using System.Globalization;
using Autopilot.Core.Config;
using Autopilot.Core.Jobs;
using Autopilot.Core.Scheduling;

namespace Autopilot.Core.Pool;

/// <summary>What <see cref="PoolAutoStart"/> did: a started run (with its process id) or why nothing started.</summary>
public sealed record PoolAutoStartResult(bool Started, string Message, int? Pid = null);

/// <summary>
/// ADR 0204. In Autopilot mode a task that lands in the pool starts a pool run when none is alive, so it does not wait for the
/// next scheduled start. The run is unattended and takes the limit and the stop time of the project's schedule (the stop time
/// is its next occurrence); without a schedule it uses the pool defaults. The setting <c>pool.autoStart</c> turns it off.
/// A run that is alive is never joined or doubled: the run's own project lock refuses a second one as well.
/// </summary>
public static class PoolAutoStart
{
    /// <summary>The text recorded with the run that was started this way.</summary>
    public static string Reason(string taskId) => string.Create(CultureInfo.InvariantCulture, $"auto-start after task {taskId} was queued");

    public static PoolAutoStartResult TryStart(
        PoolStateStore state, PoolService pool, PoolConfig config, ScheduleService schedule, IJobLauncher launcher,
        string file, IReadOnlyList<string> leading, string projectKey, string workspaceRoot, string workingDirectory,
        string taskId, Func<int, bool> isProcessAlive, DateTimeOffset now, Workspace.Workspace? workspace = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(launcher);
        if (!config.AutoStart)
        {
            return new PoolAutoStartResult(false, "pool.autoStart is off.");
        }

        if (state.AutopilotMode() != true)
        {
            return new PoolAutoStartResult(false, "Autopilot mode is off.");
        }

        if (pool.List().Count == 0)
        {
            return new PoolAutoStartResult(false, "The pool is empty.");
        }

        state.ReleaseDead(now, PoolStateStore.DefaultStaleAfter, isProcessAlive, Environment.ProcessId);
        if (state.IsRunAlive(now, PoolStateStore.DefaultStaleAfter, isProcessAlive, Environment.ProcessId))
        {
            return new PoolAutoStartResult(false, state.LiveWithOldBeat(now, PoolStateStore.DefaultStaleAfter, isProcessAlive, Environment.ProcessId) is { } old
                ? $"No pool run is started: {PoolStateStore.LiveWithOldBeatText(old.Pid, old.At)}."
                : "A pool run is alive; it takes the task.");
        }

        if (state.CurrentPause() is { } pause && (PoolStateStore.IsPersonPause(pause) || pause.RetryAt is not { } until || until > now))
        {
            return new PoolAutoStartResult(false, $"The pool is paused: {pause.Reason}");
        }

        // ADR 0293: a project with a start script is started by it or not at all.
        if (workspace is not null && Updates.PoolScriptStarter.TryStart(workspace, projectKey, workingDirectory, launcher, isProcessAlive, now) is { } script)
        {
            var started = script.Outcome == Updates.ScriptStartOutcome.Started;
            return new PoolAutoStartResult(started, started ? Reason(taskId) : $"No pool run is started: {script.Message}", script.Pid);
        }

        var plan = schedule.StoredPlan();
        List<string> args = [.. leading, "pool", "run", "--project", projectKey, "--workspace", workspaceRoot, "--unattended"];
        if (plan?.Limit is { } limit)
        {
            args.AddRange(["--limit", limit.ToString(CultureInfo.InvariantCulture)]);
        }

        if (plan?.Until is { } stop)
        {
            args.AddRange(["--until", stop]);
        }

        args.AddRange(["--started-by", Reason(taskId)]);
        var pid = launcher.Launch(file, args, workingDirectory);
        return new PoolAutoStartResult(true, Reason(taskId), pid);
    }
}
