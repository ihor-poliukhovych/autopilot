using System.Globalization;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Scheduling;

/// <summary>The events of a project that can start an automation (task 585).</summary>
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
}

/// <summary>One event. <see cref="Id"/> is unique per event: the once-only key of the run it starts is built from it.</summary>
public sealed record ScheduleEvent(string Id, string Kind, DateTimeOffset At)
{
    public int? TaskNumber { get; init; }

    public string? Title { get; init; }

    public string? Label { get; init; }

    /// <summary>The run result: the pool's end state, or the first line of the failure.</summary>
    public string? Result { get; init; }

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

        if (Label is not null)
        {
            lines.Add($"Label: {Label}");
        }

        if (Result is not null)
        {
            lines.Add($"Result: {Result}");
        }

        lines.Add($"At: {At:yyyy-MM-dd HH:mm} UTC");
        return string.Join('\n', lines);
    }
}

/// <summary>Where the events come from. Tests use a fake; the workspace one reads the task history and the run tables.</summary>
public interface IScheduleEventSource
{
    /// <summary>The events that happened at or after <paramref name="since"/>, oldest first.</summary>
    IReadOnlyList<ScheduleEvent> Since(DateTimeOffset since);
}

/// <summary>Reads the events of one project from the workspace database.</summary>
public sealed class WorkspaceScheduleEventSource(Workspace.Workspace workspace, string projectKey) : IScheduleEventSource
{
    public IReadOnlyList<ScheduleEvent> Since(DateTimeOffset since)
    {
        var tasks = new LocalTaskService(workspace, projectKey);
        string? Title(int number) => tasks.Get(number)?.Title;
        var events = new List<ScheduleEvent>();
        using var connection = workspace.Open();

        // Labels: every history entry "Labels: a, b" is the full set; a label that was not in the entry before is new.
        var before = new Dictionary<int, HashSet<string>>();
        var entries = Workspace.Db.Query(connection, r => (Id: r.GetInt64(0), Task: r.GetInt32(1), Summary: r.GetString(2), At: Workspace.Db.ParseStamp(r.GetString(3))),
            "SELECT id, task_number, summary, created_at FROM task_history WHERE project_key = $k AND kind = $kind ORDER BY id", ("$k", projectKey), ("$kind", LocalTaskService.HistoryKind.Labels));
        foreach (var entry in entries)
        {
            var text = entry.Summary.StartsWith("Labels:", StringComparison.Ordinal) ? entry.Summary["Labels:".Length..].Trim() : string.Empty;
            var set = text is "" or "(none)"
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), StringComparer.OrdinalIgnoreCase);
            before.TryGetValue(entry.Task, out var previous);
            before[entry.Task] = set;
            if (entry.At < since)
            {
                continue;
            }

            foreach (var label in set.Where(l => previous is null || !previous.Contains(l)))
            {
                events.Add(new ScheduleEvent($"label:{entry.Task.ToString(CultureInfo.InvariantCulture)}:{label.ToLowerInvariant()}:{entry.Id.ToString(CultureInfo.InvariantCulture)}", ScheduleEventKinds.TaskLabelled, entry.At)
                {
                    TaskNumber = entry.Task,
                    Title = Title(entry.Task),
                    Label = label,
                });
            }
        }

        // Pool runs that finished.
        foreach (var run in Workspace.Db.Query(connection, r => (Id: r.GetString(0), At: Workspace.Db.ParseStamp(r.GetString(1)), State: r.GetString(2), Done: r.GetInt32(3), Parked: r.GetInt32(4)),
            "SELECT run_id, finished_at, end_state, done_count, parked_count FROM pool_run_history WHERE project_key = $k ORDER BY finished_at", ("$k", projectKey)).Where(r => r.At >= since))
        {
            events.Add(new ScheduleEvent($"pool-run:{run.Id}", ScheduleEventKinds.PoolRunFinished, run.At)
            {
                Result = $"{run.State}, {run.Done} done, {run.Parked} parked",
            });
        }

        // Task runs that failed: an implementer step that ended without success.
        try
        {
            foreach (var step in Workspace.Db.Query(connection, r => (Id: r.GetInt64(0), Task: r.GetString(1), At: Workspace.Db.ParseStamp(r.GetString(2)), Error: r.IsDBNull(3) ? null : r.GetString(3)),
                "SELECT id, task_id, ended_at, error FROM agent_runs WHERE project_key = $k AND role = 'implementer' AND succeeded = 0 AND ended_at IS NOT NULL ORDER BY id", ("$k", projectKey)).Where(r => r.At >= since))
            {
                var number = int.TryParse(step.Task, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : (int?)null;
                events.Add(new ScheduleEvent($"run-failed:{step.Id.ToString(CultureInfo.InvariantCulture)}", ScheduleEventKinds.TaskRunFailed, step.At)
                {
                    TaskNumber = number,
                    Title = number is { } num ? Title(num) : step.Task,
                    Result = PromptRunRules.FirstLine(step.Error) is { Length: > 0 } line ? line : "failed",
                });
            }
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1)
        {
            // No agent_runs table yet: no task has run.
        }

        return [.. events.OrderBy(e => e.At)];
    }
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

    public static bool Matches(PromptSchedule schedule, ScheduleEvent evt) =>
        schedule.EventKind == evt.Kind
        && (evt.Kind != ScheduleEventKinds.TaskLabelled || string.Equals(schedule.EventLabel, evt.Label, StringComparison.OrdinalIgnoreCase));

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
