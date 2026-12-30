using Autopilot.Core.Local;

namespace Autopilot.Core.Evals;

/// <summary>
/// The work items of a run with the one work item of an eval case replaced by the title and body kept in its
/// <c>case.json</c>. The live task (later text, labels or comments that give the answer away, or no file at all) is never read
/// for that id. Triage is never written back for that id.
/// </summary>
public sealed class EvalTaskOverrideSource(IWorkItemSource inner, string workItemId, EvalTaskText text) : IWorkItemSource
{
    public async Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct)
    {
        var items = await inner.ListOpenAsync(ct).ConfigureAwait(false);
        return [.. items.Where(i => !Is(i.Id)), Item()];
    }

    public Task<WorkItem?> GetAsync(string id, CancellationToken ct) =>
        Is(id) ? Task.FromResult<WorkItem?>(Item()) : inner.GetAsync(id, ct);

    public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) =>
        // The case's item is not a tracker item: a write would change the live item of that id. The pipeline stores its own triage
        // record, hashed from the text of the case, before it calls this.
        Is(id) ? Task.CompletedTask : inner.RecordTriageAsync(id, result, ct);

    private bool Is(string id) => string.Equals(id, workItemId, StringComparison.OrdinalIgnoreCase);

    private WorkItem Item() => new(workItemId, text.Title, text.Body, []);
}
