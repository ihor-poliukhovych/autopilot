using Autopilot.Core.Pool;
using Autopilot.Core.Updates;
using Autopilot.Core.Workspace;

namespace Autopilot.Web;

/// <summary>Task 1199: every minute, starts the pool of a project again when its heartbeat is stale and the machine did not restart.</summary>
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

    private int? Start(ProjectRecord project, ProjectScope scope)
    {
        // ADR 0293: a project with a start script is started by it or not at all.
        var script = PoolScriptStarter.TryStart(scope.Workspace, project.Key, project.RepositoryFolder, options.Launcher,
            options.IsProcessAlive ?? ProjectRunLock.IsAlive, options.Clock.GetUtcNow());
        if (script is null)
        {
            return options.Launcher.Launch(options.Program.File,
                [.. options.Program.Arguments, "pool", "run", "--project", project.Key, "--workspace", scope.Workspace.Root, "--unattended", "--started-by", "restarted by watchdog"],
                project.RepositoryFolder);
        }

        return script.Outcome == ScriptStartOutcome.Started ? script.Pid : throw new PoolStartRefusedException(script.Message);
    }
}
