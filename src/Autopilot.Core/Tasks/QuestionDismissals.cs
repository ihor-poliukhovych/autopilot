using Autopilot.Core.Local;
using Autopilot.Core.Workspace;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tasks;

/// <summary>
/// The Inbox questions a person dismissed (#826, ADR 0081), kept in the workspace database, one row per item and
/// per triage it hid. A new triage of the item has a new time, so its new question shows again. The row says who
/// dismissed it and when; for a task of a local-task project the task history says it too.
/// </summary>
public sealed class QuestionDismissals(Ws workspace, string projectKey)
{
    /// <summary>The triage times of the dismissed questions, by item id.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<DateTimeOffset>> All()
    {
        using var connection = workspace.Open();
        var rows = Db.Query(connection, r => (Id: r.GetString(0), At: Db.ParseStamp(r.GetString(1))),
            "SELECT item_id, item_triage_at FROM inbox_question_dismissals WHERE project_key = $p", ("$p", projectKey));
        return rows.GroupBy(r => r.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlySet<DateTimeOffset>)g.Select(r => r.At).ToHashSet(), StringComparer.Ordinal);
    }

    /// <summary>True when this very question (this item, this triage time) was dismissed.</summary>
    public static bool Hides(string itemId, DateTimeOffset triageAt, IReadOnlyDictionary<string, IReadOnlySet<DateTimeOffset>> all) =>
        all.TryGetValue(itemId, out var times) && times.Contains(triageAt);

    /// <summary>
    /// Hides the question the item has now. For a local task it adds the history entry "Question dismissed by ..."; the
    /// task stays open. Nothing is written to a tracker.
    /// </summary>
    public void Dismiss(string itemId, DateTimeOffset triageAt, string who, DateTimeOffset now, LocalTaskService? tasks = null)
    {
        using (var connection = workspace.Open())
        {
            Db.Execute(connection,
                "INSERT INTO inbox_question_dismissals (project_key, item_id, item_triage_at, dismissed_by, dismissed_at) VALUES ($p, $i, $t, $w, $d) "
                + "ON CONFLICT (project_key, item_id, item_triage_at) DO UPDATE SET dismissed_by = $w, dismissed_at = $d",
                ("$p", projectKey), ("$i", itemId), ("$t", Db.Stamp(triageAt)), ("$w", who), ("$d", Db.Stamp(now)));
        }

        if (tasks is not null && LocalTaskService.TryParseNumber(itemId, out var number) && tasks.Get(number) is not null)
        {
            tasks.AppendHistory(number, LocalTaskService.HistoryKind.Updated, $"Question dismissed by {who}.");
        }
    }

    /// <summary>Shows the item's dismissed questions again (Undo). False when none was dismissed.</summary>
    public bool Restore(string itemId)
    {
        using var connection = workspace.Open();
        return Db.Execute(connection, "DELETE FROM inbox_question_dismissals WHERE project_key = $p AND item_id = $i", ("$p", projectKey), ("$i", itemId)) > 0;
    }

    /// <summary>Who dismissed which question and when, newest first (for tests and diagnostics).</summary>
    public IReadOnlyList<(string ItemId, DateTimeOffset TriageAt, string By, DateTimeOffset At)> List()
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => (r.GetString(0), Db.ParseStamp(r.GetString(1)), r.GetString(2), Db.ParseStamp(r.GetString(3))),
            "SELECT item_id, item_triage_at, dismissed_by, dismissed_at FROM inbox_question_dismissals WHERE project_key = $p ORDER BY dismissed_at DESC", ("$p", projectKey));
    }

    /// <summary>
    /// The time of the question the item has now: its stored needs-human triage, or for a process-improvement task
    /// outside the pool (ADR 0057, no triage) the creation time of the local task. Null when it has no question.
    /// </summary>
    public static async Task<DateTimeOffset?> CurrentQuestionTimeAsync(TriageStore triage, LocalTaskService? tasks, string itemId, CancellationToken ct)
    {
        if (await triage.LoadRecordAsync(itemId, ct).ConfigureAwait(false) is { Result.Label: TriageLabel.NeedsHuman } record)
        {
            return record.TriagedAt;
        }

        return tasks is not null && LocalTaskService.TryParseNumber(itemId, out var number) && tasks.Get(number) is { } task
            && task.Labels.Contains(Autopilot.Core.Scheduling.ScheduledPromptRunner.ProcessImprovementLabel, StringComparer.OrdinalIgnoreCase)
            ? task.CreatedAt
            : null;
    }
}
