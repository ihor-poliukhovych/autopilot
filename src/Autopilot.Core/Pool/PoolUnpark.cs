using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pool;

/// <summary>What <see cref="PoolUnpark.Run"/> did: the task is back in the pool, was not parked, or was refused (with one line per blocking dependency).</summary>
public sealed record PoolUnparkResult(bool Unparked, bool WasParked, IReadOnlyList<string> Blocked, bool FromTracker = false)
{
    /// <summary>
    /// The sentence the CLI prints and the Web returns as the error. A tracker copy's comments stay untrusted prompt data
    /// (ADR 0123), so for it the sentence does not promise them to the agent.
    /// </summary>
    public string Message(string taskId) =>
        Unparked ? FromTracker ? $"{taskId} is back in the pool." : $"{taskId} is back in the pool. {ParkedEndings.CommentsGivenToAgent}"
        : !WasParked ? $"{taskId} was not parked."
        : string.Join(Environment.NewLine, Blocked);
}

/// <summary>
/// The one rule behind "pool unpark" and the Web Retry: a parked task goes back in the pool only when each of its
/// depends-on tasks is queued, running, merged or closed. An open dependency outside the pool would park it again.
/// </summary>
public static class PoolUnpark
{
    /// <summary>
    /// Puts the parked task back. A <paramref name="note"/> is stored as a comment the way <see cref="ParkedEndings.RetryWithNote"/>
    /// stores it, after the dependency check, so a refused task gets no comment.
    /// </summary>
    public static PoolUnparkResult Run(Workspace.Workspace workspace, string projectKey, string taskId, string? note = null, string? author = null)
    {
        var state = new PoolStateStore(workspace, projectKey);
        if (!state.Parked().Any(p => string.Equals(p.WorkItemId, taskId, StringComparison.Ordinal)))
        {
            return new PoolUnparkResult(false, false, []);
        }

        var pool = new PoolService(workspace, projectKey);
        var blocked = Blockers(workspace, projectKey, taskId, state, pool);
        if (blocked.Count > 0)
        {
            return new PoolUnparkResult(false, true, blocked);
        }

        var tasks = new LocalTaskService(workspace, projectKey);
        var fromTracker = tasks.FindByExternalId(taskId) is not null;
        if (!string.IsNullOrWhiteSpace(note) && Find(tasks, taskId) is { } noted)
        {
            // The same code as "Send back with a note" in the Inbox: the comment, fresh retries, back in the pool.
            ParkedEndings.RetryWithNote(tasks, state, pool, noted.Number, note, author ?? LocalTaskService.DefaultAuthor(), taskId: taskId);
            return new PoolUnparkResult(true, true, [], fromTracker);
        }

        var removed = state.Unpark(taskId);
        if (removed)
        {
            pool.Add(taskId);
        }

        return new PoolUnparkResult(removed, removed, [], fromTracker);
    }

    /// <summary>
    /// A person adds a task to the queue ("pool add", the web page). A parked entry it still has goes first, as "pool unpark"
    /// removes it. False, and nothing changes, when the task is already in the pool. No hold ends here: the gate and the
    /// pipeline check an assertion approval, a blocked path and the security label again when the task runs.
    /// </summary>
    public static bool Add(PoolStateStore state, PoolService pool, string taskId)
    {
        if (pool.List().Any(e => string.Equals(e.WorkItemId, taskId, StringComparison.Ordinal)))
        {
            return false;
        }

        if (state.Parked().Any(p => string.Equals(p.WorkItemId, taskId, StringComparison.Ordinal)))
        {
            state.Unpark(taskId);
        }

        return pool.Add(taskId);
    }

    private static List<string> Blockers(Workspace.Workspace workspace, string projectKey, string taskId, PoolStateStore state, PoolService pool)
    {
        var blocked = new List<string>();
        var tasks = new LocalTaskService(workspace, projectKey);
        var task = Find(tasks, taskId);
        if (task is null)
        {
            return blocked;
        }

        var queued = pool.List().Select(e => e.WorkItemId).ToHashSet(StringComparer.Ordinal);
        queued.UnionWith(state.Slots().Where(s => s.State == "running").Select(s => s.WorkItemId));
        var merged = new PoolRunEventStore(workspace, projectKey).MergedTaskIds().ToHashSet(StringComparer.Ordinal);
        var taskSource = new Workspace.ProjectRegistry(workspace).Get(projectKey)?.TaskSource ?? Workspace.ProjectRegistry.LocalSource;
        foreach (var dependency in PoolTaskHints.DependenciesFrom(task.Labels).Distinct(StringComparer.Ordinal))
        {
            // The same id the pool waits under; a label the pool cannot resolve is no wait.
            var resolved = DependencyIds.Resolve(taskSource, tasks, dependency);
            if (resolved is null)
            {
                continue;
            }

            var found = Find(tasks, resolved);
            if (found is null || found.Closed || queued.Contains(resolved) || queued.Contains(found.Id) || merged.Contains(resolved) || merged.Contains(found.Id))
            {
                continue;
            }

            blocked.Add($"{taskId} waits for {dependency}, which is not in the pool: add {dependency} first");
        }

        return blocked;
    }

    // The task the id names: a tracker copy by its external id (ADR 0166), else a local task by its number.
    // Only the task being unparked and ids already resolved by DependencyIds are looked up here.
    private static LocalTask? Find(LocalTaskService tasks, string id) =>
        tasks.FindByExternalId(id) ?? (int.TryParse(id, out var number) ? tasks.Get(number) : null);
}
