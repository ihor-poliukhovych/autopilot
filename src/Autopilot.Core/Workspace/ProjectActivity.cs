using Autopilot.Core.Pool;

namespace Autopilot.Core.Workspace;

/// <summary>The project has work that is active now; a rename or a removal of its data is refused.</summary>
public sealed class ProjectBusyException(string message) : Exception(message);

/// <summary>What is active for a project: a run lock, an alive pool run or a held task lock. Shared by rename and remove.</summary>
public static class ProjectActivity
{
    /// <summary>A sentence about what is active for the project, or null when nothing is.</summary>
    public static string? ActiveWork(Workspace workspace, string key, Func<int, bool>? isAlive = null, TimeProvider? clock = null)
    {
        isAlive ??= ProjectRunLock.IsAlive;
        clock ??= TimeProvider.System;
        if (new ProjectRunLock(workspace, isAlive, clock: clock).Holder(key) is { } holder)
        {
            return $"{holder.Owner} is running (process {holder.Pid}).";
        }

        if (new PoolStateStore(workspace, key).IsRunAlive(clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, isAlive, -1))
        {
            return "a pool run is alive.";
        }

        string[] ids;
        using (var connection = workspace.Open())
        {
            ids = Db.Query(connection, r => r.GetString(0), "SELECT work_item_id FROM task_locks WHERE project_key = $k", ("$k", key)).ToArray();
        }

        var tasks = new TaskRunLock(workspace, isAlive, clock: clock);
        foreach (var id in ids)
        {
            if (tasks.Holder(key, id) is { } held)
            {
                var conflict = ConflictRequeueStore.ClaimKey(string.Empty);
                return id.StartsWith("@triage-", StringComparison.Ordinal)
                    ? $"a triage of task {id["@triage-".Length..]} is running ({held.Owner}, process {held.Pid})."
                    : id.StartsWith(conflict, StringComparison.Ordinal)
                        ? $"a conflicting pull request of task {id[conflict.Length..]} is being handled (process {held.Pid})."
                        : $"task {id} is being worked on ({held.Owner}, process {held.Pid}).";
            }
        }

        return null;
    }
}
