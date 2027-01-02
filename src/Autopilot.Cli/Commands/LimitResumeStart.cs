using System.Globalization;
using Autopilot.Core.Jobs;
using Autopilot.Core.Pool;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Updates;
using Autopilot.Core.Workspace;

namespace Autopilot.Cli.Commands;

/// <summary>
/// ADR 0344: the start after a usage limit (<c>pool run --resume-limit</c>) of a project that sets <c>pool.startCommand</c>. It starts
/// the checked script and never a plain run in this process.
/// </summary>
internal static class LimitResumeStart
{
    /// <summary>The exit code of the command, or null when the project sets no script and the caller runs the pool itself.</summary>
    public static async Task<int?> TryAsync(ProjectTarget target, CliContext context, ScheduleService schedule, DateTimeOffset now,
        int? limit, string? until, string? release, CancellationToken ct)
    {
        var (project, workspace) = target.RequireRegistered();
        // The pause and the job stay until the script's own run is there: that run lifts a pause whose time has passed, and the job
        // removes itself the next day when it finds no limit pause. A script that dies before its run is then tried again.
        // A usage-limit pause needs no "replaceable": it is no person pause, so the held start replaces it, and a person pause set
        // between the reads is left as it is.
        var launchedFor = "pool.limitResumeLaunch." + project.Key;
        var settings = new WorkspaceSettings(workspace);
        var pause = new PoolStateStore(workspace, project.Key).CurrentPause();
        var pauseId = pause?.CreatedAt.ToString("O", CultureInfo.InvariantCulture);
        var repeated = pauseId is not null && settings.Get(launchedFor) == pauseId;
        var start = PoolScriptStarter.TryStart(workspace, project.Key, target.RepoRoot, context.JobLauncher ?? new DetachedProcessLauncher(),
            context.IsProcessAlive ?? ProjectRunLock.IsAlive, now, claimedFor: TimeSpan.FromDays(3));
        switch (start?.Outcome)
        {
            case null:
                await context.Out.WriteLineAsync(
                    "The pool is started without the environment of the earlier run. Set pool.startCommand to start it with a script that keeps it.").ConfigureAwait(false);
                return null;
            case ScriptStartOutcome.Started:
                if (pauseId is not null)
                {
                    settings.Set(launchedFor, pauseId);
                }

                if (repeated)
                {
                    const string NoRun = "The last start by the start script led to no pool run: the same usage-limit pause is still there. It is started again.";
                    ScheduleFailureMarkers.Write(workspace.Root, project.Key, ScheduleFailureMarkers.ResumeJob,
                        new ScheduleFailure(now, AppVersion.Current().Display, NoRun));
                    await context.Out.WriteLineAsync(NoRun).ConfigureAwait(false);
                }

                await context.Out.WriteLineAsync($"The pool was started by its start script {start.Script.Setting}.").ConfigureAwait(false);
                if (NotPassed(limit, until, release) is { } options)
                {
                    await context.Out.WriteLineAsync($"Not passed to the script: {options} of the stopped run.").ConfigureAwait(false);
                }

                await context.Out.WriteLineAsync("The script must call pool run --unattended, or the next usage limit schedules no start.").ConfigureAwait(false);
                return ExitCodes.Ok;
            case ScriptStartOutcome.AlreadyStarting:
                await context.Out.WriteLineAsync($"No second pool run is started: {start.Message}").ConfigureAwait(false);
                return ExitCodes.Ok;
            case ScriptStartOutcome.Skipped:
                // Nobody reads the output of a scheduled start. The Inbox shows the failure file until the next run of
                // this job clears it; a pause would stop the pool for a file that is unreadable for a moment.
                ScheduleFailureMarkers.Write(workspace.Root, project.Key, ScheduleFailureMarkers.ResumeJob,
                    new ScheduleFailure(now, AppVersion.Current().Display, start.Message));
                await context.Out.WriteLineAsync($"Nothing is started, and the pause stays as it is: {start.Message}").ConfigureAwait(false);
                return ExitCodes.Ok;
            default:
                await context.Out.WriteLineAsync($"{PoolStateStore.HeldStartPrefix}{start.Message}. The pool stays paused.").ConfigureAwait(false);
                try
                {
                    await schedule.RemoveResumeAsync(ct).ConfigureAwait(false);
                }
                catch (WorkspaceException ex)
                {
                    await context.Error.WriteLineAsync($"The scheduled start could not be removed ({ex.Message}). It removes itself at its next run.").ConfigureAwait(false);
                }

                return ExitCodes.Failure;
        }
    }

    private static string? NotPassed(int? limit, string? until, string? release)
    {
        List<string> options = [];
        if (limit is { } max) { options.Add("--limit " + max.ToString(CultureInfo.InvariantCulture)); }
        if (until is not null) { options.Add("--until " + until); }
        if (release is not null) { options.Add("--release " + release); }
        return options.Count == 0 ? null : string.Join(", ", options);
    }
}
