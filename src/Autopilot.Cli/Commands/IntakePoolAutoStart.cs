using Autopilot.Core.Config;
using Autopilot.Core.Jobs;
using Autopilot.Core.Pool;
using Autopilot.Core.Scheduling;

namespace Autopilot.Cli.Commands;

/// <summary>
/// ADR 0204: after an intake run has put tasks into the pool (the pool master's decision or autoQueue), a pool run starts for them
/// when none is alive. Returns a sentence for the intake's report, or an empty string when nothing started.
/// </summary>
internal static class IntakePoolAutoStart
{
    public static IReadOnlySet<string> Snapshot(PoolService pool) => pool.List().Select(e => e.WorkItemId).ToHashSet(StringComparer.Ordinal);

    public static string AfterIntake(CliContext context, ProjectTarget target, PoolStateStore state, PoolService pool, IReadOnlySet<string> before, TimeProvider clock)
    {
        var added = pool.List().Select(e => e.WorkItemId).Where(id => !before.Contains(id)).ToList();
        if (added.Count == 0)
        {
            return string.Empty;
        }

        try
        {
            var (project, workspace) = target.RequireRegistered();
            var config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
            var (file, leading) = ProgramLocation.Current(context);
            var scheduler = context.Scheduler ?? (OperatingSystem.IsWindows() ? new WindowsTaskScheduler() : new CronScheduler());
            var result = PoolAutoStart.TryStart(state, pool, config.Pool, new ScheduleService(workspace, project.Key, scheduler, null, JobDefaults.WorkingDirectory(workspace)), context.JobLauncher ?? new DetachedProcessLauncher(),
                file, leading, project.Key, workspace.Root, target.RepoRoot, added[0], context.IsProcessAlive ?? ProjectRunLock.IsAlive, clock.GetUtcNow());
            return result.Started ? $" Started a pool run (process {result.Pid}): {result.Message}." : string.Empty;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $" The pool auto-start failed: {ex.Message}";
        }
    }
}
