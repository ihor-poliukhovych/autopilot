using Autopilot.Core.Local;

namespace Autopilot.Core.Evals;

/// <summary>
/// The work items of a run with the one work item of an eval case replaced by the title and body kept in its
/// <c>case.json</c>. The live task (later text, labels or comments that give the answer away, or no file at all) is never read
/// for that id. The triage record is stored with the hash of the case.json text, so the implement step finds it current.
/// </summary>
public sealed class EvalTaskOverrideSource(IWorkItemSource inner, string workItemId, EvalTaskText text, TriageStore? triage = null) : IWorkItemSource
{
    public async Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct)
    {
        var items = await inner.ListOpenAsync(ct).ConfigureAwait(false);
        return [.. items.Where(i => !Is(i.Id)), Item()];
    }

    public Task<WorkItem?> GetAsync(string id, CancellationToken ct) =>
        Is(id) ? Task.FromResult<WorkItem?>(Item()) : inner.GetAsync(id, ct);

    public async Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct)
    {
        await inner.RecordTriageAsync(id, result, ct).ConfigureAwait(false);
        if (triage is not null && Is(id))
        {
            // The inner source hashed the live (or base) task text; store the record again for the text of the case.
            await triage.SaveAsync(Item(), result, ct).ConfigureAwait(false);
        }
    }

    private bool Is(string id) => string.Equals(id, workItemId, StringComparison.OrdinalIgnoreCase);

    private WorkItem Item() => new(workItemId, text.Title, text.Body, []);
}
