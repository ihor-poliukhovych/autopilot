using Autopilot.Core.Roles;

namespace Autopilot.Core.Knowledge;

/// <summary>A finished task with the time it finished (the merged diff summary and changed paths are part of <see cref="FinishedTask.Summary"/>).</summary>
public sealed record KbFinishedTask(FinishedTask Task, DateTimeOffset FinishedAt);

/// <summary>Where the maintenance run reads finished tasks from.</summary>
public interface IFinishedTaskSource
{
    /// <summary>Tasks that finished strictly after <paramref name="since"/> (all of them when null).</summary>
    Task<IReadOnlyList<KbFinishedTask>> FinishedSinceAsync(DateTimeOffset? since, CancellationToken cancellationToken = default);
}

/// <summary>Remembers up to which finished task the last successful run read.</summary>
public interface IKbLastRunMarker
{
    DateTimeOffset? Get();

    void Set(DateTimeOffset value);
}

/// <summary>Counts agent runs the maintenance run may still use.</summary>
public interface IAgentRunBudget
{
    bool TryConsume();
}

public sealed class InMemoryKbLastRunMarker(DateTimeOffset? initial = null) : IKbLastRunMarker
{
    private DateTimeOffset? _value = initial;

    public DateTimeOffset? Get() => _value;

    public void Set(DateTimeOffset value) => _value = value;
}

/// <summary>A fixed number of agent runs.</summary>
public sealed class CountingAgentRunBudget(int remaining) : IAgentRunBudget
{
    public int Remaining { get; private set; } = Math.Max(0, remaining);

    public bool TryConsume()
    {
        if (Remaining <= 0)
        {
            return false;
        }

        Remaining--;
        return true;
    }
}

public enum KbMaintenanceOutcome
{
    Completed,
    SkippedNothingDone,
    SkippedBudget,
}

public sealed record KbMaintenanceResult(KbMaintenanceOutcome Outcome, int Added, int Dropped, int TasksRead)
{
    public bool Skipped => Outcome != KbMaintenanceOutcome.Completed;

    public string Reason => Outcome switch
    {
        KbMaintenanceOutcome.SkippedNothingDone => "Skipped: nothing was done since the last run.",
        KbMaintenanceOutcome.SkippedBudget => "Skipped: no agent runs left in the budget.",
        _ => "Completed.",
    };
}

/// <summary>Reads tasks finished since the last run, asks the knowledge keeper for proposals and stores them. It never writes KB files.
/// A proposal that cannot apply to the files (<paramref name="cannotApply"/> gives the reason) is stored as "needs a rewrite".</summary>
public sealed class KbMaintenanceRun(
    IFinishedTaskSource tasks,
    IKnowledgeKeeper keeper,
    KbProposalStore store,
    IKbLastRunMarker marker,
    IAgentRunBudget budget,
    Func<IReadOnlyList<KbEntry>>? entries = null,
    Func<KbProposal, string?>? cannotApply = null)
{
    public async Task<KbMaintenanceResult> RunAsync(CancellationToken cancellationToken = default)
    {
        var finished = await tasks.FinishedSinceAsync(marker.Get(), cancellationToken).ConfigureAwait(false);
        if (finished.Count == 0)
        {
            return new KbMaintenanceResult(KbMaintenanceOutcome.SkippedNothingDone, 0, 0, 0);
        }

        if (!budget.TryConsume())
        {
            return new KbMaintenanceResult(KbMaintenanceOutcome.SkippedBudget, 0, 0, finished.Count);
        }

        var proposals = await keeper
            .ProposeAsync(finished.Select(f => f.Task).ToList(), entries?.Invoke() ?? [], cancellationToken)
            .ConfigureAwait(false);

        int added = 0, dropped = 0;
        foreach (var proposal in proposals)
        {
            if (store.Add(proposal, cannotApply?.Invoke(proposal)) is null)
            {
                dropped++;
            }
            else
            {
                added++;
            }
        }

        marker.Set(finished.Max(f => f.FinishedAt));
        return new KbMaintenanceResult(KbMaintenanceOutcome.Completed, added, dropped, finished.Count);
    }
}
