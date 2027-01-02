using System.Globalization;
using System.Text;
using AnswerVerdict = Autopilot.Core.Pool.MasterAnswering.AnswerVerdict;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Triage;

namespace Autopilot.Core.Pool;

public sealed partial class PoolRunner
{
    private readonly UnknownRunnerErrors _unknownErrors = new();

    private async Task<Processed?> BudgetEndAsync(TaskRunContext c)
    {
        if (!c.Unattended || _options.State is not { } budgetState || _options.Tasks is not { } budgetTasks)
        {
            return null;
        }

        var current = _options.Config();
        var use = TaskBudget.Of(budgetState, current.Budget, c.Id, _options.Clock.GetUtcNow());
        if (!use.UsedUp)
        {
            return null;
        }

        bool MayAskMaster(string task)
        {
            if (!c.DecisionLimit.TryReserve())
            {
                return false;
            }

            if (c.Reserve(task, "master") is not null)
            {
                c.DecisionLimit.Unused();
                return false;
            }

            return true;
        }

        void Asked(string task, bool decided)
        {
            if (decided)
            {
                c.DecisionLimit.Made(task);
            }
            else
            {
                c.DecisionLimit.Unused();
            }
        }

        var end = new TaskBudgetEnd(budgetState, pool, budgetTasks, current.Master.Enabled ? _options.Master : null, _options.Config, _options.Clock);
        var result = await end.DecideAsync(c.Id, use, null, MayAskMaster, Asked, c.Ct).ConfigureAwait(false);
        if (result.Decision is { } decision)
        {
            lock (c.Decisions) { c.Decisions.Add(decision); }
        }

        return result.Outcome switch
        {
            // Rewritten: it is back in the pool with a fresh budget, for the next run.
            BudgetOutcomes.Rewrite => new Processed(BucketSkipped, null, null, true, result.Message),
            // Split or closed: the pool is done with this task.
            BudgetOutcomes.Split or BudgetOutcomes.Close => new Processed(BucketReport, null, null, false, result.Message),
            _ => new Processed(BucketParked, new ImplementResult(c.Id, ImplementOutcome.Failed, result.Message), null, false, result.Message),
        };
    }

    private void Stage(TaskRunContext c, string stage, int? attempt = null)
    {
        if (attempt is { } number)
        {
            _attempts[c.Id] = number;
        }

        ReportStage(c.Id, stage);
    }

    private bool AutopilotMode(PoolConfig config) =>
        PoolSettingsResolver.Resolve(config, _options.State?.Override(), _options.State?.AutopilotMode()).AnswerHumanQuestions?.Value == true;

