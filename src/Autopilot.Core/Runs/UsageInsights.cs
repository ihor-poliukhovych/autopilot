namespace Autopilot.Core.Runs;

/// <summary>One line of the Insights panel: agent calls and what they used. Cost is approximate and sums only the calls that reported one.</summary>
public sealed record UsageLine(string Key, int Calls, long Tokens, decimal CostUsd, int CallsWithoutCost, DateTimeOffset? Last);

/// <summary>Usage of a project: totals plus the same sums per task, per model, per role and per pool run.</summary>
public sealed record UsageInsights(
    UsageLine Total,
    IReadOnlyList<UsageLine> Tasks,
    IReadOnlyList<UsageLine> Models,
    IReadOnlyList<UsageLine> Roles,
    IReadOnlyList<UsageLine> PoolRuns)
{
    public const string UnknownModel = "unknown";

    /// <summary>The seven speed and quality metrics (task 678), next to the usage data. Empty until a caller sets them.</summary>
    public IReadOnlyList<QualityMetric> Quality { get; init; } = [];

    /// <summary>The funnel by week (task 1069). Null until a caller sets it.</summary>
    public QualityFunnel? Funnel { get; init; }

    /// <summary>
    /// Builds the view from stored steps. Only agent steps count as calls: a harness step (gate, publish, merge) and a
    /// step that did not run use nothing. A running call counts as a call with no cost yet. Lists are newest or biggest first
    /// and cut to <paramref name="limit"/> lines.
    /// </summary>
    public static UsageInsights Build(IEnumerable<AgentRunRecord> runs, int limit = 10)
    {
        ArgumentNullException.ThrowIfNull(runs);
        var calls = runs.Where(r => !AgentRunRoles.IsHarnessStep(r.Role) && !r.Skipped).ToList();
        return new UsageInsights(
            Sum("total", calls),
            Group(calls, r => r.TaskId, limit, byCost: true),
            Group(calls, r => string.IsNullOrWhiteSpace(r.Model) ? UnknownModel : r.Model!, limit, byCost: true),
            Group(calls, r => r.Role, limit, byCost: true),
            Group(calls.Where(r => r.PipelineRunId is not null).ToList(), r => r.PipelineRunId!, limit, byCost: false));
    }

    private static List<UsageLine> Group(List<AgentRunRecord> calls, Func<AgentRunRecord, string> key, int limit, bool byCost)
    {
        var lines = calls.GroupBy(key, StringComparer.Ordinal).Select(g => Sum(g.Key, g)).ToList();
        var ordered = byCost
            ? lines.OrderByDescending(l => l.CostUsd).ThenByDescending(l => l.Calls).ThenBy(l => l.Key, StringComparer.Ordinal)
            : lines.OrderByDescending(l => l.Last).ThenBy(l => l.Key, StringComparer.Ordinal);
        return [.. ordered.Take(limit)];
    }

    private static UsageLine Sum(string key, IEnumerable<AgentRunRecord> runs)
    {
        var count = 0;
        long tokens = 0;
        var cost = 0m;
        var without = 0;
        DateTimeOffset? last = null;
        foreach (var run in runs)
        {
            count++;
            var u = run.Usage;
            tokens += u.InputTokens + u.OutputTokens + u.CacheReadInputTokens + u.CacheCreationInputTokens;
            cost += run.CostUsd ?? 0m;
            without += run.CostUsd is null ? 1 : 0;
            last = last is null || run.StartedAt > last ? run.StartedAt : last;
        }

        return new UsageLine(key, count, tokens, cost, without, last);
    }
}
