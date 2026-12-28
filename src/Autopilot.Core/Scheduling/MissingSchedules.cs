using Autopilot.Core.Workspace;

namespace Autopilot.Core.Scheduling;

/// <summary>A schedule the workspace holds that has no job in the system's scheduler. <see cref="ScheduleId"/> is null for the night schedule.</summary>
public sealed record MissingSchedule(string ProjectKey, string? ScheduleId, string JobName)
{
    public string Description => ScheduleId is null ? $"the night schedule of project {ProjectKey}" : $"prompt schedule '{ScheduleId}' of project {ProjectKey}";
}

/// <summary>
/// Issue 1012: after a workspace moved to another computer, its stored schedules had no job in the scheduler and nothing said so.
/// Finds them (night schedule, and prompt schedules that are on) and installs them again. A schedule a person turned off is never touched.
/// </summary>
public static class MissingSchedules
{
    /// <summary>The command that installs every missing job of the project again.</summary>
    public static string ReinstallCommand(string projectKey) => $"autopilot schedule reinstall --project {projectKey} --yes";

    /// <summary>The stored schedules of the project that the scheduler has no job for. Reads the scheduler only.</summary>
    public static async Task<IReadOnlyList<MissingSchedule>> FindAsync(Workspace.Workspace workspace, string projectKey, IScheduler scheduler, CancellationToken ct)
    {
        var all = await ListAsync(workspace, projectKey, scheduler, ct).ConfigureAwait(false);
        return all.Where(s => !s.Installed).Select(s => s.Schedule).ToList();
    }

    /// <summary>Every schedule that <c>schedule reinstall</c> looks at, with whether its job exists.</summary>
    public static async Task<IReadOnlyList<(MissingSchedule Schedule, bool Installed)>> ListAsync(Workspace.Workspace workspace, string projectKey, IScheduler scheduler, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scheduler);
        var result = new List<(MissingSchedule, bool)>();
        var night = new ScheduleService(workspace, projectKey, scheduler);
        if (night.HasPlan())
        {
            var installed = await scheduler.ExistsAsync(ScheduleService.JobName(projectKey), ct).ConfigureAwait(false)
                || await scheduler.ExistsAsync(ScheduleService.LegacyJobName(projectKey), ct).ConfigureAwait(false);
            result.Add((new MissingSchedule(projectKey, null, ScheduleService.JobName(projectKey)), installed));
        }

        foreach (var schedule in new PromptScheduleStore(workspace, projectKey).List().Where(s => s.Enabled && !s.IsEvent))
        {
            var name = PromptScheduleJobs.JobName(projectKey, schedule.Id);
            result.Add((new MissingSchedule(projectKey, schedule.Id, name), await scheduler.ExistsAsync(name, ct).ConfigureAwait(false)));
        }

        return result;
    }

    /// <summary>Installs the given schedules again with the current program command. Returns the notes the night schedule gives.</summary>
    public static async Task<IReadOnlyList<string>> InstallAsync(Workspace.Workspace workspace, string projectKey, IScheduler scheduler, string programCommand,
        IEnumerable<MissingSchedule> schedules, CancellationToken ct)
    {
        var notes = new List<string>();
        var store = new PromptScheduleStore(workspace, projectKey);
        var jobs = new PromptScheduleJobs(store, scheduler, projectKey, programCommand, JobDefaults.WorkingDirectory(workspace));
        foreach (var missing in schedules)
        {
            if (missing.ScheduleId is null)
            {
                var note = await new ScheduleService(workspace, projectKey, scheduler, null, JobDefaults.WorkingDirectory(workspace)).ReinstallAsync(programCommand, ct).ConfigureAwait(false);
                if (note is not null)
                {
                    notes.Add(note);
                }
            }
            else if (store.Get(missing.ScheduleId) is { Enabled: true, IsEvent: false } schedule)
            {
                await jobs.InstallAsync(schedule, ct).ConfigureAwait(false);
            }
        }

        return notes;
    }
}
