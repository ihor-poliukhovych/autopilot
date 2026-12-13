using System.Globalization;
using System.Text;
using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Intake;

/// <summary>What one run of the Azure DevOps intake did. <see cref="Error"/> is set when the import failed; no task changed then.</summary>
public sealed record AdoIntakeReport(
    int Created,
    int Updated,
    int Unchanged,
    IReadOnlyList<string> Triaged,
    int AgentReady,
    int NeedsHuman,
    int TriageFailed,
    int TriageLeft,
    string? StoppedBecause,
    IReadOnlyList<string> AddedToPool,
    IReadOnlyList<string> LeftOutOfPool,
    bool MasterDecided,
    string? Error,
    string AutoQueue = IntakeAutoQueue.Master,
    IReadOnlyList<string>? NotQueued = null)
{
    public const string NothingNew = "Nothing new:";

    public bool Succeeded => Error is null;

    /// <summary>A run with something to tell has a full summary; a run that found nothing new starts with a short one. Neither goes to the Inbox (ADR 0112).</summary>
    public bool HasNews => Succeeded && (Created > 0 || Triaged.Count > 0 || TriageFailed > 0 || TriageLeft > 0 || AddedToPool.Count > 0 || LeftOutOfPool.Count > 0);

    /// <summary>The first line is the summary of the run row; the rest is the detail.</summary>
    public string Text
    {
        get
        {
            if (Error is not null)
            {
                return "Could not check: " + Error;
            }

            if (!HasNews)
            {
                return $"{NothingNew} {Created + Updated + Unchanged} work items read, {Unchanged + Updated} already imported.";
            }

            static string Ids(IEnumerable<string> ids) => string.Join(", ", ids.Select(i => "#" + i));
            var text = new StringBuilder();
            text.Append(CultureInfo.InvariantCulture, $"{Created + Updated + Unchanged} work items read, {Created} tasks created, {Triaged.Count} triaged ({AgentReady} agent-ready, {NeedsHuman} needs-human)");
            if (TriageFailed > 0)
            {
                text.Append(CultureInfo.InvariantCulture, $", {TriageFailed} triage failed");
            }

            text.Append(CultureInfo.InvariantCulture, $", {AddedToPool.Count} put into the pool");
            if (AddedToPool.Count > 0)
            {
                text.Append(CultureInfo.InvariantCulture, $" ({Ids(AddedToPool)})");
            }

            text.AppendLine(".");
            if (AddedToPool.Count > 0)
            {
                text.AppendLine(AutoQueue == IntakeAutoQueue.AgentReady
                    ? $"Queued by autoQueue agent-ready: {Ids(AddedToPool)}."
                    : $"Put into the pool by the pool master: {Ids(AddedToPool)}. Undo is in the Inbox decisions.");
            }

            foreach (var line in NotQueued ?? [])
            {
                text.AppendLine("Not queued: " + line);
            }

            if (LeftOutOfPool.Count > 0)
            {
                text.AppendLine(CultureInfo.InvariantCulture, $"Left out of the pool by the pool master: {Ids(LeftOutOfPool)}.");
            }

            if (AutoQueue == IntakeAutoQueue.Off && AgentReady > 0)
            {
                text.AppendLine("autoQueue is off: nothing is queued; the agent-ready tasks wait in the Inbox for a person.");
            }
            else if (AutoQueue == IntakeAutoQueue.Master && !MasterDecided && AgentReady > 0)
            {
                text.AppendLine("Autopilot mode is off or the pool master did not decide: the agent-ready tasks wait in the Inbox for a person.");
            }

            if (TriageLeft > 0)
            {
                text.AppendLine($"{TriageLeft} tasks are left for the next run. {StoppedBecause}".TrimEnd());
            }

            return text.ToString().TrimEnd();
        }
    }
}

