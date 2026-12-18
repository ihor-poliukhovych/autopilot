using System.CommandLine;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Updates;

namespace Autopilot.Cli.Commands;

/// <summary>
/// Opens the project of a scheduled night-plan job (pool run, resume start, catch-up, keeper) and keeps its failure file (task 697,
/// ADR 0225): a scheduled run that cannot open the workspace (for example the database is newer than this build) writes
/// <c>schedules/&lt;project&gt;/&lt;job&gt;.last-failure.json</c> and still fails; a scheduled run that opens it deletes the file.
/// </summary>
internal static class NightJobFailureFile
{
    public static ProjectTarget Open(ProjectOptions options, ParseResult parse, string jobId, bool scheduled)
    {
        ProjectTarget target;
        try
        {
            target = options.Resolve(parse);
            target.RequireRegistered();
        }
        catch (Exception ex) when (scheduled && ex is not OperationCanceledException)
        {
            var key = (parse.GetValue(options.Project) ?? string.Empty).Trim().ToLowerInvariant();
            if (key.Length > 0)
            {
                ScheduleFailureMarkers.Write(Autopilot.Core.Workspace.Workspace.ResolveRoot(parse.GetValue(options.Workspace)), key, jobId,
                    new ScheduleFailure(DateTimeOffset.UtcNow, AppVersion.Current().Display, ex.Message));
            }

            throw;
        }

        if (scheduled)
        {
            var (project, workspace) = target.RequireRegistered();
            ScheduleFailureMarkers.Clear(workspace.Root, project.Key, jobId);
        }

        return target;
    }
}
