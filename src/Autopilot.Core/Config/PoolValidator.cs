namespace Autopilot.Core.Config;

/// <summary>Checks of the <c>pool</c> setting and the <c>triage.autoRetriageMax</c> limit that sits beside it.</summary>
internal static class PoolValidator
{
    public static void Check(AutopilotConfig config, List<string> problems)
    {
        if (config.Pool is not { } pool)
        {
            problems.Add("pool is missing. Remove the \"pool\" key to use the defaults.");
            return;
        }

        Limits(config, pool, problems);
        TriageAndResources(pool, problems);
        Master(pool, problems);
        OnFailure(pool.OnFailure, problems);

        if (pool.Retry is null)
        {
            problems.Add("pool.retry is missing. Remove it to use the defaults.");
        }

        foreach (var category in pool.AlwaysAsk ?? [])
        {
            if (!PoolCategories.All.Contains(category, StringComparer.Ordinal))
            {
                problems.Add($"pool.alwaysAsk entry \"{category}\" is unknown. Use any of: {string.Join(", ", PoolCategories.All)}.");
            }
        }

        Budget(pool.Budget, problems);
        Integration(config, pool.Integration, problems);
    }

    private static void Limits(AutopilotConfig config, PoolConfig pool, List<string> problems)
    {
        if (pool.Concurrency is < 1 or > PoolConfig.MaxConcurrency)
        {
            problems.Add($"pool.concurrency is {pool.Concurrency}. Use a number from 1 to {PoolConfig.MaxConcurrency}.");
        }

        if (pool.SelfCheckMinutes < PoolConfig.MinSelfCheckMinutes)
        {
            problems.Add($"pool.selfCheckMinutes is {pool.SelfCheckMinutes}. Use a number of {PoolConfig.MinSelfCheckMinutes} or more.");
        }

        if (config.Triage is { AutoRetriageMax: < 0 } triage)
        {
            problems.Add($"triage.autoRetriageMax is {triage.AutoRetriageMax}. Use 0 (none) or a positive number.");
        }

        if (pool.MaxWaitingForYou < 0)
        {
            problems.Add($"pool.maxWaitingForYou is {pool.MaxWaitingForYou}. Use 0 (off) or a positive number.");
        }

        if (pool.MaxTasksInFlight < 0)
        {
            problems.Add($"pool.maxTasksInFlight is {pool.MaxTasksInFlight}. Use 0 (off) or a positive number.");
        }

        if (pool.TaskSignalNoCommitHours < PoolConfig.MinTaskSignalNoCommitHours)
        {
            problems.Add($"pool.taskSignalNoCommitHours is {pool.TaskSignalNoCommitHours}. Use a number of {PoolConfig.MinTaskSignalNoCommitHours} or more.");
        }

        if (!PoolOverlapModes.All.Contains(pool.Overlap ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            problems.Add($"pool.overlap is \"{pool.Overlap}\". Use one of: {string.Join(", ", PoolOverlapModes.All)}.");
        }
    }

    private static void TriageAndResources(PoolConfig pool, List<string> problems)
    {
        if (pool.SerialPaths is null)
        {
            problems.Add("pool.serialPaths is missing. Remove it to use the defaults.");
        }

        if (pool.Triage is null)
        {
            problems.Add("pool.triage is missing. Remove it to use the defaults.");
        }
        else if (pool.Triage.Concurrency < 1)
        {
            problems.Add($"pool.triage.concurrency is {pool.Triage.Concurrency}. Use a number of 1 or more.");
        }

        if (pool.Resources is null)
        {
            problems.Add("pool.resources is missing. Remove it to use the defaults.");
            return;
        }

        if (pool.Resources.MaxCpuPercent is < 1 or > 100)
        {
            problems.Add($"pool.resources.maxCpuPercent is {pool.Resources.MaxCpuPercent}. Use a number from 1 to 100.");
        }

        if (pool.Resources.MaxMemoryPercent is < 1 or > 100)
        {
            problems.Add($"pool.resources.maxMemoryPercent is {pool.Resources.MaxMemoryPercent}. Use a number from 1 to 100.");
        }
    }

    private static void Master(PoolConfig pool, List<string> problems)
    {
        if (pool.Master is null)
        {
            problems.Add("pool.master is missing. Remove it to use the defaults.");
        }
        else
        {
            if (pool.Master.MaxDecisions < 0)
            {
                problems.Add("pool.master.maxDecisions cannot be negative.");
            }

            if (pool.Master.MaxDecisionsPerRun < 0)
            {
                problems.Add("pool.master.maxDecisionsPerRun cannot be negative. It is the old name of maxDecisions: remove it and set maxDecisions.");
            }

            if (pool.Master.DecisionWindowHours is < 1 or > 168)
            {
                problems.Add($"pool.master.decisionWindowHours is {pool.Master.DecisionWindowHours}. Use a number of hours from 1 to 168.");
            }
        }

        foreach (var category in pool.Master?.StayHuman ?? [])
        {
            if (!PoolCategories.All.Contains(category, StringComparer.Ordinal))
            {
                problems.Add($"pool.master.stayHuman entry \"{category}\" is unknown. Use any of: {string.Join(", ", PoolCategories.All)}.");
            }
        }
    }

    private static void OnFailure(PoolFailureConfig? onFailure, List<string> problems)
    {
        if (onFailure is null)
        {
            problems.Add("pool.onFailure is missing. Remove it to use the defaults.");
            return;
        }

        if (onFailure.Retries is < 0 or > 3)
        {
            problems.Add("pool.onFailure.retries must be from 0 to 3.");
        }

        if (!string.Equals(onFailure.Then, PoolFailureActions.Park, StringComparison.Ordinal))
        {
            problems.Add($"pool.onFailure.then is \"{onFailure.Then}\". The only value is \"{PoolFailureActions.Park}\".");
        }

        foreach (var (key, row) in onFailure.Steps ?? new Dictionary<string, StepRetryPolicy>())
        {
            FailureStep(key, row, problems);
        }

        if (onFailure.PauseMinutes < 1)
        {
            problems.Add("pool.onFailure.pauseMinutes must be at least 1.");
        }

        if (onFailure.MaxHelperPauses is < 0 or > PoolFailureConfig.MaxHelperPausesLimit)
        {
            problems.Add($"pool.onFailure.maxHelperPauses must be from 0 to {PoolFailureConfig.MaxHelperPausesLimit}.");
        }
    }

    private static void FailureStep(string key, StepRetryPolicy? row, List<string> problems)
    {
        if (!Enum.GetValues<StepFailureKind>().Any(k => string.Equals(PoolFailureConfig.KeyOf(k), key, StringComparison.Ordinal)))
        {
            problems.Add($"pool.onFailure.steps has an unknown kind \"{key}\". Use any of: {string.Join(", ", Enum.GetValues<StepFailureKind>().Select(PoolFailureConfig.KeyOf))}.");
        }
        else if (row is null)
        {
            problems.Add($"pool.onFailure.steps.{key} is empty. Remove it to use the defaults.");
        }
        else
        {
            if (row.Retries is < 0 or > PoolFailureConfig.MaxRetries)
            {
                problems.Add($"pool.onFailure.steps.{key}.retries must be from 0 to {PoolFailureConfig.MaxRetries}.");
            }

            if (row.WaitMinutes is < 1)
            {
                problems.Add($"pool.onFailure.steps.{key}.waitMinutes must be at least 1.");
            }
        }
    }

    private static void Budget(PoolBudgetConfig? budget, List<string> problems)
    {
        if (budget is null)
        {
            problems.Add("pool.budget is missing. Remove it to use the defaults.");
            return;
        }

        if (budget.MaxAgentRuns is <= 0)
        {
            problems.Add("pool.budget.maxAgentRuns must be greater than 0, or left out for no limit.");
        }

        if (budget.StopAtUsagePercent is < 1 or > 100)
        {
            problems.Add("pool.budget.stopAtUsagePercent must be from 1 to 100.");
        }

        if (budget.TaskRuns is <= 0)
        {
            problems.Add("pool.budget.taskRuns must be greater than 0, or null for no run limit per task.");
        }

        if (budget.TaskHours is <= 0)
        {
            problems.Add("pool.budget.taskHours must be greater than 0, or null for no time limit per task.");
        }
    }

    private static void Integration(AutopilotConfig config, IntegrationConfig? integration, List<string> problems)
    {
        if (integration is null)
        {
            problems.Add("pool.integration is missing. Remove it to use the defaults.");
            return;
        }

        if (!IntegrationVerifyModes.All.Contains(integration.Verify ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            problems.Add($"pool.integration.verify is \"{integration.Verify}\". Use one of: {string.Join(", ", IntegrationVerifyModes.All)}.");
        }

        if (!string.Equals(integration.FinalPr, "draft", StringComparison.Ordinal))
        {
            problems.Add($"pool.integration.finalPr is \"{integration.FinalPr}\". The only value is \"draft\": a person marks the final PR ready and merges it.");
        }

        if (!string.IsNullOrWhiteSpace(integration.Branch))
        {
            var branch = integration.Branch.Trim();
            var baseBranch = integration.BaseBranch ?? config.BaseBranch;
            if (!branch.StartsWith(IntegrationConfig.BranchPrefix, StringComparison.Ordinal) || branch.Length == IntegrationConfig.BranchPrefix.Length
                || branch.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || branch.Contains("..", StringComparison.Ordinal))
            {
                problems.Add($"pool.integration.branch \"{integration.Branch}\" must look like \"integration/<name>\", with no spaces.");
            }
            else if (string.Equals(branch, baseBranch, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add("pool.integration.branch is the same as the base branch. The pool never merges into the base branch.");
            }
        }
    }
}
