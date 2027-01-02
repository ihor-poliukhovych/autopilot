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
    private sealed partial class RunContext
    {
        void ActOnSignals()
        {
            if (signalActor is null || openSignals.IsEmpty || !signalTask.IsCompleted || clock.GetUtcNow().UtcTicks < Interlocked.Read(ref signalsNotBefore))
            {
                return;
            }

            if (!unattended || stopped is not null)
            {
                openSignals.Clear();
                return;
            }

            var count = openSignals.Count;
            signalTask = Task.Run(() => ActOnSignalsAsync(count, aheadCts.Token), CancellationToken.None);
        }

        async Task ActOnSignalsAsync(int count, CancellationToken token)
        {
            for (var i = 0; i < count && openSignals.TryDequeue(out var open); i++)
            {
                try
                {
                    var result = await signalActor!.DecideAsync(open.Signal,
                        task =>
                        {
                            if (!decisionLimit.TryReserve())
                            {
                                return false;
                            }

                            if (Reserve(task, "master", pause: false) is not null)
                            {
                                decisionLimit.Unused();
                                return false;
                            }

                            return true;
                        },
                        (task, decided) =>
                        {
                            if (decided)
                            {
                                decisionLimit.Made(task);
                            }
                            else
                            {
                                decisionLimit.Unused();
                            }
                        },
                        token).ConfigureAwait(false);
                    if (result.Decision is { } decision)
                    {
                        lock (decisions) { decisions.Add(decision); }
                    }

                    if (result.Outcome == SignalOutcomes.Park)
                    {
                        // The park is stored; stopping the run makes the task leave its slot as parked.
                        signalParked[open.Signal.TaskId] = result.Message;
                        if (taskStops.TryGetValue(open.Signal.TaskId, out var stop))
                        {
                            try
                            {
                                await stop.CancelAsync().ConfigureAwait(false);
                            }
                            catch (ObjectDisposedException)
                            {
                                // The task ended at this moment; the loop sorts its outcome out.
                            }
                        }
                    }
                    else if (result.Again && open.Tries + 1 < MaxSignalTries)
                    {
                        // No room for a decision, or no answer: asked again after the shortest self-check interval.
                        openSignals.Enqueue((open.Signal, open.Tries + 1));
                        Interlocked.Exchange(ref signalsNotBefore, (clock.GetUtcNow() + TimeSpan.FromMinutes(PoolConfig.MinSelfCheckMinutes)).UtcTicks);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A failing decision never stops the pool: the signal stays written and shown.
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        // pause: false only says no (the ahead answers): it neither pauses the pool nor records a budget pause.
        string? Reserve(string? workItemId, string kind, bool pause = true)
        {
            lock (budgetLock)
            {
                var config = _options.Config();
                var now = clock.GetUtcNow();

                // ADR 0127: this is the last place before every Claude Code step (triage, implement, retry, research, master).
                // While a usage limit pause holds, no step starts and no run is counted, whichever slot got here first.
                if (state?.CurrentPause() is { AccountEndsByItself: true, RetryAt: { } holdsUntil } limited && holdsUntil > now)
                {
                    return limited.IsPlanEnded ? PlanEnded.PausedText(holdsUntil, clock.LocalTimeZone) : UsageLimit.PausedText(limited.RetryAt, clock.LocalTimeZone);
                }

                if (config.Budget.MaxAgentRuns is { } max)
                {
                    var used = state?.AgentRunsInLastDay(now) ?? agentRuns;
                    if (used >= max)
                    {
                        var reason = $"The budget of {max} agent runs in 24 hours is used up.";
                        return pause ? BudgetStop(reason, state?.BudgetResetsAt(now, max)) : reason;
                    }
                }

                if (_options.UsagePercent?.Invoke() is { } percent && percent >= config.Budget.StopAtUsagePercent)
                {
                    var reason = $"Subscription usage is {percent:0}%, at or above the limit of {config.Budget.StopAtUsagePercent}%.";
                    return pause ? BudgetStop(reason, null) : reason;
                }

                agentRuns++;
                state?.CountAgentRun(workItemId, kind, now);
                return null;
            }
        }

        string? BudgetProblem()
        {
            lock (budgetLock)
            {
                var config = _options.Config();
                var now = clock.GetUtcNow();
                if (config.Budget.MaxAgentRuns is { } max && (state?.AgentRunsInLastDay(now) ?? agentRuns) >= max)
                {
                    return BudgetStop($"The budget of {max} agent runs in 24 hours is used up.", state?.BudgetResetsAt(now, max));
                }

                return _options.UsagePercent?.Invoke() is { } percent && percent >= config.Budget.StopAtUsagePercent
                    ? BudgetStop($"Subscription usage is {percent:0}%, at or above the limit of {config.Budget.StopAtUsagePercent}%.", null)
                    : null;
            }
        }

        // A used-up budget is a pool state, not a task failure: the pool says so (with the time the budget has room
        // again, when known) and stops; the task that was about to run stays queued.
        string BudgetStop(string reason, DateTimeOffset? resetsAt)
        {
            if (unattended)
            {
                var when = resetsAt is { } at ? $", resets at {TimeZoneInfo.ConvertTime(at, clock.LocalTimeZone):yyyy-MM-dd HH:mm}" : string.Empty;
                state?.Pause($"{BudgetPausePrefix}{when}. {reason}", resetsAt, clock.GetUtcNow());
                Record(PoolRunEvent.PauseBudget, null, reason);
            }

            return reason;
        }
    }
}
