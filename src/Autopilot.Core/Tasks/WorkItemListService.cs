using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;

namespace Autopilot.Core.Tasks;

/// <summary>The stored triage of one item. <see cref="Stale"/> is true when the item's text changed after triage or the triage rules changed (<see cref="RulesChanged"/>).</summary>
public sealed record TriageSummary(string Label, string Risk, string Reason, DateTimeOffset TriagedAt, bool Stale, IReadOnlyList<string>? Options = null, int? Recommended = null, IReadOnlyList<string>? AcceptanceCriteria = null, bool RulesChanged = false, IReadOnlyList<string>? OptionActions = null, IReadOnlyList<string>? OptionProjects = null, string? Kind = null, TriageDetail? DetailedDescription = null, IReadOnlyList<int>? RemoveAcceptanceTests = null, string? Topic = null);

/// <summary>One open work item with everything a person needs to pick it: triage, last run, pool position.</summary>
public sealed record WorkItemListEntry(
    string Id,
    string Title,
    string? Url,
    string? State,
    string? AssignedTo,
    TriageSummary? Triage,
    RunRecord? LastRun,
    bool InPool,
    int? PoolPosition,
    IReadOnlyList<string>? Labels = null,
    string? Release = null);

/// <summary>Lists the open work items of a project (the CLI's <c>list</c> and the web UI both call this).</summary>
public sealed class WorkItemListService(IWorkItemSource source, TriageStore triage, PoolService? pool = null, RunStore? runs = null, Autopilot.Core.Config.ReleaseCatalog? releases = null)
{
    public async Task<IReadOnlyList<WorkItemListEntry>> ListAsync(CancellationToken ct) =>
        await ListAsync(await source.ListOpenAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    /// <summary>The entries of the given items (triage, last run, pool position), for items the caller read itself, such as closed ones.</summary>
    public async Task<IReadOnlyList<WorkItemListEntry>> ListAsync(IReadOnlyList<WorkItem> items, CancellationToken ct)
    {
        var inPool = (pool?.List() ?? []).ToDictionary(e => e.WorkItemId, e => e.Position, StringComparer.Ordinal);
        var lastRuns = runs?.LastRuns() ?? new Dictionary<string, RunRecord>();
        var entries = new List<WorkItemListEntry>();
        foreach (var item in items)
        {
            var summary = await SummarizeAsync(triage, item, ct).ConfigureAwait(false);
            entries.Add(new WorkItemListEntry(
                item.Id, item.Title, item.Url, item.State, item.AssignedTo, summary,
                lastRuns.GetValueOrDefault(item.Id),
                inPool.ContainsKey(item.Id), inPool.TryGetValue(item.Id, out var position) ? position : null,
                item.Labels,
                releases?.ReleaseOf(item.Labels, item.Iteration)));
        }

        return entries;
    }

    /// <summary>The stored triage of one item, or null when it was never triaged.</summary>
    public static async Task<TriageSummary?> SummarizeAsync(TriageStore triage, WorkItem item, CancellationToken ct)
    {
        if (!ProjectPaths.IsValidId(item.Id) || await triage.LoadRecordAsync(item.Id, ct).ConfigureAwait(false) is not { } record)
        {
            return null;
        }

        // Same rule as the pipeline: triage counts only for the text it was made from.
        var rulesChanged = Prompts.TriagePromptVersion.IsStale(record.PromptVersion);
        return new TriageSummary(
            TriageStore.Label(record.Result.Label),
            record.Result.Risk.ToString().ToLowerInvariant(),
            record.Result.Reason,
            record.TriagedAt,
            rulesChanged || !string.Equals(record.TextHash, TriageStore.TextHash(item), StringComparison.Ordinal),
            record.Result.Options,
            record.Result.Recommended,
            record.Result.AcceptanceCriteria,
            rulesChanged,
            record.Result.OptionActions,
            record.Result.OptionProjects,
            record.Result.Kind == TaskKind.Investigate ? "investigate" : null,
            record.Result.DetailedDescription,
            // Proposed numbers count only for the text they were made from (ADR 0257).
            string.Equals(record.TextHash, TriageStore.TextHash(item), StringComparison.Ordinal) ? record.Result.RemoveAcceptanceTests : null,
            record.Result.Topic);
    }
}
