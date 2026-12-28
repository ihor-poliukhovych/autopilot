using Autopilot.Core.Pool;
using Autopilot.Core.Scheduling;

namespace Autopilot.Web;

public sealed partial class PoolOperations
{
    /// <summary>
    /// ADR 0204: a task a person put into the pool starts a pool run when none is alive (Autopilot mode, <c>pool.autoStart</c>, not paused).
    /// A failure to start never fails the add: the task stays queued for the next run.
    /// </summary>
    internal PoolAutoStartResult AutoStart(ProjectScope scope, string id)
    {
        try
        {
            var scheduler = options.Scheduler ?? (OperatingSystem.IsWindows() ? new WindowsTaskScheduler() : new CronScheduler());
            return PoolAutoStart.TryStart(new PoolStateStore(scope.Workspace, scope.Project.Key), scope.Pool, scope.Settings.Read().Config.Pool,
                new ScheduleService(scope.Workspace, scope.Project.Key, scheduler, options.Clock, JobDefaults.WorkingDirectory(scope.Workspace)), options.Launcher, options.Program.File, options.Program.Arguments,
                scope.Project.Key, scope.Workspace.Root, scope.Project.RepositoryFolder, id, options.IsProcessAlive ?? ProjectRunLock.IsAlive, options.Clock.GetUtcNow(), scope.Workspace);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new PoolAutoStartResult(false, $"The auto-start failed: {ex.Message}");
        }
    }
}
