using System.CommandLine;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Updates;

namespace Autopilot.Cli.Commands;

/// <summary>
/// Task 697 (ADR 0208): a job the scheduler starts (night pool run, usage-limit resume start, catch-up, daily keeper) that cannot open the
/// workspace leaves <c>schedules/&lt;project&gt;/&lt;job&gt;.last-failure.json</c>, because no run can be recorded in the database that failed.
/// A run that does open the workspace deletes the file of its job.
/// </summary>
internal static class NightJobFailureFile
{
    /// <summary>Resolves and opens the target. When <paramref name="scheduled"/> and that fails, the failure file is written and the error goes on.</summary>
    public static ProjectTarget Open(ProjectOptions options, ParseResult parse, string job, bool scheduled)
    {
        try
        {
            var target = options.Resolve(parse);
            var (project, workspace) = target.RequireRegistered();
            ScheduleFailureMarkers.Clear(workspace.Root, project.Key, job);
            return target;
        }
        catch (Exception ex) when (scheduled && ex is not OperationCanceledException)
        {
            ScheduleFailureMarkers.Write(Autopilot.Core.Workspace.Workspace.ResolveRoot(parse.GetValue(options.Workspace)),
                parse.GetValue(options.Project) ?? string.Empty, job, new ScheduleFailure(DateTimeOffset.UtcNow, AppVersion.Current().Display, ex.Message));
            throw;
        }
    }
}
