namespace Autopilot.Core.Scheduling;

/// <summary>One Inbox item of a schedule: its latest finished run failed or stopped.</summary>
public sealed record ScheduleInboxEntry(string ScheduleId, string ScheduleName, long RunId, DateTimeOffset At, string Title, string Detail);

/// <summary>
/// The Inbox items of the prompt schedules: one per schedule while its latest finished run failed or stopped. A second
/// failure keeps the same item (it is per schedule, and is read from the runs, so nothing is added twice); the next
/// done run turns the latest run into a good one and the item is gone. A run that is done and asks nothing leaves no
/// item, including the report of the built-in GitHub intake: its summary is on the Automations page only (ADR 0112).
/// </summary>
public static class ScheduleInbox
{
    public static IReadOnlyList<ScheduleInboxEntry> Entries(PromptScheduleStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var result = new List<ScheduleInboxEntry>();
        foreach (var schedule in store.List())
        {
            var last = store.Runs(schedule.Id, 10).Where(r => r.State is not (PromptRunStates.Running or PromptRunStates.Skipped)).OrderByDescending(r => r.Id).FirstOrDefault();
            if (last is { NeedsLook: true })
            {
                var line = PromptRunRules.StoppedSummary(last.Summary);
                result.Add(new ScheduleInboxEntry(schedule.Id, schedule.Name, last.Id, last.FinishedAt ?? last.StartedAt,
                    $"Schedule {schedule.Name} stopped: {line}", last.Summary ?? string.Empty));
            }
        }

        return result;
    }

    /// <summary>
    /// One item per failure file of a project (ADR 0225): a scheduled job that could not open the workspace. It names the job, the
    /// time, the Autopilot version and the reason, and it is gone when the next run of the job clears the file.
    /// </summary>
    public static IReadOnlyList<ScheduleInboxEntry> StartFailures(string workspaceRoot, string projectKey) =>
        [.. ScheduleFailureMarkers.ReadAll(workspaceRoot, projectKey).Select(f => new ScheduleInboxEntry(f.Key, ScheduleFailureMarkers.DisplayName(f.Key), 0, f.Value.At,
            $"Scheduled job could not start: {ScheduleFailureMarkers.DisplayName(f.Key)}",
            $"{ScheduleFailureMarkers.DisplayName(f.Key)} could not start at {f.Value.At.ToLocalTime():yyyy-MM-dd HH:mm} (Autopilot {f.Value.Version}): {f.Value.Message}"))];
}
