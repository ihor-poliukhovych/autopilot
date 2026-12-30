using System.Globalization;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Scheduling;

/// <summary>
/// Keeps the operating system's job of each prompt schedule in step with the store: one job per enabled schedule, named
/// <c>Autopilot &lt;project&gt; schedule &lt;id&gt;</c>, running <c>schedule run &lt;id&gt; --scheduled</c>.
/// </summary>
public sealed class PromptScheduleJobs(PromptScheduleStore store, IScheduler scheduler, string projectKey, string programCommand, string? workingDirectory = null)
{
    public static string JobName(string projectKey, string id) => $"Autopilot {projectKey} schedule {id}";

    /// <summary>True when a run started by the OS scheduler on <paramref name="today"/> (local date) is due.</summary>
    public static bool RunsOn(PromptSchedule schedule, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (schedule.Repeat == ScheduleRepeats.None)
        {
            return schedule.Date == today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        return (ScheduleRepeats.DaysOf(schedule.Repeat) ?? []).Contains(today.DayOfWeek);
    }

    /// <summary>The next time (local) the OS scheduler starts the schedule after <paramref name="now"/>, or null when there is none.</summary>
    public static DateTimeOffset? NextRun(PromptSchedule schedule, DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (schedule.IsEvent)
        {
            return null; // an event automation has no time of its own
        }

        if (schedule.EveryMinutes is { } every)
        {
            return now.AddMinutes(every); // the scheduler's own clock decides the exact minute
        }

        zone ??= TimeZoneInfo.Local;
        var local = TimeZoneInfo.ConvertTime(now, zone);
        if (!TimeOnly.TryParseExact(schedule.At, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            return null;
        }

        DateTimeOffset At(DateOnly day)
        {
            var unspecified = day.ToDateTime(time);
            return new DateTimeOffset(unspecified, zone.GetUtcOffset(unspecified));
        }

        if (schedule.Repeat == ScheduleRepeats.None)
        {
            if (schedule.Date is null || !DateOnly.TryParseExact(schedule.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                return null;
            }

            return At(date) > local ? At(date) : null;
        }

        var days = ScheduleRepeats.DaysOf(schedule.Repeat) ?? [];
        var today = DateOnly.FromDateTime(local.DateTime);
        for (var i = 0; i <= 7; i++)
        {
            var day = today.AddDays(i);
            if (days.Contains(day.DayOfWeek) && At(day) > local)
            {
                return At(day);
            }
        }

        return null;
    }

    public string Command(PromptSchedule schedule) => $"{programCommand} schedule run {schedule.Id} --scheduled";

    /// <summary>Installs (or replaces) the job of the schedule.</summary>
    public Task InstallAsync(PromptSchedule schedule, CancellationToken ct) =>
        schedule.IsEvent
            ? Task.CompletedTask // an event automation has no time of its own: `schedule tick` starts it
            : scheduler.InstallAsync(new ScheduledJob(JobName(projectKey, schedule.Id), schedule.At, Command(schedule)) { Repeat = schedule.Repeat, Date = schedule.Date, EveryMinutes = schedule.EveryMinutes, WorkingDirectory = workingDirectory }, ct);

    public Task<bool> RemoveAsync(string id, CancellationToken ct) => scheduler.RemoveAsync(JobName(projectKey, id), ct);

    public Task<bool> ExistsAsync(string id, CancellationToken ct) => scheduler.ExistsAsync(JobName(projectKey, id), ct);

    /// <summary>Turns the schedule on or off and installs or removes its job. The job goes first, so a refusal leaves the flag as it was.</summary>
    public async Task<PromptSchedule> SetEnabledAsync(string id, bool enabled, CancellationToken ct)
    {
        var current = store.Get(id) ?? throw new WorkspaceException($"There is no schedule \"{id}\" in project {projectKey}.");
        if (enabled)
        {
            await InstallAsync(current, ct).ConfigureAwait(false);
        }
        else
        {
            await RemoveAsync(id, ct).ConfigureAwait(false);
        }

        return store.Update(current with { Enabled = enabled });
    }

    /// <summary>Stores the change; an enabled schedule gets its job installed again, so a new time or repeat takes effect.</summary>
    public async Task<PromptSchedule> UpdateAsync(PromptSchedule schedule, CancellationToken ct)
    {
        var stored = store.Update(schedule);
        if (stored.Enabled)
        {
            await InstallAsync(stored, ct).ConfigureAwait(false);
        }

        return stored;
    }

    /// <summary>Adds a schedule; the job is installed when the schedule is on.</summary>
    public async Task<PromptSchedule> AddAsync(PromptSchedule schedule, CancellationToken ct)
    {
        var stored = store.Add(schedule);
        if (stored.Enabled)
        {
            await InstallAsync(stored, ct).ConfigureAwait(false);
        }

        return stored;
    }

    /// <summary>Removes the job, the schedule and its runs. Returns false when there was no schedule.</summary>
    public async Task<bool> RemoveScheduleAsync(string id, CancellationToken ct)
    {
        RemoveNote = null;
        try
        {
            await RemoveAsync(id, ct).ConfigureAwait(false);
        }
        catch (WorkspaceException ex)
        {
            RemoveNote = $"The schedule was removed from the settings, but {scheduler.Description} could not be changed, so its line may be left: {ex.Message}";
        }

        return store.Remove(id);
    }

    /// <summary>Set by <see cref="RemoveScheduleAsync"/> when the scheduler could not be changed and the job may be left; otherwise null.</summary>
    public string? RemoveNote { get; private set; }
}
