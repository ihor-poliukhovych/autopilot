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
    private async Task<StepResult> MergeAsync(TaskRunContext c)
    {
        // Resumed in a merge state with no published change in hand: the build step finds the work again from its checkpoint.
        if (c.Published is not { } result)
        {
            return StepResult.Go(RunState.Building);
        }

        c.Published = null;
        var config = c.Config;
        var master = c.Master;
        _options.State?.ClearNotes(c.Id);
        // All merges share one lock: until it is free the slot shows that it waits, not that it merges.
        Stage(c, PoolStages.MergeWait, c.Attempts + 1);
        AgentRunRecorder.Scope? mergeStep = null;
        IntegrationResult? merged;
        try
        {
            merged = _options.Tasks is { } integrator
                ? await integrator.IntegrateAsync(result, c.Ct, () =>
                {
                    Stage(c, PoolStages.Merging);
                    mergeStep = _options.AgentRuns?.Begin(c.Id, AgentRunRoles.Merge);
                }, () =>
                {
                    // The check of the merge result is a step of its own, so the merge shows as done first (#488).
                    mergeStep?.End(true, null);
                    mergeStep = _options.AgentRuns?.Begin(c.Id, AgentRunRoles.Recheck);
                }).ConfigureAwait(false)
                : null;
        }
        catch (Exception ex) when (ex is IntegrationBranchBusyException or CiNotGreenException or MergeClaimUnconfirmedException)
        {
            // ADR 0051: a person has the integration branch open in a folder of their own. Nothing is wrong with
            // the task: no failure is counted and the run stays "published". The gated head is kept, and the
            // re-check (or a person) puts the task back; that pass only merges.
            mergeStep?.End(false, ex.Message);
            return StepResult.Finish(Parked(c, result, null, $"The gate passed and the change is published; only the merge waits. {ex.Message} No agent runs again and no run of the task's budget is used.", ParkCode.MergeWaiting));
        }
        catch (Exception ex)
        {
            mergeStep?.End(false, ex.Message);
            throw;
        }

        mergeStep?.End(merged is not { Merged: false }, merged is { Merged: false } ? merged.Message : null);
        if (merged?.SwitchNotes is { Count: > 0 } switchNotes)
        {
            // ADR 0284: what a new run prints at its start is written to the events when the running pool switches.
            c.Record(PoolRunEvent.IntegrationSwitch, c.Id, string.Join(" ", switchNotes));
        }

        if (merged is { Merged: false, ConflictFiles: { } conflictFiles } && _options.Tasks is { } requeue
            && (c.ConflictRequeues++ == 0 || CountRetry(c)))
        {
            // The merge conflicts with what other tasks put in the integration branch: the task runs again on top
            // of its kept branch, merged with the new head. The first conflict is free; a second one uses a retry.
            // ADR 0056: a conflict is not a change of the task. Nothing is written into its text, so its hash and
            // its triage stay; the note is the run folder's gated record and this event.
            var files = conflictFiles.Count > 0 ? string.Join(", ", conflictFiles) : "unknown files";
            await requeue.PrepareRetryAsync(c.Id, c.Ct).ConfigureAwait(false);
            c.Record(PoolRunEvent.DeltaAttempt, c.Id, $"The merge conflicted with the integration branch in: {files}. The task text and its triage are unchanged; the next attempt resolves the conflict on top of the earlier work and keeps what other tasks changed.");
            return StepResult.Go(RunState.Building);
        }

        if (merged is not { Merged: false })
        {
            _options.State?.ClearFailures(c.Id);
        }

        return StepResult.Finish(Integrated(result, merged));
    }
}
