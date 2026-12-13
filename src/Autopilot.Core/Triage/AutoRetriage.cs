using Autopilot.Core.Config;
using Autopilot.Core.Jobs;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Prompts;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Triage;

/// <summary>
/// Decides whether a new triage prompt version needs an automatic re-triage (task 842). The last version a project saw is
/// kept in the workspace settings. Staleness keeps its meaning: a triage is stale only when <see cref="TriagePromptVersion"/>
/// changed; saving settings never starts this.
/// </summary>
public sealed class AutoRetriageTrigger(WorkspaceSettings settings, string projectKey, string? currentVersion = null)
{
    private static readonly Lock Gate = new();

    private string Name => "triage.seenPromptVersion." + projectKey;

    private string Current => currentVersion ?? TriagePromptVersion.Current;

    /// <summary>
    /// True once per new version: the version differs from the one last seen, the setting is on and at least one stale
    /// needs-human item exists. The version counts as seen in every case, so a second look (the pool after the site) says false.
    /// </summary>
    public async Task<bool> TakeAsync(TriageConfig config, Func<CancellationToken, Task<IReadOnlyList<WorkItemListEntry>>> list, CancellationToken ct)
    {
        lock (Gate)
        {
            if (string.Equals(settings.Get(Name), Current, StringComparison.Ordinal))
            {
                return false;
            }

            settings.Set(Name, Current);
        }

        if (!config.AutoRetriageOnRulesChange || config.AutoRetriageMax <= 0)
        {
            return false;
        }

        return StaleTriageRetrier.StaleQuestionIds(await list(ct).ConfigureAwait(false)).Count > 0;
    }
}

/// <summary>What one automatic re-triage did. <see cref="Left"/> items stay stale with the manual Re-triage action.</summary>
public sealed record StaleRetriageResult(int Retriaged, int Failed, int Left, string? StoppedBecause);

/// <summary>Re-triages stale needs-human items one at a time, within a cap and the daily agent-run budget.</summary>
public static class StaleTriageRetrier
{
    /// <summary>The open items whose stored triage is needs-human and stale because the triage rules changed.</summary>
    public static IReadOnlyList<string> StaleQuestionIds(IEnumerable<WorkItemListEntry> entries) =>
        [.. entries.Where(e => e.Triage is { Label: "needs-human", RulesChanged: true }).Select(e => e.Id)];

    /// <summary>
    /// Calls <paramref name="triageOne"/> for the first <paramref name="max"/> ids, one after the other. Each call takes one
    /// agent run from <paramref name="budget"/> first; when the budget says no, no further call is made.
    /// </summary>
    public static async Task<StaleRetriageResult> RunAsync(IReadOnlyList<string> ids, int max, IAgentRunBudget budget, Func<string, CancellationToken, Task<bool>> triageOne, CancellationToken ct)
    {
        var done = 0;
        var failed = 0;
        string? stopped = null;
        foreach (var id in ids.Take(Math.Max(0, max)))
        {
            ct.ThrowIfCancellationRequested();
            if (!budget.TryConsume())
            {
                stopped = "The budget of agent runs in 24 hours is used up.";
                break;
            }

            if (await triageOne(id, ct).ConfigureAwait(false))
            {
                done++;
            }
            else
            {
                failed++;
            }
        }

        return new StaleRetriageResult(done, failed, ids.Count - done - failed, stopped);
    }

    /// <summary>
    /// Like <see cref="RunAsync(IReadOnlyList{string}, int, IAgentRunBudget, Func{string, CancellationToken, Task{bool}}, CancellationToken)"/>,
    /// but an item whose triage stops at the usage limit is parked (<see cref="UsageLimitParking"/>) and triaged again after
    /// the reset instead of counting as failed. <paramref name="triageErrors"/> returns the errors of one triage, empty when it worked.
    /// </summary>
    public static Task<StaleRetriageResult> RunAsync(
        IReadOnlyList<string> ids,
        int max,
        IAgentRunBudget budget,
        Func<string, CancellationToken, Task<IReadOnlyList<string>>> triageErrors,
        Action<string, string> parked,
        Func<TimeSpan, Task> delay,
        TimeProvider clock,
        TimeZoneInfo zone,
        CancellationToken ct) =>
        RunAsync(ids, max, budget, async (id, token) =>
            (await UsageLimitParking.RunAsync(() => triageErrors(id, token), text => parked(id, text), delay, clock, zone).ConfigureAwait(false)).Count == 0, ct);
}
