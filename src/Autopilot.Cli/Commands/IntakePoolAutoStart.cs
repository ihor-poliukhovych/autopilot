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

        var result = Start(context, target, state, pool, added[0], clock);
        return result.Started ? $" Started a pool run (process {result.Pid}): {result.Message}." : result.Failed ? $" {result.Message}" : string.Empty;
    }

    /// <summary><c>pool add</c> (ADR 0204 and the new ADR): one sentence that says a run started or why none did.</summary>
    public static string Sentence(CliContext context, ProjectTarget target, PoolStateStore state, PoolService pool, string taskId, TimeProvider clock)
    {
        var result = Start(context, target, state, pool, taskId, clock);
        return result.Started ? $"Started a pool run (process {result.Pid}): {result.Message}." : result.Message.EndsWith('.') ? $"No pool run started: {result.Message}" : $"No pool run started: {result.Message}.";
    }

    private static (bool Started, bool Failed, string Message, int? Pid) Start(CliContext context, ProjectTarget target, PoolStateStore state, PoolService pool, string taskId, TimeProvider clock)
    {
        try
        {
            var (project, workspace) = target.RequireRegistered();
            var config = ConfigLoader.Load(target.RepoRoot, target.DataFolder);
            var (file, leading) = ProgramLocation.Current(context);
            var scheduler = context.Scheduler ?? (OperatingSystem.IsWindows() ? new WindowsTaskScheduler() : new CronScheduler());
            var result = PoolAutoStart.TryStart(state, pool, config.Pool, new ScheduleService(workspace, project.Key, scheduler, null, JobDefaults.WorkingDirectory(workspace)), context.JobLauncher ?? new DetachedProcessLauncher(),
                file, leading, project.Key, workspace.Root, target.RepoRoot, taskId, context.IsProcessAlive ?? ProjectRunLock.IsAlive, clock.GetUtcNow(), workspace);
            return (result.Started, false, result.Message, result.Pid);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, true, $"The pool auto-start failed: {ex.Message}", null);
        }
    }
}