/// <summary>
/// The Azure DevOps intake as an automation (ADR 0175), the counterpart of <see cref="GithubIntakeAutomation"/>: import the work
/// items of the project's query through the existing import (<paramref name="import"/>), triage every listed item that is not
/// triaged or whose text changed within the agent-run budget, and in Autopilot mode let the pool master decide pool entry
/// (<c>autoQueue master</c> or the key absent), or put every agent-ready item in the pool through <paramref name="queue"/>
/// (<c>agent-ready</c>). With <c>off</c> nothing is queued. Everything that needs a process or the network is handed in.
/// A failed import is returned as the report's error and nothing else is done.
/// </summary>
public sealed class AdoIntakeAutomation(
    Func<CancellationToken, Task<TrackerImportReport>> import,
    Func<CancellationToken, Task<IReadOnlyList<WorkItemListEntry>>> list,
    Func<string, CancellationToken, Task<bool>> triageOne,
    IAgentRunBudget budget,
    Func<IReadOnlyList<IntakePoolItem>, Func<string?, string, string?>, CancellationToken, Task<IReadOnlyList<PoolDecision>>>? decide,
    Func<string, CancellationToken, Task<string>>? bodyOf = null,
    Func<string, string?>? queue = null,
    AutoQueueConfig? guard = null)
{
    public async Task<AdoIntakeReport> RunAsync(AzureDevOpsIntakeConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        TrackerImportReport imported;
        try
        {
            imported = await import(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new AdoIntakeReport(0, 0, 0, [], 0, 0, 0, 0, null, [], [], false, ex.Message);
        }

        var entries = await list(ct).ConfigureAwait(false);
        var todo = entries.Where(e => e.Triage is null || (e.Triage.Stale && !e.Triage.RulesChanged))
            .OrderBy(e => e.Id.Length).ThenBy(e => e.Id, StringComparer.Ordinal).ToList();
        var triaged = new List<string>();
        var failed = 0;
        string? stopped = null;
        foreach (var entry in todo)
        {
            ct.ThrowIfCancellationRequested();
            if (!budget.TryConsume())
            {
                stopped = "The budget of agent runs in 24 hours is used up.";
                break;
            }

            if (await triageOne(entry.Id, ct).ConfigureAwait(false))
            {
                triaged.Add(entry.Id);
            }
            else
            {
                failed++;
            }
        }

        var after = await list(ct).ConfigureAwait(false);
        var byId = after.ToDictionary(e => e.Id, StringComparer.Ordinal);
        var readyCount = triaged.Count(id => byId.TryGetValue(id, out var e) && e.Triage?.Label == "agent-ready");
        var needsHuman = triaged.Count(id => byId.TryGetValue(id, out var e) && e.Triage?.Label == "needs-human");
        var ready = after.Where(e => !e.InPool && e.Triage is { Label: "agent-ready", Stale: false }).ToList();

        var added = new List<string>();
        var left = new List<string>();
        var notQueued = new List<string>();
        var masterDecided = false;
        var mode = config.EffectiveAutoQueue;
        if (mode == IntakeAutoQueue.Master && decide is not null)
        {
            var candidates = new List<IntakePoolItem>();
            foreach (var e in ready)
            {
                candidates.Add(new IntakePoolItem(e.Id, e.Title, bodyOf is null ? e.Title : await bodyOf(e.Id, ct).ConfigureAwait(false)));
            }

            var decisions = await decide(candidates, (_, _) => budget.TryConsume() ? null : "The budget of agent runs in 24 hours is used up.", ct).ConfigureAwait(false);
            masterDecided = decisions.Count > 0;
            added.AddRange(decisions.Where(d => d.Answer == IntakePoolReview.Options[0]).Select(d => d.WorkItemId));
            left.AddRange(decisions.Where(d => d.Answer != IntakePoolReview.Options[0]).Select(d => d.WorkItemId));
        }
        else if (mode == IntakeAutoQueue.AgentReady && queue is not null)
        {
            if (guard is { Enabled: false })
            {
                if (ready.Count > 0)
                {
                    notQueued.Add($"autoQueue.enabled is false, so agent-ready queues nothing ({string.Join(", ", ready.Select(e => "#" + e.Id))} wait in the Inbox). Switch autoQueue.enabled on to queue them.");
                }

                ready.Clear();
            }

            foreach (var e in ready)
            {
                ct.ThrowIfCancellationRequested();
                if (guard is not null && (!Enum.TryParse<RiskLevel>(e.Triage!.Risk, true, out var risk) || risk > guard.MaxRisk))
                {
                    notQueued.Add($"#{e.Id} has risk {e.Triage.Risk}, above autoQueue.maxRisk {guard.MaxRisk.ToString().ToLowerInvariant()}.");
                }
                else if (queue(e.Id) is { } why)
                {
                    notQueued.Add($"#{e.Id} {why}");
                }
                else
                {
                    added.Add(e.Id);
                }
            }
        }

        if (mode != IntakeAutoQueue.Master)
        {
            foreach (var id in triaged.Where(id => !added.Contains(id, StringComparer.Ordinal)))
            {
                var label = byId.TryGetValue(id, out var e) ? e.Triage?.Label : null;
                if (label == "needs-human")
                {
                    notQueued.Add($"#{id} is needs-human.");
                }
                else if (label == "agent-ready" && mode == IntakeAutoQueue.Off)
                {
                    notQueued.Add($"#{id} is agent-ready but autoQueue is off.");
                }
            }
        }

        return new AdoIntakeReport(imported.Created, imported.Updated, imported.Unchanged, triaged, readyCount, needsHuman, failed,
            todo.Count - triaged.Count - failed, stopped, added, left, masterDecided, null, mode, notQueued);
    }
}
