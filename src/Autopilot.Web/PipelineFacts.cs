using Autopilot.Core.Pool;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;

namespace Autopilot.Web;

/// <summary>
/// What the pool knows about a task that the list entry does not carry: why it is parked and where the pool merged it
/// (the event "Merged into &lt;branch&gt; as &lt;sha&gt;"). Read once per list, used for each card.
/// </summary>
public sealed class PipelineFacts
{
    private readonly IReadOnlyDictionary<string, string> _parked;
    private readonly IReadOnlyDictionary<string, PoolRunEventRecord> _merged;
    private readonly IReadOnlyDictionary<string, DateTimeOffset> _released;
    private readonly IReadOnlySet<string> _groups;

    public PipelineFacts(IReadOnlyDictionary<string, string> parked, IReadOnlyDictionary<string, PoolRunEventRecord> merged,
        IReadOnlyDictionary<string, DateTimeOffset>? released = null, IReadOnlySet<string>? groups = null)
    {
        _parked = parked;
        _merged = merged;
        _released = released ?? new Dictionary<string, DateTimeOffset>();
        _groups = groups ?? new HashSet<string>();
    }

    public static PipelineFacts Read(ProjectScope scope)
    {
        var parked = new PoolStateStore(scope.Workspace, scope.Project.Key).Parked()
            .ToDictionary(p => p.WorkItemId, p => p.Reason, StringComparer.Ordinal);
        var merged = new PoolRunEventStore(scope.Workspace, scope.Project.Key).OfKind(PoolRunEvent.TaskMerged)
            .Where(e => e.TaskId is not null)
            .GroupBy(e => e.TaskId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        // The "released" event of a task closed with its merged pull request (task close, close-merged, the released check).
        var released = TaskEventLog.For(scope.Workspace, scope.Project.Key).Since(DateTimeOffset.MinValue)
            .Where(e => e.Event == TaskEventNames.Released && e.TaskNumber is not null)
            .GroupBy(e => e.TaskNumber!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Max(e => e.At), StringComparer.Ordinal);
        var groups = (scope.LocalTasks ?? new LocalTaskService(scope.Workspace, scope.Project.Key)).List(includeClosed: true)
            .Where(t => t.ParentNumber is not null)
            .Select(t => t.ParentNumber!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .ToHashSet(StringComparer.Ordinal);
        return new PipelineFacts(parked, merged, released, groups);
    }

    public string? ParkReasonOf(string id) => _parked.TryGetValue(id, out var reason) ? reason : null;

    /// <summary>True when the task has child tasks: a group.</summary>
    public bool IsGroup(string id) => _groups.Contains(id);

    /// <summary>
    /// True when the task has a <c>released</c> event (its merged pull request was recorded when it was closed). A run that
    /// started after the event went round again: no merge then, the same rule as <see cref="MergedIntoOf"/>.
    /// </summary>
    public bool ReleasedOf(WorkItemListEntry item) =>
        _released.TryGetValue(item.Id, out var at) && !(item.LastRun is { } run && run.StartedAt > at);

    /// <summary>
    /// "Merged into pool as abc" for a task the pool merged, an empty "Merged" for an older event with no text, or null.
    /// A run that started after the merge was recorded (the task went round again) is newer than the merge: no merge then.
    /// </summary>
    public string? MergedIntoOf(WorkItemListEntry item)
    {
        if (!_merged.TryGetValue(item.Id, out var merged) || (item.LastRun is { } run && run.StartedAt > merged.At))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(merged.Detail) ? "Merged" : merged.Detail;
    }
}
