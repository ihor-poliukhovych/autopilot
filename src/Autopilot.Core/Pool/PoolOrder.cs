namespace Autopilot.Core.Pool;

/// <summary>
/// The order in which the pool takes its queued tasks (ADR 0075): tasks whose pipeline has started go first, in their
/// pool-list order, then the tasks that have not started, in their pool-list order. Dependencies, overlapping paths,
/// parked tasks and pauses are checked as before on each task; the order only says which task is looked at first.
/// </summary>
public static class PoolOrder
{
    /// <summary>
    /// The agent-run kinds (<see cref="PoolStateStore.CountAgentRun"/>) that mean a task's pipeline has started: a step
    /// after triage ran for it, the same work runs a task's budget counts. Triage and master runs do not count: they
    /// happen to tasks that have not started.
    /// </summary>
    public static IReadOnlyList<string> StartedKinds => TaskBudget.RunKinds;

    /// <summary>The slot state a dead run leaves on its tasks (<see cref="PoolStateStore.ReleaseDead"/>).</summary>
    public const string InterruptedState = "interrupted";

    /// <summary>
    /// The ids in run order: the ids in <paramref name="started"/> first, then the others, each group in the order given.
    /// </summary>
    public static List<string> StartedFirst(IEnumerable<string> ids, IReadOnlySet<string> started) =>
        StartedFirst(ids, id => id, started);

    /// <summary>The items in run order, by the id <paramref name="idOf"/> gives; see <see cref="StartedFirst(IEnumerable{string}, IReadOnlySet{string})"/>.</summary>
    public static List<T> StartedFirst<T>(IEnumerable<T> items, Func<T, string> idOf, IReadOnlySet<string> started)
    {
        var list = items.ToList();
        if (started.Count == 0)
        {
            return list;
        }

        return [.. list.Where(i => started.Contains(idOf(i))), .. list.Where(i => !started.Contains(idOf(i)))];
    }
}
