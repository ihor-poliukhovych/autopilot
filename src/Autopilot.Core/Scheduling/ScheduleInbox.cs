namespace Autopilot.Core.Scheduling;

/// <summary>One Inbox item of a schedule whose latest finished run needs a look.</summary>
public sealed record ScheduleInboxEntry(string ScheduleId, string ScheduleName, long RunId, DateTimeOffset At, string Title, string Detail);

/// <summary>
/// The Inbox items of the prompt schedules: one per schedule while its latest finished run failed or stopped. A second
/// failure keeps the same item (it is per schedule, and is read from the runs, so nothing is added twice); the next
/// done run turns the latest run into a good one and the item is gone.
/// </summary>
public static class ScheduleInbox
{
    public static IReadOnlyList<ScheduleInboxEntry> Entries(PromptScheduleStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        var result = new List<ScheduleInboxEntry>();
        foreach (var schedule in store.List())
        {
            var last = store.Runs(schedule.Id, 10).Where(r => r.State != PromptRunStates.Running).OrderByDescending(r => r.Id).FirstOrDefault();
            if (last is not { NeedsLook: true })
            {
                continue;
            }

            var line = PromptRunRules.IsStopped(last.Summary) ? PromptRunRules.StoppedSummary(last.Summary) : PromptRunRules.FirstLine(last.Summary);
            result.Add(new ScheduleInboxEntry(schedule.Id, schedule.Name, last.Id, last.FinishedAt ?? last.StartedAt,
                $"Schedule {schedule.Name} stopped: {line}", last.Summary ?? string.Empty));
        }

        return result;
    }
}
