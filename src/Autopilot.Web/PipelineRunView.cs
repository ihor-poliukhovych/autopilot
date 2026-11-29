using System.Globalization;
using Autopilot.Core.Runs;

namespace Autopilot.Web;

/// <summary>One stored step in the Cost block. A missing cost reads "n/a".</summary>
public sealed record PipelineCostRow(
    string Name, string StartedAt, decimal? CostUsd, string Amount,
    long InputTokens, long OutputTokens, long CacheReadTokens, long CacheCreationTokens, bool Running);

/// <summary>The Cost block of a task: the total, the token sums and one row per step.</summary>
public sealed record PipelineCost(
    string Total, decimal CostUsd, long InputTokens, long OutputTokens, long CacheTokens, int RunsWithoutCost, string Note,
    IReadOnlyList<PipelineCostRow> Rows);

/// <summary>What the detail panel loads for the selected task: the log by stage, the cost and the live sub-steps.</summary>
public sealed record PipelineRunSteps(IReadOnlyList<PipelineLogGroup> Log, PipelineCost Cost, IReadOnlyList<PipelineStage> Stages, bool Live, IReadOnlyList<TaskQuestion>? Questions = null);

/// <summary>Builds the log by stage and the Cost block from the stored steps of a task's run (D-030, task 366).</summary>
public static class PipelineRunView
{
    public const string CostNote = "API-price equivalent from the agent CLI, not a bill (the project runs on a subscription).";

    /// <summary>The log stage of a role. The master has none of its own: it joins the stage before it.</summary>
    public static string? StageOf(string role) => role switch
    {
        AgentRunRoles.Triage => "Qualify",
        AgentRunRoles.Implementer or AgentRunRoles.Conflicts => "Implement",
        AgentRunRoles.Reviewer => "Review",
        AgentRunRoles.Gate or AgentRunRoles.Publish => "Gate",
        AgentRunRoles.Merge => "Merge",
        _ => null,
    };

    /// <summary>
    /// Steps in time order; consecutive steps of one stage make one group, so a second attempt starts new groups and the
    /// newest stage is last. A step that ended without success is a problem line; a running step has no end yet.
    /// </summary>
    public static IReadOnlyList<PipelineLogGroup> LogOf(IReadOnlyList<AgentRunRecord> runs)
    {
        var groups = new List<(string Stage, List<AgentRunRecord> Runs)>();
        foreach (var run in runs.OrderBy(r => r.StartedAt).ThenBy(r => r.Id))
        {
            var stage = StageOf(run.Role) ?? (groups.Count > 0 ? groups[^1].Stage : "Qualify");
            if (groups.Count == 0 || groups[^1].Stage != stage)
            {
                groups.Add((stage, []));
            }

            groups[^1].Runs.Add(run);
        }

        return groups.Select(g =>
        {
            var to = g.Runs.Any(r => r.Running) ? null : g.Runs.Max(r => r.EndedAt);
            return new PipelineLogGroup(g.Stage, Stamp(g.Runs[0].StartedAt), to is { } end ? Stamp(end) : null, g.Runs.Select(Line).ToList());
        }).ToList();
    }

    public static PipelineCost CostOf(IReadOnlyList<AgentRunRecord> runs)
    {
        var ordered = runs.OrderBy(r => r.StartedAt).ThenBy(r => r.Id).ToList();
        var totals = AgentRunStore.Total(ordered);
        var anyCost = ordered.Any(r => r.CostUsd is not null);
        return new PipelineCost(
            anyCost ? Amount(totals.CostUsd) : "n/a",
            totals.CostUsd,
            totals.Usage.InputTokens,
            totals.Usage.OutputTokens,
            totals.Usage.CacheReadInputTokens + totals.Usage.CacheCreationInputTokens,
            totals.RunsWithoutCost,
            CostNote,
            ordered.Select(r => new PipelineCostRow(r.Name, Stamp(r.StartedAt), r.CostUsd, r.Running ? "running" : Amount(r.CostUsd),
                r.Usage.InputTokens, r.Usage.OutputTokens, r.Usage.CacheReadInputTokens, r.Usage.CacheCreationInputTokens, r.Running)).ToList());
    }

    /// <summary>The log, the cost and the live chips of a task, from the store and the task's pool slot (null when none runs).</summary>
    public static PipelineRunSteps For(AgentRunStore store, string taskId, Autopilot.Core.Pool.PoolSlot? slot = null)
    {
        var runs = store.ForTask(taskId);
        var stages = PipelineLiveSteps.StagesOf(runs, slot);
        return new PipelineRunSteps(LogOf(runs), CostOf(runs), stages, PipelineLiveSteps.IsLive(stages));
    }

    /// <summary>The chips of the stepper; see <see cref="PipelineLiveSteps.StagesOf"/>.</summary>
    public static IReadOnlyList<PipelineStage> StagesOf(IReadOnlyList<AgentRunRecord> runs, Autopilot.Core.Pool.PoolSlot? slot) =>
        PipelineLiveSteps.StagesOf(runs, slot);

    public static string Amount(decimal? cost) => cost is { } c ? "$" + c.ToString("0.0000", CultureInfo.InvariantCulture) : "n/a";

    private static PipelineLogLine Line(AgentRunRecord run)
    {
        var state = run.Running ? "running" : run.Succeeded == true ? "done" : "failed";
        var parts = new List<string>();
        if (run.EndedAt is { } end)
        {
            parts.Add(Duration(end - run.StartedAt));
        }

        if (!AgentRunRoles.IsHarnessStep(run.Role) && !run.Running)
        {
            var tokens = run.Usage.InputTokens + run.Usage.OutputTokens + run.Usage.CacheReadInputTokens + run.Usage.CacheCreationInputTokens;
            parts.Add(tokens.ToString("N0", CultureInfo.InvariantCulture) + " tokens");
            parts.Add(Amount(run.CostUsd));
        }

        if (!string.IsNullOrWhiteSpace(run.Error))
        {
            parts.Add(run.Error!.Length > 300 ? run.Error[..300] + "…" : run.Error);
        }

        return new PipelineLogLine(Stamp(run.StartedAt), run.Name, run.Attempt is { } a ? $"attempt {a}" : null, state,
            parts.Count > 0 ? string.Join(" · ", parts) : null, Problem: state == "failed");
    }

    private static string Duration(TimeSpan span) =>
        span.TotalMinutes >= 1 ? $"{(int)Math.Round(span.TotalMinutes)} min" : $"{Math.Max(0, (int)Math.Round(span.TotalSeconds))} s";

    private static string Stamp(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC";
}
