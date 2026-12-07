using Autopilot.Core.Runs;

namespace Autopilot.Core.Tests;

/// <summary>The Insights view: agent calls, tokens and approximate cost per task, model, role and pool run (task 217).</summary>
public sealed class UsageInsightsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private static AgentRunRecord Run(string task, string role, string? model, decimal? cost, string? pool = "pool-1", int minute = 0, bool? ok = true, long input = 100) =>
        new(1, task, pool, role, null, null, T0.AddMinutes(minute), ok is null ? null : T0.AddMinutes(minute + 1), ok,
            new TokenUsage(input, 20, 1000, 10), cost, model, null);

    [Fact]
    public void Totals_count_agent_calls_tokens_and_reported_cost()
    {
        var view = UsageInsights.Build([
            Run("1", AgentRunRoles.Implementer, "opus", 0.50m),
            Run("1", AgentRunRoles.Reviewer, "sonnet", 0.25m),
        ]);

        Assert.Equal(2, view.Total.Calls);
        Assert.Equal(2 * (100 + 20 + 1000 + 10), view.Total.Tokens);
        Assert.Equal(0.75m, view.Total.CostUsd);
        Assert.Equal(0, view.Total.CallsWithoutCost);
    }

    [Fact]
    public void Harness_steps_and_skipped_steps_are_not_agent_calls()
    {
        var view = UsageInsights.Build([
            Run("1", AgentRunRoles.Implementer, "opus", 0.5m),
            Run("1", AgentRunRoles.Gate, null, 0m),
            Run("1", AgentRunRoles.Publish, null, 0m),
            Run("1", AgentRunRoles.Merge, null, 0m),
            Run("1", AgentRunRoles.Reviewer, null, null) with { EndedAt = T0.AddMinutes(2), Succeeded = null, Error = "no result" },
        ]);

        Assert.Equal(1, view.Total.Calls);
        Assert.DoesNotContain(view.Roles, r => r.Key is AgentRunRoles.Gate or AgentRunRoles.Publish or AgentRunRoles.Merge);
    }

    [Fact]
    public void A_call_without_a_reported_cost_is_counted_and_marked_not_priced()
    {
        var view = UsageInsights.Build([Run("1", AgentRunRoles.Implementer, "opus", 0.4m), Run("1", AgentRunRoles.Reviewer, "opus", null)]);

        Assert.Equal(2, view.Total.Calls);
        Assert.Equal(0.4m, view.Total.CostUsd);
        Assert.Equal(1, view.Total.CallsWithoutCost);
    }

    [Fact]
    public void Lines_are_grouped_per_task_model_and_role_biggest_cost_first()
    {
        var view = UsageInsights.Build([
            Run("1", AgentRunRoles.Implementer, "opus", 1m),
            Run("2", AgentRunRoles.Implementer, "opus", 3m),
            Run("2", AgentRunRoles.Reviewer, "sonnet", 0.5m),
            Run("3", AgentRunRoles.Triage, null, 0.1m),
        ]);

        Assert.Equal(["2", "1", "3"], view.Tasks.Select(t => t.Key));
        Assert.Equal(2, view.Tasks[0].Calls);
        Assert.Equal(3.5m, view.Tasks[0].CostUsd);
        Assert.Equal(["opus", "sonnet", UsageInsights.UnknownModel], view.Models.Select(m => m.Key));
        Assert.Equal(2, view.Models[0].Calls);
        Assert.Equal([AgentRunRoles.Implementer, AgentRunRoles.Reviewer, AgentRunRoles.Triage], view.Roles.Select(r => r.Key));
    }

    [Fact]
    public void Pool_runs_are_listed_newest_first_and_a_run_outside_a_pool_is_left_out_of_them()
    {
        var view = UsageInsights.Build([
            Run("1", AgentRunRoles.Implementer, "opus", 1m, pool: "old", minute: 0),
            Run("2", AgentRunRoles.Implementer, "opus", 1m, pool: "new", minute: 60),
            Run("3", AgentRunRoles.Implementer, "opus", 1m, pool: null, minute: 120),
        ]);

        Assert.Equal(["new", "old"], view.PoolRuns.Select(p => p.Key));
        Assert.Equal(3, view.Total.Calls);
    }

    [Fact]
    public void A_list_is_cut_to_the_limit_and_an_empty_project_has_zero_totals()
    {
        var many = Enumerable.Range(1, 15).Select(i => Run(i.ToString(System.Globalization.CultureInfo.InvariantCulture), AgentRunRoles.Implementer, "opus", i)).ToList();

        Assert.Equal(10, UsageInsights.Build(many).Tasks.Count);
        Assert.Equal(15, UsageInsights.Build(many).Total.Calls);
        var empty = UsageInsights.Build([]);
        Assert.Equal(0, empty.Total.Calls);
        Assert.Empty(empty.Tasks);
    }
}
