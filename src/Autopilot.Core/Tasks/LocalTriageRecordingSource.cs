namespace Autopilot.Core.Tasks;

/// <summary>
/// A work item source for one run of <c>autopilot triage --record local</c>: reading is left to <paramref name="inner"/>, and
/// recording the triage writes only what stays in Autopilot (the stored triage record and, for a task of the workspace, a history line).
/// No tag, no comment and no <c>triaged</c> event reaches a tracker (ADR 0137 and the <c>recordTriage</c> setting are not changed).
/// </summary>
public sealed class LocalTriageRecordingSource(IWorkItemSource inner) : IWorkItemSource
{
    /// <summary>The wrapped source.</summary>
    public IWorkItemSource Inner => inner;

    public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => inner.ListOpenAsync(ct);

    public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => inner.GetAsync(id, ct);

    public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) =>
        inner is LocalTaskWorkItemSource local ? local.RecordTriageLocalAsync(id, result, ct) : Task.CompletedTask;
}
