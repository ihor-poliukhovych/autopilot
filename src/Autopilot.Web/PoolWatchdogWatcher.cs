using Autopilot.Core.Pool;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Updates;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>Every minute, starts the pool of a project again when its heartbeat is stale and the machine did not restart.</summary>
public sealed class PoolWatchdogWatcher(WebUiOptions options, ProjectScopes scopes)
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly Dictionary<string, PoolWatchdog> _watchdogs = new(StringComparer.Ordinal);

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(Interval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                Check();
            }
        }
        catch (OperationCanceledException)
        {
            // The UI stops.
        }
    }

    /// <summary>Looks at every project once. Returns the keys of the projects whose pool was started.</summary>
    public IReadOnlyList<string> Check()
    {
        var started = new List<string>();
        foreach (var project in new ProjectRegistry(options.Workspace).List())
        {
            try
            {
                var scope = scopes.Get(project.Key);
                if (!_watchdogs.TryGetValue(project.Key, out var watchdog))
                {
                    watchdog = new PoolWatchdog(new PoolStateStore(scope.Workspace, project.Key), scope.Pool, options.IsProcessAlive ?? ProjectRunLock.IsAlive,
                        () => Start(project, scope),
                        PoolWatchdog.DefaultLimit);
                    _watchdogs[project.Key] = watchdog;
                }

                if (watchdog.Check(options.Clock.GetUtcNow()))
                {
                    started.Add(project.Key);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                options.RequestLog?.Invoke($"pool watchdog of {project.Key}: {ex.Message}");
            }
        }

        return started;
    }

    /// <summary>The saved command of the last run that held the project: null when none is saved or it is a start script.</summary>
    private static PoolRunCommand? RecordedRun(ProjectScope scope, string key)
    {
        try
        {
            var command = PoolRunCommandStore.Load(scope.Workspace, key);
            if (command is null || command.IsStartScript || string.IsNullOrWhiteSpace(command.File) || command.Arguments is null)
            {
                return null;
            }

            // Only the command of a run that has a heartbeat row is the command of the dead run; another pid is an older or refused run.
            var state = new PoolStateStore(scope.Workspace, key);
            var ours = state.Beats().Any(b => b.Pid == command.Pid) || state.LastHeartbeat() is { } last && last.Pid == command.Pid;
            return ours ? command : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            return null;
        }
    }

    private int? Start(ProjectRecord project, ProjectScope scope)
    {
        // ADR 0293: a project with a start script is started by it or not at all.
        var script = PoolScriptStarter.TryStart(scope.Workspace, project.Key, project.RepositoryFolder, options.Launcher,
            options.IsProcessAlive ?? ProjectRunLock.IsAlive, options.Clock.GetUtcNow());
        if (script is null)
        {
            if (RecordedRun(scope, project.Key) is { } recorded)
            {
                // The run recorded its absolute stop time; a run that went on past it (tasks still finishing) is not started again.
                if (recorded.Deadline is { } stop && stop <= options.Clock.GetUtcNow())
                {
                    var zone = options.Clock.LocalTimeZone;
                    throw new PoolStartRefusedException($"the stop time {TimeZoneInfo.ConvertTime(stop, zone):yyyy-MM-dd HH:mm} of the dead run has passed");
                }

                // Nobody watches a restarted run: it is always unattended, as the plain restart was.
                IEnumerable<string> carried = recorded.Arguments.Contains("--unattended") ? recorded.Arguments : [.. recorded.Arguments, "--unattended"];
                // The recorded absolute stop time goes along: the new process would otherwise pick the next time of day after a slow start.
                IEnumerable<string> stopAt = recorded.Deadline is { } absolute ? ["--until-at", absolute.ToString("O", System.Globalization.CultureInfo.InvariantCulture)] : [];
                return options.Launcher.Launch(recorded.File, [.. carried, .. stopAt, "--started-by", "restarted by watchdog"], recorded.WorkingDirectory);
            }

            return options.Launcher.Launch(options.Program.File,
                [.. options.Program.Arguments, "pool", "run", "--project", project.Key, "--workspace", scope.Workspace.Root, "--unattended", "--started-by", "restarted by watchdog"],
                JobDefaults.WorkingDirectory(scope.Workspace));
        }

        return script.Outcome == ScriptStartOutcome.Started ? script.Pid : throw new PoolStartRefusedException(script.Message);
    }
}
