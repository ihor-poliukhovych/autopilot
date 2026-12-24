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
    private async Task<Processed> WorkOnceCoreAsync(string id, bool unattended, Func<string?, string, string?> reserve, List<PoolDecision> decisions, List<string> bugs, List<string> cleanedUp, PoolDecisionLimit decisionLimit, Action<PoolRunEvent, string?, string?> record, Func<string, Task> aheadWait, CancellationToken ct)
    {
        IDisposable? taskLock = null;
        try
        {
            if (_options.TaskLock is { } locks)
            {
                try
                {
                    taskLock = locks.Acquire(projectKey, id, "pool run");
                }
                catch (TaskLockHeldException ex)
                {
                    return new Processed(BucketSkipped, null, null, true, ex.Message);
                }
            }

            // A restart continues the stored run of the task that did not end (ADR 0202); otherwise the attempt starts a new one.
            _parkCodes.TryRemove(id, out _);
            var begun = await BeginTaskRunAsync(id, ct).ConfigureAwait(false);
            var config = _options.Config();
            var master = unattended && config.Master.Enabled ? _options.Master : null;
            var c = new TaskRunContext(id, unattended, reserve, decisions, bugs, cleanedUp, decisionLimit, record, aheadWait, config, master, ct)
            {
                State = begun.State ?? RunState.Created,
                Prior = begun.Prior,
            };

            if (await StartAsync(c).ConfigureAwait(false) is { } early)
            {
                return early;
            }

            // The run state says which step is next; a step answers with the state the run goes to, or with the end.
            while (true)
            {
                if (StepFor(RunStateMachine.NextStepFor(c.State)) is not { } step)
                {
                    var none = $"The run is in state {c.State}, which has no step to run.";
                    return Parked(c, new ImplementResult(id, ImplementOutcome.Failed, none), null, none, ParkCode.Interrupted);
                }

                var result = await step.RunAsync(c, ct).ConfigureAwait(false);
                if (result.End is { } end)
                {
                    return end;
                }

                c.State = result.Next!.Value;
            }
        }
        catch (Autopilot.Core.Git.BranchKeepException ex) when (!TransientLocks.Is(ex) && !HostFailures.Is(ex))
        {
            // Saving the earlier attempt's branch failed: a problem of the repository, not of the task. The re-check puts it back.
            // A held git lock is not parked: it goes to WorkAsync, which tries the task again after a pause (ADR 0037).
            var reason = $"Infrastructure problem: {ex.Message}";
            return Parked(id, new ImplementResult(id, ImplementOutcome.Failed, reason), null, reason, ParkCode.TransientLock);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or SignInRetryException) && !TransientLocks.Is(ex) && !HostFailures.Is(ex))
        {
            // Any other error of one task never ends the pool: the task is parked as interrupted and the pool goes on with
            // the next one. A held file or git lock goes to WorkAsync, which tries the task again after a pause.
            var reason = ex is IOException
                ? $"Interrupted: a file or folder of the task is in use by another process ({ex.Message}). It can be tried again."
                : $"Interrupted by an unexpected error ({ex.GetType().Name}): {ex.Message}";
            // The kind is decided here, once, from what the message says (as the re-check read it before codes): a worktree
            // setup error or a held lock may be tried again, a message that says the task waits is not-ready, anything else waits.
            return Parked(id, new ImplementResult(id, ImplementOutcome.Failed, reason), null, reason, ParkCodes.ForText(reason, ParkCode.Interrupted));
        }
        finally
        {
            taskLock?.Dispose();
        }
    }

    // What comes before the first step: the early exits, what a dead run left behind, the budget end, and where the loop starts.
    // Null when the loop starts; c.State says where.
    private async Task<Processed?> StartAsync(TaskRunContext c)
    {
        // ADR 0202: the stored run says first which checks can apply; the files and branches are the evidence and the payload.
        // A task with no run row (a run from before the model) keeps every check.
        var prior = c.Prior?.State;

        // A run that was stopped after its merge left nothing to do. A run that never reached the merge cannot have merged.
        if (MayHaveMerged(prior) && _options.Tasks is { } earlier && await earlier.FinishedEarlierAsync(c.Id, c.Ct).ConfigureAwait(false) is { } finishedEarlier)
        {
            _options.State?.ClearFailures(c.Id);
            return new Processed(BucketDone, finishedEarlier, null, false);
        }

        // Task 861: the integration branch already holds the task's work (a master decision, a budget end or a person
        // queued it again). An agent would have nothing to do, so none runs: no triage, implementer or gate. The branch
        // content is a fact the run cannot know, so this check reads git whatever the run says.
        if (_options.Tasks is { } merging && await merging.IntegratedAsync(c.Id, c.Ct).ConfigureAwait(false) is { } integrated)
        {
            _options.State?.ClearFailures(c.Id);
            _options.State?.ClearNotes(c.Id);
            await merging.AddHistoryAsync(c.Id, integrated.Message, c.Ct).ConfigureAwait(false);
            return new Processed(BucketDone, integrated, null, false, integrated.Message);
        }

        // A run that is done keeps no checkpoint for a later run to read.
        if (prior == RunState.Done && _options.Tasks is { } finished)
        {
            await finished.DiscardCheckpointAsync(c.Id, c.Ct).ConfigureAwait(false);
        }

        // ADR 0051: a run whose change passed the gate and was published, but whose merge found the integration branch
        // checked out in a person's folder. Only the merge is left: its branch is kept, and no agent and no budget is used.
        // The run says whether such a change can wait: it was waiting to merge, or parked with the merge-waiting code.
        var gatedEarlier = MayWaitToMerge(c.Prior) && _options.Tasks is { } waitingTasks ? await waitingTasks.GatedEarlierAsync(c.Id, c.Ct).ConfigureAwait(false) : null;
        if (gatedEarlier is { } gated)
        {
            // Straight to the merge step: implement, review and gate are not run again and no run is reserved.
            c.Published = gated;
            c.FirstAttempt = false;
            c.State = RunState.WaitingToMerge;
        }

        // ADR 0203, ADR 0243: the run parked for changed assertions and a person approved them. When the branch still holds the
        // approved head and the text is the same, the branch is kept as it is: the run goes to the catch-up merge and the gate
        // without the implementer and the reviewer, and uses no run of the budget. Anything else is implemented again.
        // Task 1199: the same for a run cut off inside the gate (the pool died): only the gate runs again, on the same head.
        if (gatedEarlier is null && _options.Tasks is { } holding
            && await holding.ApprovedAssertionHoldAsync(c.Id, c.Ct).ConfigureAwait(false))
        {
            c.ApprovedHold = true;
        }

        // We hold the task's lock, so no live run owns it: what a dead run left (its branch, its worktree) goes.
        if (gatedEarlier is null && !c.ApprovedHold && _options.Tasks is { } cleaning)
        {
            try
            {
                if (await cleaning.ReleaseLeftoversAsync(c.Id, c.Ct).ConfigureAwait(false) is { } cleaned)
                {
                    lock (c.CleanedUp) { c.CleanedUp.Add($"{c.Id}: {cleaned}"); }
                }
            }
            catch (Autopilot.Core.Git.GitException ex) when (!TransientLocks.Is(ex) && !HostFailures.Is(ex))
            {
                // Saving or keeping what a dead run left failed: the repository, not the task. No retry is used and
                // the re-check puts the task back. A held git lock goes to WorkAsync (ADR 0037).
                var reason = $"Infrastructure problem: {ex.Message}";
                return Parked(c, new ImplementResult(c.Id, ImplementOutcome.Failed, reason), null, reason, ParkCode.TransientLock);
            }
        }

        // Failures already counted for this task, also by an earlier pool run: a restart gives no fresh retries (D-037).
        _options.State?.ClearAgentFailure(c.Id);
        c.Attempts = _options.State?.Failures(c.Id) ?? 0;

        // Task 748: a task whose budget is used up does not run again; the master chooses its final outcome once.
        if (gatedEarlier is null && !c.ApprovedHold && await BudgetEndAsync(c).ConfigureAwait(false) is { } ended)
        {
            return ended;
        }

        // A research task is done by the research agent: no triage, worktree, gate or merge. It ends with a report for a person.
        if (gatedEarlier is null && _options.Research is { } research && await research.IsResearchAsync(c.Id, c.Ct).ConfigureAwait(false))
        {
            c.State = RunState.Researching;
        }
        else if (c.State == RunState.Researching)
        {
            c.State = RunState.Created;
        }

        return null;
    }

    // A run that never reached the merge cannot have merged: only its end states and the merge steps keep the check.
    private static bool MayHaveMerged(RunState? prior) =>
        prior is null or RunState.Approving or RunState.WaitingToMerge or RunState.Merging
            or RunState.Parked or RunState.Stopped or RunState.Done;

    // A task with no run row (from before the model) is asked too: the kept checkpoint and the approval are the evidence.
    private static bool IsAssertionHoldPark(PipelineRun? prior) =>
        prior is null || prior is { State: RunState.Parked, EndedReason: { } reason } && reason == nameof(ParkCode.AssertionChanges);

    // The merge-only pass: a run waiting to merge, a run parked with the merge-waiting code (ADR 0051), or a run that was
    // stopped. A park that has another code, or a run in an earlier step, has no gated change that waits.
    private static bool MayWaitToMerge(PipelineRun? prior) => prior is null || prior.State switch
    {
        RunState.WaitingToMerge or RunState.Merging or RunState.Stopped => true,
        RunState.Parked => prior.EndedReason is not { } reason
            || reason == nameof(ParkCode.MergeWaiting)
            || !Enum.TryParse<ParkCode>(reason, out _),
        _ => false,
    };
}