    private async Task<string> NameBlockedFilesAsync(TaskRunContext c, IPoolTasks tasks, PoolConfig config, string reason)
    {
        if (!AutopilotMode(config))
        {
            return reason;
        }

        ParkEvidence? evidence;
        try
        {
            evidence = await tasks.ParkEvidenceAsync(c.Id, c.Ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return reason;
        }

        if (evidence is not { Blocked.Count: > 0 } || _options.State is not { } store)
        {
            return reason;
        }

        store.SetParkReview(c.Id, store.ParkReview(c.Id) with { Blocked = [.. evidence.Blocked.Select(b => b.ToString())] });
        return ParkTexts.Blocked(evidence.Blocked, reason);
    }

    private Processed Parked(TaskRunContext c, ImplementResult result, string? category, string reason, ParkCode code) =>
        Parked(c.Id, result, category, reason, code);

    private Processed Parked(string id, ImplementResult result, string? category, string reason, ParkCode code)
    {
        _options.State?.Park(id, category, reason, _options.Clock.GetUtcNow(), code);
        _parkCodes[id] = code;
        return new Processed(BucketParked, result, null, false, reason + ((category is not null) ? $" ({category})" : string.Empty));
    }

    private Processed NotReadyPark(TaskRunContext c, string? category, string reason, ParkCode code) =>
        Parked(c, new ImplementResult(c.Id, ImplementOutcome.NotReady, reason), category, reason, code);

    private Processed? InfrastructurePause(TaskRunContext c, string? message, PoolConfig config, AgentFailureKind? kind = null)
    {
        if (InfrastructureErrors.ClassifyKind(kind, message) is not { } reason)
        {
            return null;
        }

        // ADR 0074: with sign-ins, the pool pauses only when every one is out. Another usable one takes the task.
        if (RetryOnAnotherSignIn(c.Id, message, kind))
        {
            throw new SignInRetryException(message ?? reason);
        }

        var resetAt = reason == PlanEnded.Reason ? _options.Clock.GetUtcNow() + PlanEnded.RecheckWait : kind == AgentFailureKind.UsageLimit || UsageLimit.IsUsageLimit(message) ? UsageLimit.ParseResetTime(message, _options.Clock) : null;
        if (InfrastructureErrors.IsAccountProblem(reason) && _options.SignIns is { HasConfigured: true } rotation && rotation.EarliestBack() is { } first)
        {
            // Every sign-in is out and at least one comes back by itself: the pause and the scheduled restart go to the earliest, and the
            // pause gives the reason of that one (a limit that resets, or a plan that is tried again).
            return Pause(c, c.Id, first.PlanEnded ? PlanEnded.Reason : UsageLimit.Reason, config, first.Until);
        }

        return Pause(c, c.Id, reason, config, resetAt);
    }

    private Processed HelperDown(TaskRunContext c, string reason, PoolConfig config)
    {
        var pauses = _options.State?.CountHelperPause(c.Id) ?? 1;
        if (pauses > config.OnFailure.MaxHelperPauses)
        {
            _options.State?.ClearHelperPauses(c.Id);
            var park = $"The pool master gave no answer, also after {pauses - 1} pause(s) in a row for this task: {reason} It can be tried again.";
            return Parked(c, new ImplementResult(c.Id, ImplementOutcome.Failed, park), null, park, ParkCode.HelperFailed);
        }

        var retryAt = _options.Clock.GetUtcNow().AddMinutes(config.OnFailure.PolicyFor(StepFailureKind.HelperFailure).WaitMinutes);
        return Pause(c, c.Id, $"The pool master gave no answer (pause {pauses} of {config.OnFailure.MaxHelperPauses} for task {c.Id}): {reason}", config, retryAt);
    }

    private Processed Pause(TaskRunContext c, string taskId, string reason, PoolConfig config, DateTimeOffset? resetAt = null)
    {
        var now = _options.Clock.GetUtcNow();
        var retryAt = resetAt ?? now.AddMinutes(config.OnFailure.PolicyFor(StepFailures.ForPause(reason)).WaitMinutes);
        var length = PoolPause.Length(retryAt, now, _options.Clock.LocalTimeZone);
        if (c.Unattended)
        {
            _options.State?.Pause(reason, retryAt, now);
            c.Record(reason.StartsWith(BudgetPausePrefix, StringComparison.Ordinal) ? PoolRunEvent.PauseBudget : PoolRunEvent.PauseInfrastructure, null, $"{reason} Paused {length}.");
        }

        var message = c.Unattended ? $"Stopped at {taskId}: {reason} The pool is paused {length}." : $"Stopped at {taskId}: {reason}";
        return new Processed(BucketStopped, null, message, true, reason, Paused: c.Unattended);
    }

    private void CountFailure(TaskRunContext c)
    {
        c.Attempts++;
        _options.State?.SetFailures(c.Id, c.Attempts, _options.Clock.GetUtcNow());
    }

    // A second merge conflict uses a retry, like a failure.
    private bool CountRetry(TaskRunContext c)
    {
        if (c.Attempts >= c.Config.OnFailure.PolicyFor(StepFailureKind.MergeConflict).Retries)
        {
            return false;
        }

        CountFailure(c);
        return true;
    }
}
