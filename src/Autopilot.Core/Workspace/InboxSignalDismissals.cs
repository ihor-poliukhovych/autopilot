namespace Autopilot.Core.Workspace;

/// <summary>
/// One task signal a person dismissed in the Inbox (task 830): the task, the kind and the head ("" when the signal had
/// none), and when that signal was written (null when no such signal was found).
/// </summary>
public sealed record InboxSignalDismissal(string WorkItemId, string Kind, string Head, DateTimeOffset? SignalAt);

/// <summary>
/// The dismissed task signals of one project, in the workspace database. The table is created here, not by a numbered
/// migration (as <c>agent_runs</c>): the schema version stays, so an older running pool keeps working after a UI-only
/// deploy.
/// </summary>
public sealed class InboxSignalDismissals(Workspace workspace, string projectKey)
{
    private const string TableSql = """
        CREATE TABLE IF NOT EXISTS inbox_signal_dismissals (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            project_key TEXT NOT NULL,
            work_item_id TEXT NOT NULL,
            kind TEXT NOT NULL,
            head TEXT NOT NULL DEFAULT '',
            signal_at TEXT NOT NULL DEFAULT '',
            dismissed_at TEXT NOT NULL,
            UNIQUE (project_key, work_item_id, kind, head)
        )
        """;

    /// <summary>Records the dismissal of one (task, kind, head). A second call for the same one changes nothing.</summary>
    public void Add(string workItemId, string kind, string? head, DateTimeOffset? signalAt, DateTimeOffset dismissedAt)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, TableSql);
        Db.Execute(connection,
            "INSERT OR IGNORE INTO inbox_signal_dismissals (project_key, work_item_id, kind, head, signal_at, dismissed_at) VALUES ($k, $i, $kind, $h, $s, $at)",
            ("$k", projectKey), ("$i", workItemId), ("$kind", kind), ("$h", head ?? string.Empty),
            ("$s", signalAt is { } at ? Db.Stamp(at) : string.Empty), ("$at", Db.Stamp(dismissedAt)));
    }

    public IReadOnlyList<InboxSignalDismissal> List()
    {
        using var connection = workspace.Open();
        Db.Execute(connection, TableSql);
        return Db.Query(connection,
            r => new InboxSignalDismissal(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3) is { Length: > 0 } at ? Db.ParseStamp(at) : null),
            "SELECT work_item_id, kind, head, signal_at FROM inbox_signal_dismissals WHERE project_key = $k ORDER BY id",
            ("$k", projectKey));
    }
}
