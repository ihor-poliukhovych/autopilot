using System.Globalization;

namespace Autopilot.Core.Scheduling;

/// <summary>
/// The events of a project that can start an automation (ADR 0110). The kind of a task event is <c>task-&lt;name&gt;</c>:
/// <c>task-imported</c>, <c>task-triaged</c>, <c>task-queued</c>, <c>task-started</c>, <c>task-pull-request</c>, <c>task-needs-human</c>,
/// <c>task-merged</c>, <c>task-done</c>, <c>task-failed</c>, <c>task-parked</c>, <c>task-released</c>, <c>task-closed</c>. The three
/// kinds that are not lifecycle events (label, pool run finished, run failed) keep their own names. The payload of each is <see cref="Autopilot.Core.Sync.TaskEvent"/>.
/// </summary>
public static class ScheduleEventKinds
{
    /// <summary>A task got a label (the automation names the label).</summary>
    public const string TaskLabelled = "task-labelled";

    /// <summary>A pool run finished.</summary>
    public const string PoolRunFinished = "pool-run-finished";

    /// <summary>A task's run failed.</summary>
    public const string TaskRunFailed = "task-run-failed";

    /// <summary>The stored repeat word of an automation that fires on an event.</summary>
    public const string RepeatWord = "event";

    /// <summary>Every kind an automation can wait for: the twelve lifecycle events and the three that are not lifecycle events.</summary>
    public static IReadOnlyList<string> All { get; } =
        [.. Sync.TaskEventNames.Lifecycle.Select(Sync.TaskEventNames.KindOf), TaskLabelled, PoolRunFinished, TaskRunFailed];

    public static bool IsKind(string? kind) => kind is not null && All.Contains(kind, StringComparer.Ordinal);
}

/// <summary>One event. <see cref="Id"/> is unique per event: the once-only key of the run it starts is built from it.</summary>
public sealed record ScheduleEvent(string Id, string Kind, DateTimeOffset At)
{
    public int? TaskNumber { get; init; }

    public string? Title { get; init; }

    /// <summary>For <c>task-labelled</c>: the label that was added.</summary>
    public string? Label { get; init; }

    /// <summary>The run result: the pool's end state, or the first line of the failure.</summary>
    public string? Result { get; init; }

    /// <summary><c>github</c>, <c>azure-devops</c> or <c>local</c>.</summary>
    public string? Source { get; init; }

    public string? ExternalId { get; init; }

    /// <summary>The labels the task had when the event was written.</summary>
    public IReadOnlyList<string> Labels { get; init; } = [];

    /// <summary>Why: of <c>task-closed</c>, <c>task-parked</c>, <c>task-failed</c>, <c>task-needs-human</c>.</summary>
    public string? Reason { get; init; }

    public string? Verdict { get; init; }

    public string? Risk { get; init; }

    public string? Branch { get; init; }

    public string? Commit { get; init; }

    public string? BaseBranch { get; init; }

    /// <summary>The task pull request, or for <c>task-released</c> the final pull request into the base branch.</summary>
    public string? PullRequest { get; init; }

    /// <summary>For <c>task-released</c>: the merged pull request that was the evidence, when there is one (ADR 0121).</summary>
    public string? MergedPullRequest { get; init; }

    public static ScheduleEvent From(Sync.TaskEvent e) => new(e.Id, Sync.TaskEventNames.KindOf(e.Event), e.At)
    {
        TaskNumber = e.TaskNumber,
        Title = e.Title,
        Label = e.Label,
        Result = e.Result,
        Source = e.Source,
        ExternalId = string.IsNullOrEmpty(e.ExternalId) ? null : e.ExternalId,
        Labels = e.Labels,
        Reason = e.Reason,
        Verdict = e.Verdict,
        Risk = e.Risk,
        Branch = e.Branch,
        Commit = e.Commit,
        BaseBranch = e.BaseBranch,
        PullRequest = e.PullRequest,
        MergedPullRequest = e.MergedPullRequest,
    };

    /// <summary>The facts as the lines put at the top of the prompt.</summary>
    public string Facts()
    {
        var lines = new List<string>
        {
            Kind switch
            {
                ScheduleEventKinds.TaskLabelled => "Event: a task got a label.",
                ScheduleEventKinds.PoolRunFinished => "Event: a pool run finished.",
                ScheduleEventKinds.TaskRunFailed => "Event: a task's run failed.",
                _ => $"Event: {Kind}.",
            },
        };
        if (TaskNumber is { } n)
        {
            lines.Add($"Task: #{n.ToString(CultureInfo.InvariantCulture)}{(Title is null ? string.Empty : " " + Title)}");
        }

        void Add(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                lines.Add($"{name}: {value}");
            }
        }

