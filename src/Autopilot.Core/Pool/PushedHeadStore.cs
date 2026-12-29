using Autopilot.Core.Workspace;

namespace Autopilot.Core.Pool;

/// <summary>
/// ADR 0269. The commits the pool pushed to a task branch (the publisher and <see cref="PublishedBranchUpdater"/>), and the tasks a
/// person took out of the pool. A pull request whose head is not recorded here, or a branch with no record at all, holds a person's commits.
/// </summary>
public class PushedHeadStore(Workspace.Workspace workspace, string projectKey)
{
    public virtual void Record(string workItemId, string branch, string head, DateTimeOffset at)
    {
        if (string.IsNullOrWhiteSpace(head))
        {
            return;
        }

        using var connection = workspace.Open();
        Db.Execute(connection,
            "INSERT OR IGNORE INTO pool_pushed_heads (project_key, work_item_id, branch, head, at) VALUES ($k, $i, $b, $h, $t)",
            ("$k", projectKey), ("$i", workItemId), ("$b", branch), ("$h", head.Trim().ToLowerInvariant()), ("$t", Db.Stamp(at)));
    }

    /// <summary>True when the pool pushed exactly this commit to this branch of the task.</summary>
    public bool WasPushed(string workItemId, string branch, string? head)
    {
        if (string.IsNullOrWhiteSpace(head))
        {
            return false;
        }

        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetString(0),
            "SELECT head FROM pool_pushed_heads WHERE project_key = $k AND work_item_id = $i AND branch = $b AND head = $h",
            ("$k", projectKey), ("$i", workItemId), ("$b", branch), ("$h", head.Trim().ToLowerInvariant())).Count > 0;
    }

    /// <summary>A person took the task out of the pool (<c>pool remove</c>).</summary>
    public void MarkRemovedByPerson(string workItemId, DateTimeOffset? at = null)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "INSERT OR REPLACE INTO pool_person_removals (project_key, work_item_id, at) VALUES ($k, $i, $t)",
            ("$k", projectKey), ("$i", workItemId), ("$t", Db.Stamp(at ?? TimeProvider.System.GetUtcNow())));
    }

    /// <summary>When a person took the task out of the pool, or null when no such removal is recorded.</summary>
    public DateTimeOffset? PersonRemovedAt(string workItemId)
    {
        using var connection = workspace.Open();
        var rows = Db.Query(connection, r => r.GetString(0),
            "SELECT at FROM pool_person_removals WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId));
        return rows.Count > 0 ? Db.ParseStamp(rows[0]) : null;
    }

    /// <summary>A person added the task again (<c>pool add</c>).</summary>
    public void ClearRemoved(string workItemId)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "DELETE FROM pool_person_removals WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId));
    }

    public bool IsRemovedByPerson(string workItemId)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetString(0),
            "SELECT work_item_id FROM pool_person_removals WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId)).Count > 0;
    }
}
