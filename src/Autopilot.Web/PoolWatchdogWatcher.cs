using Autopilot.Core.Pool;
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

    /// <summary>The saved command of the dead run: only when its pid has a heartbeat row and it is not a start script.</summary>
    private static PoolRunCommand? RecordedRun(ProjectScope scope, string key)
    {
        try
        {
            var command = PoolRunCommandStore.Load(scope.Workspace, key);
            if (command is null || command.IsStartScript || string.IsNullOrWhiteSpace(command.File) || command.Arguments is null)
            {
                return null;
            }

            return new PoolStateStore(scope.Workspace, key).Beats().Any(b => b.Pid == command.Pid) ? command : null;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            return null;
        }
    }

    /// <summary>The saved --until as HH:mm when that time of day came between the last heartbeat and now (local time); otherwise null.</summary>
    private string? StopTimePassed(IReadOnlyList<string> arguments, ProjectScope scope, string key)
    {
        var index = -1;
        for (var i = 0; i < arguments.Count - 1; i++)
        {
            if (arguments[i] == "--until") { index = i + 1; }
        }

        if (index < 0 || !TimeOnly.TryParseExact(arguments[index], "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var stop)
            || new PoolStateStore(scope.Workspace, key).LastHeartbeat() is not { } last)
        {
            return null;
        }

        var zone = options.Clock.LocalTimeZone;
        var from = TimeZoneInfo.ConvertTime(last.At, zone);
        var to = TimeZoneInfo.ConvertTime(options.Clock.GetUtcNow(), zone);
        for (var day = from.Date; day <= to.Date; day = day.AddDays(1))
        {
            var moment = day.Add(stop.ToTimeSpan());
            var instant = new DateTimeOffset(moment, zone.GetUtcOffset(moment));
            if (instant > from && instant <= to)
            {
                return arguments[index];
            }
        }

        return null;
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
                if (StopTimePassed(recorded.Arguments, scope, project.Key) is { } passed)
                {
                    throw new PoolStartRefusedException($"the stop time {passed} of the dead run has passed");
                }

                return options.Launcher.Launch(recorded.File, [.. recorded.Arguments, "--started-by", "restarted by watchdog"], recorded.WorkingDirectory);
            }

            return options.Launcher.Launch(options.Program.File,
                [.. options.Program.Arguments, "pool", "run", "--project", project.Key, "--workspace", scope.Workspace.Root, "--unattended", "--started-by", "restarted by watchdog"],
                project.RepositoryFolder);
        }

        return script.Outcome == ScriptStartOutcome.Started ? script.Pid : throw new PoolStartRefusedException(script.Message);
    }
}
