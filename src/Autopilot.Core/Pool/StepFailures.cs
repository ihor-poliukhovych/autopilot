using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Pool;

/// <summary>Says which <see cref="StepFailureKind"/> a failed run belongs to, so its retry policy can be looked up.</summary>
public static class StepFailures
{
    private static readonly string[] TestRules = ["tests.build", "tests.pass", Gate.MergeGate.TestsCutOffRule, "greentest.failed", "slice.failed"];

    /// <summary>The kind of a run that did not publish. A timeout is told apart before any other, a goal check before a test.</summary>
    public static StepFailureKind Classify(ImplementResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (UsageLimit.IsUsageLimit(result.Message) || InfrastructureErrors.ClassifyKind(result.Kind, result.Message) == PlanEnded.Reason)
        {
            return StepFailureKind.UsageLimit;
        }

        if (InfrastructureErrors.Classify(result.Message) is not null)
        {
            return StepFailureKind.Network;
        }

        if (AgentTimeout.IsTimeout(result.Message))
        {
            return StepFailureKind.Timeout;
        }

        var rules = result.Decision?.Findings.Select(f => f.RuleId).ToList() ?? [];
        if (rules.Contains("goalcheck.failed", StringComparer.Ordinal))
        {
            return StepFailureKind.GoalCheck;
        }

        return rules.Any(r => TestRules.Contains(r, StringComparer.Ordinal)) ? StepFailureKind.TestFailure : StepFailureKind.AgentFailure;
    }

    /// <summary>The kind of a pool pause: the usage limit, an ended plan and the budget wait for a time, anything else is the network or machine.</summary>
    public static StepFailureKind ForPause(string reason) =>
        InfrastructureErrors.EndsByItself(reason) || reason.StartsWith(PoolRunner.BudgetPausePrefix, StringComparison.Ordinal)
            ? StepFailureKind.UsageLimit
            : StepFailureKind.Network;
}
