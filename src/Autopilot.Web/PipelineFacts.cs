using Autopilot.Core.Pool;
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

    public PipelineFacts(IReadOnlyDictionary<string, string> parked, IReadOnlyDictionary<string, PoolRunEventRecord> merged)
    {
        _parked = parked;
        _merged = merged;
    }

    public static PipelineFacts Read(ProjectScope scope)
    {
        var parked = new PoolStateStore(scope.Workspace, scope.Project.Key).Parked()
            .ToDictionary(p => p.WorkItemId, p => p.Reason, StringComparer.Ordinal);
        var merged = new PoolRunEventStore(scope.Workspace, scope.Project.Key).OfKind(PoolRunEvent.TaskMerged)
            .Where(e => e.TaskId is not null)
            .GroupBy(e => e.TaskId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        return new PipelineFacts(parked, merged);
    }

    public string? ParkReasonOf(string id) => _parked.TryGetValue(id, out var reason) ? reason : null;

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
