using Autopilot.Core.Workspace;

namespace Autopilot.Core.Pool;

/// <summary>One thing that happened to a pool run.</summary>
public sealed record PoolRunEventRecord(string RunId, DateTimeOffset At, PoolRunEvent Event, string? TaskId, string? Detail);

/// <summary>
/// Appends and reads the events of pool runs (table <c>pool_run_events</c>). With a <paramref name="projectKey"/> the store
/// writes it on every event and reads only that project's events (rows without a project are hidden); without one it
/// reads every event of the workspace.
/// </summary>
public class PoolRunEventStore(Workspace.Workspace workspace, string? projectKey = null)
{
    // " AND project_key = $pk" when scoped, else nothing; each query below has a WHERE clause already.
    private string Scope => projectKey is null ? string.Empty : " AND project_key = $pk";

    private (string, object?)[] Args(params (string, object?)[] args) => projectKey is null ? args : [.. args, ("$pk", projectKey)];

    public void Append(string runId, PoolRunEvent runEvent, DateTimeOffset at, string? taskId = null, string? detail = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        using var connection = workspace.Open();
        Db.Execute(connection,
            "INSERT INTO pool_run_events (run_id, at, event, task_id, detail, project_key) VALUES ($r, $t, $e, $i, $d, $pk)",
            ("$r", runId), ("$t", Db.Stamp(at)), ("$e", runEvent.ToString()), ("$i", taskId), ("$d", detail), ("$pk", projectKey));
    }

    /// <summary>The id of the run whose newest event was appended last, or null when no run has events.</summary>
    public string? LatestRunId()
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetString(0), "SELECT run_id FROM pool_run_events WHERE 1 = 1" + Scope + " ORDER BY id DESC LIMIT 1", Args()).FirstOrDefault();
    }

    /// <summary>The events of one run in the order they were appended. Empty when there are none.</summary>
    public IReadOnlyList<PoolRunEventRecord> Read(string runId)
    {
        using var connection = workspace.Open();
        return Db.Query(connection,
            r => new PoolRunEventRecord(r.GetString(0), Db.ParseStamp(r.GetString(1)), Enum.Parse<PoolRunEvent>(r.GetString(2)), Db.StringOrNull(r, 3), Db.StringOrNull(r, 4)),
            "SELECT run_id, at, event, task_id, detail FROM pool_run_events WHERE run_id = $r" + Scope + " ORDER BY id",
            Args(("$r", runId)));
    }

    /// <summary>The events of one kind in any run, oldest first.</summary>
    public IReadOnlyList<PoolRunEventRecord> OfKind(PoolRunEvent kind) => Query("WHERE event = $e" + Scope + " ORDER BY id", kind);

    /// <summary>Every task any pool run worked on (an event names it), once each (D-051).</summary>
    public IReadOnlyList<string> TaskIds()
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetString(0), "SELECT DISTINCT task_id FROM pool_run_events WHERE task_id IS NOT NULL" + Scope, Args());
    }

    /// <summary>The newest event of one kind in any run, or null.</summary>
    public PoolRunEventRecord? LatestOfKind(PoolRunEvent kind) => Query("WHERE event = $e" + Scope + " ORDER BY id DESC LIMIT 1", kind).FirstOrDefault();

    /// <summary>
    /// The release the latest run covers: a release name or "none", kept on its start event. Null when that
    /// run has no scope or there is no run.
    /// </summary>
    public string? LatestRunRelease() => LatestOfKind(PoolRunEvent.Start)?.Detail;

    /// <summary>The merges and the parked tasks of every run, oldest first (what the self-check counts).</summary>
    public IReadOnlyList<PoolRunEventRecord> MergesAndParks()
    {
        using var connection = workspace.Open();
        return Db.Query(connection, Row,
            "SELECT run_id, at, event, task_id, detail FROM pool_run_events WHERE event IN ($m, $p)" + Scope + " ORDER BY id",
            Args(("$m", nameof(PoolRunEvent.TaskMerged)), ("$p", nameof(PoolRunEvent.TaskParked))));
    }

    /// <summary>
    /// When each task last got a <see cref="PoolRunEvent.TaskMerged"/> event, in any run. The pool records it also for a task
    /// that is only published and waits for a person to merge it.
    /// </summary>
    public virtual IReadOnlyDictionary<string, DateTimeOffset> LatestMerges() =>
        Query("WHERE event = $e AND task_id IS NOT NULL" + Scope, PoolRunEvent.TaskMerged)
            .GroupBy(e => e.TaskId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Max(e => e.At), StringComparer.Ordinal);

    private IReadOnlyList<PoolRunEventRecord> Query(string where, PoolRunEvent kind)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, Row, "SELECT run_id, at, event, task_id, detail FROM pool_run_events " + where, Args(("$e", kind.ToString())));
    }

    private static PoolRunEventRecord Row(Microsoft.Data.Sqlite.SqliteDataReader r) =>
        new(r.GetString(0), Db.ParseStamp(r.GetString(1)), Enum.Parse<PoolRunEvent>(r.GetString(2)), Db.StringOrNull(r, 3), Db.StringOrNull(r, 4));

    /// <summary>
    /// The ids of the tasks merged (event TaskMerged) since the last final PR was approved (event PersonApproved,
    /// in any run), each once, oldest first. Without an approval yet, every merge counts.
    /// </summary>
    public IReadOnlyList<string> MergedTaskIds()
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetString(0),
            "SELECT task_id FROM pool_run_events WHERE event = $e AND task_id IS NOT NULL" + Scope
            + " AND id > COALESCE((SELECT MAX(id) FROM pool_run_events WHERE event = $a" + Scope + "), 0) GROUP BY task_id ORDER BY MIN(id)",
            Args(("$e", nameof(PoolRunEvent.TaskMerged)), ("$a", nameof(PoolRunEvent.PersonApproved))));
    }
}
