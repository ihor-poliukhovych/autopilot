using Autopilot.Core.Intake;

namespace Autopilot.Core.Scheduling;

/// <summary>One Inbox item of a schedule: its latest finished run failed or stopped, or (a built-in automation) it has a report.</summary>
public sealed record ScheduleInboxEntry(string ScheduleId, string ScheduleName, long RunId, DateTimeOffset At, string Title, string Detail)
{
    /// <summary>True for the report of a built-in automation, which tells what happened and needs no fix.</summary>
    public bool IsReport { get; init; }
}

/// <summary>
/// The Inbox items of the prompt schedules: one per schedule while its latest finished run failed or stopped. A second
/// failure keeps the same item (it is per schedule, and is read from the runs, so nothing is added twice); the next
/// done run turns the latest run into a good one and the item is gone. A built-in GitHub intake run that found something
/// leaves one report item, and a newer run replaces it; a run that found nothing new leaves none.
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
            if (last is { NeedsLook: true })
            {
                var line = PromptRunRules.StoppedSummary(last.Summary);
                result.Add(new ScheduleInboxEntry(schedule.Id, schedule.Name, last.Id, last.FinishedAt ?? last.StartedAt,
                    $"Schedule {schedule.Name} stopped: {line}", last.Summary ?? string.Empty));
            }
            else if (schedule.Kind == ScheduleKinds.GithubIntake && last is { State: PromptRunStates.Done, Summary: { } summary }
                && !summary.StartsWith(GithubIntakeAutomationReport.NothingNew, StringComparison.Ordinal))
            {
                result.Add(new ScheduleInboxEntry(schedule.Id, schedule.Name, last.Id, last.FinishedAt ?? last.StartedAt,
                    $"{schedule.Name}: {PromptRunRules.FirstLine(summary)}", summary) { IsReport = true });
            }
        }

        return result;
    }
}
