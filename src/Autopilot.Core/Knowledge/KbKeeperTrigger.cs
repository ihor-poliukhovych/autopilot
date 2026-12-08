using System.Text.Json;
using Autopilot.Core.Pool;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Knowledge;

/// <summary>What started a keeper run.</summary>
public static class KbKeeperTriggers
{
    public const string AfterPoolRun = "pool-run";
    public const string Daily = "daily";
    public const string Manual = "manual";
}

/// <summary>The outcome of one keeper run with its reason, kept so a person can see why a run did nothing.</summary>
public sealed record KbKeeperRunRecord(DateTimeOffset At, string Trigger, string Outcome, string Reason, int Added, int Dropped, int TasksRead);

public interface IKbKeeperRunLog
{
    void Record(KbKeeperRunRecord record);

    KbKeeperRunRecord? Last();
}

public sealed class InMemoryKbKeeperRunLog : IKbKeeperRunLog
{
    public List<KbKeeperRunRecord> Records { get; } = [];

    public void Record(KbKeeperRunRecord record) => Records.Add(record);

    public KbKeeperRunRecord? Last() => Records.Count == 0 ? null : Records[^1];
}

/// <summary>Keeps the last keeper run in the workspace settings, one value per project.</summary>
public sealed class WorkspaceKbKeeperRunLog(WorkspaceSettings settings, string projectKey) : IKbKeeperRunLog
{
    private string Name => "kb.keeper.lastResult." + projectKey;

    public void Record(KbKeeperRunRecord record) => settings.Set(Name, JsonSerializer.Serialize(record));

    public KbKeeperRunRecord? Last()
    {
        try
        {
            return settings.Get(Name) is { } text ? JsonSerializer.Deserialize<KbKeeperRunRecord>(text) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// The agent runs the keeper may use: the pool's budget of <c>maxAgentRuns</c> in 24 hours. A run it allows is counted
/// in the pool's agent run table, so the pool and the keeper share one budget. Without a limit every run is allowed.
/// </summary>
public sealed class PoolAgentRunBudget(PoolStateStore state, int? maxAgentRuns, TimeProvider clock, string runKind = PoolAgentRunBudget.RunKind) : IAgentRunBudget
{
    public const string RunKind = "keeper";

    public bool TryConsume()
    {
        var now = clock.GetUtcNow();
        if (maxAgentRuns is { } max && state.AgentRunsInLastDay(now) >= max)
        {
            return false;
        }

        state.CountAgentRun(null, runKind, now);
        return true;
    }
}

/// <summary>Starts a <see cref="KbMaintenanceRun"/> for a trigger (after a pool run, daily, by hand) and records the outcome and its reason.</summary>
public sealed class KbKeeperTrigger(KbMaintenanceRun run, IKbKeeperRunLog log, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<KbKeeperRunRecord> RunAsync(string trigger, CancellationToken cancellationToken = default)
    {
        KbKeeperRunRecord record;
        try
        {
            var result = await run.RunAsync(cancellationToken).ConfigureAwait(false);
            record = new KbKeeperRunRecord(_clock.GetUtcNow(), trigger, result.Outcome.ToString(), result.Reason, result.Added, result.Dropped, result.TasksRead);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            record = new KbKeeperRunRecord(_clock.GetUtcNow(), trigger, "Failed", "Failed: " + ex.Message, 0, 0, 0);
        }

        log.Record(record);
        return record;
    }

    /// <summary>The line of the Pool run summary: how many proposals wait for a person.</summary>
    public static string WaitingLine(KbProposalStore store)
    {
        var count = store.List(KbProposalStatus.Pending).Count;
        return count == 0 ? "No knowledge proposals wait." : $"{count} knowledge proposal(s) wait for a person (Knowledge page).";
    }

    public static string Describe(KbKeeperRunRecord record) =>
        record.Outcome is nameof(KbMaintenanceOutcome.Completed)
            ? $"Read {record.TasksRead} merged task(s); stored {record.Added} proposal(s), {record.Dropped} already known. No file was changed."
            : record.Reason;
}
