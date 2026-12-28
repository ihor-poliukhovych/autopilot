using Autopilot.Core.Local;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Pool;

/// <summary>
/// One task in the pool. <paramref name="Position"/> is its place in the pool list (what <c>pool move</c> changes);
/// <paramref name="Started"/> is true when its pipeline has started, so the pool takes it before tasks that have not (ADR 0075).
/// </summary>
public sealed record PoolEntry(string WorkItemId, int Position, DateTimeOffset AddedAt, bool Started = false, bool Urgent = false);

/// <summary>The queue of work items a person picked for the agent, stored in the workspace database.</summary>
public sealed class PoolService(Workspace.Workspace workspace, string projectKey)
{
    /// <summary>Adds an item at the end. Returns false when it is already in the pool.</summary>
    public bool Add(string workItemId)
    {
        if (!ProjectPaths.IsValidId(workItemId))
        {
            throw new WorkspaceException(ProjectPaths.InvalidIdMessage(workItemId));
        }

        using var connection = workspace.Open();
        using var max = Db.Command(connection, "SELECT COALESCE(MAX(position), 0) + 1 FROM pool_items WHERE project_key = $k", ("$k", projectKey));
        var next = Convert.ToInt32(max.ExecuteScalar());
        var added = Db.Execute(connection,
            "INSERT OR IGNORE INTO pool_items (project_key, work_item_id, position, added_at) VALUES ($k, $i, $p, $t)",
            ("$k", projectKey), ("$i", workItemId), ("$p", next), ("$t", Db.Stamp(TimeProvider.System.GetUtcNow()))) > 0;
        if (added)
        {
            // A task labelled urgent goes to the front of the waiting tasks, behind the urgent ones already there.
            PlaceUrgent(connection, workItemId);
        }

        return added;
    }

    /// <summary>The label that puts a task first in the pool (ADR 0270).</summary>
    public const string UrgentLabel = "urgent";

    /// <summary>
    /// Moves a task that is in the pool and carries the label <see cref="UrgentLabel"/> behind the urgent tasks at the front
    /// of the list. Called when the label is added to a waiting task. Returns false when nothing moved.
    /// </summary>
    public bool PrioritiseUrgent(string workItemId)
    {
        using var connection = workspace.Open();
        return PlaceUrgent(connection, workItemId);
    }

    private bool PlaceUrgent(SqliteConnection connection, string workItemId)
    {
        var urgent = UrgentIds(connection);
        if (!urgent.Contains(workItemId))
        {
            return false;
        }

        var ids = Ids(connection);
        var current = ids.FindIndex(i => string.Equals(i, workItemId, StringComparison.Ordinal));
        if (current < 0)
        {
            return false;
        }

        ids.RemoveAt(current);
        var target = 0;
        while (target < ids.Count && urgent.Contains(ids[target]))
        {
            target++;
        }

        ids.Insert(target, workItemId);
        Renumber(connection, ids);
        return target != current;
    }

    // The pool items of this project whose task carries the urgent label (a pool item is the number of a local task).
    private HashSet<string> UrgentIds(SqliteConnection connection)
    {
        var rows = Db.Query(connection, r => (Id: r.GetString(0), Json: r.IsDBNull(1) ? string.Empty : r.GetString(1)),
            "SELECT p.work_item_id, t.labels_json FROM pool_items p JOIN tasks t ON t.project_key = p.project_key AND CAST(t.number AS TEXT) = p.work_item_id WHERE p.project_key = $k",
            ("$k", projectKey));
        return [.. rows.Where(r => HasUrgent(r.Json)).Select(r => r.Id)];
    }

    private static bool HasUrgent(string labelsJson)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(labelsJson);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array
                && document.RootElement.EnumerateArray().Any(l => l.ValueKind == System.Text.Json.JsonValueKind.String
                    && string.Equals(l.GetString(), UrgentLabel, StringComparison.OrdinalIgnoreCase));
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    public bool Remove(string workItemId)
    {
        using var connection = workspace.Open();
        var removed = Db.Execute(connection, "DELETE FROM pool_items WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId)) > 0;
        DropStatusRow(connection, workItemId);
        if (removed)
        {
            Renumber(connection, Ids(connection));
        }

        return removed;
    }

    /// <summary>Removes an item on a connection the caller owns (so it can share a transaction). True when it was in the pool.</summary>
    internal bool RemoveIn(SqliteConnection connection, string workItemId)
    {
        var removed = Db.Execute(connection, "DELETE FROM pool_items WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId)) > 0;
        DropStatusRow(connection, workItemId);
        if (removed)
        {
            Renumber(connection, Ids(connection));
        }

        return removed;
    }

    // #537: a task that leaves the pool leaves its pool_status row too, in any state (an interrupted row would say it is still in the pool).
    private void DropStatusRow(SqliteConnection connection, string workItemId) =>
        Db.Execute(connection, "DELETE FROM pool_status WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId));

    public IReadOnlyList<PoolEntry> List()
    {
        using var connection = workspace.Open();
        var urgent = UrgentIds(connection);
        return Db.Query(connection, r => new PoolEntry(r.GetString(0), r.GetInt32(1), Db.ParseStamp(r.GetString(2)), false, urgent.Contains(r.GetString(0))),
            "SELECT work_item_id, position, added_at FROM pool_items WHERE project_key = $k ORDER BY position", ("$k", projectKey));
    }

    /// <summary>
    /// The pool in the order the pool runs it (ADR 0075): started tasks (<see cref="PoolStateStore.StartedTasks"/>) first, then
    /// the others, each group in pool-list order. Each entry keeps its list position and says whether it has started.
    /// </summary>
    public IReadOnlyList<PoolEntry> RunOrder(IReadOnlySet<string> started) =>
        PoolOrder.StartedFirst(List().Select(e => e with { Started = started.Contains(e.WorkItemId) }), e => e.WorkItemId, started);

    /// <summary>Moves an item to a 1-based position (clamped to the pool's size). Returns false when it is not in the pool.</summary>
    public bool Move(string workItemId, int position)
    {
        using var connection = workspace.Open();
        var ids = Ids(connection);
        var current = ids.FindIndex(i => string.Equals(i, workItemId, StringComparison.Ordinal));
        if (current < 0)
        {
            return false;
        }

        ids.RemoveAt(current);
        ids.Insert(Math.Clamp(position - 1, 0, ids.Count), workItemId);
        Renumber(connection, ids);
        return true;
    }

    public int Clear()
    {
        using var connection = workspace.Open();
        var cleared = Db.Execute(connection, "DELETE FROM pool_items WHERE project_key = $k", ("$k", projectKey));
        Db.Execute(connection, "DELETE FROM pool_status WHERE project_key = $k", ("$k", projectKey));
        return cleared;
    }

    private List<string> Ids(SqliteConnection connection) =>
        Db.Query(connection, r => r.GetString(0), "SELECT work_item_id FROM pool_items WHERE project_key = $k ORDER BY position", ("$k", projectKey));

    private void Renumber(SqliteConnection connection, List<string> ids)
    {
        for (var index = 0; index < ids.Count; index++)
        {
            Db.Execute(connection, "UPDATE pool_items SET position = $p WHERE project_key = $k AND work_item_id = $i",
                ("$p", index + 1), ("$k", projectKey), ("$i", ids[index]));
        }
    }
}
