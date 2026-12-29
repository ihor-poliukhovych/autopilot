using Autopilot.Core.Workspace;

namespace Autopilot.Core.Pool;

/// <summary>Which task signals the Inbox shows (task 830). Plain code over what is stored; it changes nothing.</summary>
public static class TaskSignalInbox
{
    /// <summary>
    /// True when a dismissal hides the signal: its own (task, kind, head) was dismissed, or a dismissed signal of the
    /// same task is as new as it or newer.
    /// </summary>
    public static bool Hidden(TaskSignal signal, IReadOnlyList<InboxSignalDismissal> dismissals)
    {
        ArgumentNullException.ThrowIfNull(signal);
        ArgumentNullException.ThrowIfNull(dismissals);
        // An auto-merge signal is about one pull request or one decision: a dismissal hides only signals of its own kind (the
        // same head, or an older one), so dismissing one report does not hide the report of another kind of the same time (ADR 0311).
        return dismissals.Any(d => d.WorkItemId == signal.TaskId
            && ((d.Kind == signal.Kind && d.Head == (signal.Head ?? string.Empty))
                || (TaskSignalKinds.IsAutoMerge(signal.Kind) ? d.Kind == signal.Kind && signal.At <= d.SignalAt : signal.At <= d.SignalAt)));
    }

    /// <summary>
    /// The newest signal that is not hidden, one per task, newest first; an auto-merge signal is one per task and kind, so two
    /// reports of the same time both show (ADR 0311). <paramref name="signals"/> is oldest first, as
    /// <see cref="TaskSignal.Since"/> gives it, so of two with the same time the one written last wins.
    /// </summary>
    public static IReadOnlyList<TaskSignal> Newest(IReadOnlyList<TaskSignal> signals, IReadOnlyList<InboxSignalDismissal> dismissals)
    {
        ArgumentNullException.ThrowIfNull(signals);
        return [.. signals
            .Where(s => !Hidden(s, dismissals))
            .GroupBy(s => TaskSignalKinds.IsAutoMerge(s.Kind) ? $"{s.TaskId}\n{s.Kind}" : s.TaskId, StringComparer.Ordinal)
            .Select(g => g.OrderBy(s => s.At).Last())
            .OrderByDescending(s => s.At)];
    }
}