        Add("External id", ExternalId);
        Add("Source", Source);
        Add("Label", Label);
        Add("Verdict", Verdict);
        Add("Risk", Risk);
        Add("Reason", Reason);
        Add("Branch", Branch);
        Add("Commit", Commit);
        Add("Base branch", BaseBranch);
        Add("Pull request", PullRequest);
        Add("Merged pull request", MergedPullRequest);
        Add("Result", Result);
        lines.Add($"At: {At:yyyy-MM-dd HH:mm} UTC");
        return string.Join('\n', lines);
    }
}

/// <summary>Where the events come from. Tests use a fake; the workspace one reads the project's event log.</summary>
public interface IScheduleEventSource
{
    /// <summary>The events that happened at or after <paramref name="since"/>, oldest first.</summary>
    IReadOnlyList<ScheduleEvent> Since(DateTimeOffset since);
}

/// <summary>
/// Reads the events of one project from its event log (<see cref="Sync.TaskEventLog"/>, ADR 0110). The three events that are not
/// lifecycle events are recorded there too, where they happen: the label history, the finished pool runs and the failed implementer steps.
/// </summary>
public sealed class WorkspaceScheduleEventSource(Workspace.Workspace workspace, string projectKey) : IScheduleEventSource
{
    public IReadOnlyList<ScheduleEvent> Since(DateTimeOffset since) =>
        [.. Sync.TaskEventLog.For(workspace, projectKey).Since(since).Select(ScheduleEvent.From)];
}

/// <summary>
/// Fires the automations that wait for an event. Called by the UI process and by <c>schedule tick</c>. Each event fires an
/// automation once: its once-only key is built from the event id, so a second tick never repeats it. An automation that is
/// off does not fire.
/// </summary>
public sealed class ScheduleTicker(PromptScheduleStore store, ScheduledPromptRunner? runner, IScheduleEventSource source, TimeProvider? clock = null)
{
    /// <summary>Events older than this are not looked at, so a long-off automation does not wake up on old news.</summary>
    public static readonly TimeSpan Lookback = TimeSpan.FromDays(2);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public static string KeyOf(ScheduleEvent evt) => $"event:{evt.Id}";

    /// <summary>
    /// The kind matches, and so do the filters that are set (ADR 0110, section 2): <c>source</c>, <c>reason</c>, and <c>label</c>. For
    /// <c>task-labelled</c> the label is the one that was added; for any other event it must be among the task's labels. An empty filter matches all.
    /// </summary>
    public static bool Matches(PromptSchedule schedule, ScheduleEvent evt)
    {
        if (schedule.EventKind != evt.Kind)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(schedule.EventLabel))
        {
            var has = evt.Kind == ScheduleEventKinds.TaskLabelled
                ? string.Equals(schedule.EventLabel, evt.Label, StringComparison.OrdinalIgnoreCase)
                : evt.Labels.Contains(schedule.EventLabel, StringComparer.OrdinalIgnoreCase);
            if (!has)
            {
                return false;
            }
        }
        else if (evt.Kind == ScheduleEventKinds.TaskLabelled)
        {
            return false;
        }

        return (string.IsNullOrWhiteSpace(schedule.EventSource) || string.Equals(schedule.EventSource, evt.Source, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrWhiteSpace(schedule.EventReason) || string.Equals(schedule.EventReason, evt.Reason, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The (automation, event) pairs that are due: the automation is on, the event matches and happened after the automation
    /// was made, and its once-only key was not used. Nothing runs; the UI process uses this to know whether to start a tick.
    /// </summary>
    public IReadOnlyList<(PromptSchedule Schedule, ScheduleEvent Event)> Due()
    {
        var waiting = store.List().Where(s => s.Enabled && s.IsEvent).ToList();
        var due = new List<(PromptSchedule, ScheduleEvent)>();
        if (waiting.Count == 0)
        {
            return due;
        }

        var events = source.Since(_clock.GetUtcNow() - Lookback);
        foreach (var schedule in waiting)
        {
            foreach (var evt in events.Where(e => e.At >= schedule.CreatedAt && Matches(schedule, e)))
            {
                if (!store.OnceKeyUsed(schedule.Id, KeyOf(evt)))
                {
                    due.Add((schedule, evt));
                }
            }
        }

        return due;
    }

    /// <summary>Runs the automations whose event happened and has not fired yet. Returns what ran.</summary>
    public async Task<IReadOnlyList<PromptRunOutcome>> TickAsync(CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runner);
        var fired = new List<PromptRunOutcome>();
        foreach (var (schedule, evt) in Due())
        {
            ct.ThrowIfCancellationRequested();
            var outcome = await runner.RunAsync(schedule, true, ct, evt).ConfigureAwait(false);
            if (outcome.Run is not null)
            {
                fired.Add(outcome);
            }
        }

        return fired;
    }
}
