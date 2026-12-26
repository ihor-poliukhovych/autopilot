using System.CommandLine;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Updates;

namespace Autopilot.Cli.Commands;

/// <summary>
/// ADR 0225: the night-plan jobs (pool run, resume start, catch-up, knowledge keeper) that the operating system's scheduler starts.
/// When one cannot open the workspace (for example the database is newer than this build) no run can be recorded, so it leaves a
/// failure file in the workspace folder; the next run of the same job that opens the workspace deletes it.
/// </summary>
internal static class NightJobFailureFile
{
    /// <summary>
    /// Resolves the project of a command. A scheduled run that cannot resolve it writes the failure file of <paramref name="jobId"/> and
    /// throws as before; one that can, clears the file. A run by a person (<paramref name="scheduled"/> false) never touches the file.
    /// </summary>
    internal static ProjectTarget Open(ProjectOptions options, ParseResult parse, string jobId, bool scheduled)
    {
        ProjectTarget target;
        try
        {
            target = options.Resolve(parse);
            if (scheduled)
            {
                target.RequireRegistered();
            }
        }
        catch (Exception ex) when (scheduled && ex is not OperationCanceledException)
        {
            ScheduleFailureMarkers.Write(Autopilot.Core.Workspace.Workspace.ResolveRoot(parse.GetValue(options.Workspace)),
                parse.GetValue(options.Project) ?? string.Empty, jobId, new ScheduleFailure(TimeProvider.System.GetUtcNow(), AppVersion.Current().Display, ex.Message));
            throw;
        }

        if (scheduled && target.Project is { } project && target.Workspace is { } workspace)
        {
            ScheduleFailureMarkers.Clear(workspace.Root, project.Key, jobId);
        }

        return target;
    }
}
