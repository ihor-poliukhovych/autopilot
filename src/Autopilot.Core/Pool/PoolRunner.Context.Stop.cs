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
        // A pause that stopped new tasks (infrastructure, budget) ends by itself: when its time has passed or a person
        // removed it (Resume now, "pool resume"), the run records Resume and starts new tasks again.
        private void ResumeWhenPauseEnded()
        {
            if (pauseResumable && stopped is not null && !stopNow.IsCancellationRequested && state is not null)
            {
                var pausedNow = state.CurrentPause();
                if (pausedNow is null || (!PoolStateStore.IsPersonPause(pausedNow) && pausedNow.RetryAt is { } due && due <= clock.GetUtcNow()))
                {
                    if (pausedNow is not null)
                    {
                        state.Resume();
                    }

                    Record(PoolRunEvent.Resume);
                    foreach (var again in stoppedIds)
                    {
                        handled.Remove(again);
                        failedIds.Remove(again);
                        finished.Remove(again);
                        notReached.RemoveAll(n => n.StartsWith(again + ": stopped here.", StringComparison.Ordinal));
                    }

                    stoppedIds.Clear();
                    stopped = null;
                    stoppedByPause = false;
                    stoppedByUsageLimit = false;
                    pauseResumable = false;
                }
                else if (PoolStateStore.IsPersonPause(pausedNow))
                {
                    pauseResumable = false;
                }
            }
        }

        // Task 852: a person stopped one slot from the task panel. The park is stored first; stopping the run makes the
        // task leave its slot as parked (interrupted), the way a park after a task signal does. The other slots go on.
        async Task StopByPersonAsync()
        {
            if (state is null)
            {
                return;
            }

            IReadOnlyList<string> asked;
            try
            {
                asked = state.TakeSlotStops();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A failing read never stops the pool: the person can ask again.
                return;
            }

            foreach (var id in asked)
            {
                if (!taskStops.TryGetValue(id, out var stop) || signalParked.ContainsKey(id))
                {
                    continue;
                }

                try
                {
                    state.Park(id, null, PoolStateStore.PersonSlotStopReason, clock.GetUtcNow(), ParkCode.Interrupted);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Without its park stored the task is not stopped: it keeps running and the person can ask again.
                    continue;
                }

                signalParked[id] = PoolStateStore.PersonSlotStopReason;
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

        // Task 1091: a task that a person closed or took out of the pool while it runs is stopped at the next step boundary
        // (its run token is cancelled), so it does not go on to build, review and publish work nobody wants.
        async Task StopGoneRunningAsync()
        {
            if (_options.Tasks is not { } gate || running.Count == 0)
            {
                return;
            }

            var listed = pool.List().Select(e => e.WorkItemId).ToHashSet(StringComparer.Ordinal);
            // The pool master's park after a task signal takes the task out of the pool before the signal loop notes it in
            // signalParked: that task is not "gone", the signal loop stops it and its run ends as parked.
            var signalParkedInState = state?.Parked().Where(p => p.Code == ParkCodes.Name(ParkCode.SignalParked)).Select(p => p.WorkItemId).ToHashSet(StringComparer.Ordinal) ?? [];
            foreach (var id in running.Values.Select(r => r.Id).ToList())
            {
                if (goneStopped.ContainsKey(id) || signalParked.ContainsKey(id) || signalParkedInState.Contains(id) || !taskStops.TryGetValue(id, out var stop))
                {
                    continue;
                }

                string reason;
                try
                {
                    reason = await gate.IsGoneAsync(id, ct).ConfigureAwait(false) ? "closed while running"
                        : !listed.Contains(id) ? "removed from the pool while running" : string.Empty;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A failing read never stops a task: the next turn looks again.
                    continue;
                }

                if (reason.Length == 0)
                {
                    continue;
                }

                goneStopped[id] = reason;
                Record(PoolRunEvent.TaskDropped, id, $"Stopped: the task was {reason}.");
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

        // Task 1160: a running task whose pull request was merged meanwhile is closed and its run is stopped at the next
        // step boundary, the same way as a task closed while running. A failed lookup leaves the task running.
        async Task StopMergedRunningAsync()
        {
            if (_options.RunningMergedCheck is not { } check || running.Count == 0 || clock.GetUtcNow() < nextRunningMergedCheckAt)
            {
                return;
            }

            nextRunningMergedCheckAt = clock.GetUtcNow() + _options.MergedCheckInterval;
            var ids = running.Values.Select(r => r.Id).Where(id => !goneStopped.ContainsKey(id) && !signalParked.ContainsKey(id) && taskStops.ContainsKey(id)).ToList();
            if (ids.Count == 0)
            {
                return;
            }

            IReadOnlyList<string> closed;
            try
            {
                closed = await check(ids, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return;
            }

            foreach (var id in closed)
            {
                if (!taskStops.TryGetValue(id, out var stop))
                {
                    continue;
                }

                goneStopped[id] = "merged while it ran";
                Record(PoolRunEvent.TaskDropped, id, "Stopped: the pull request of the task was merged while it ran.");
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

        // ADR 0261: the leases of the held tasks are renewed on the loop turn; a running task whose claim was lost or withdrawn is
        // stopped at the next step boundary and its branch stays. A source that cannot be reached leaves everything running.
        // ADR 0261: the check runs beside the loop, so a slow source never holds it up, and one at a time. A turn reads the
        // result of a finished check and starts the next one when it is due.
        async Task StopLostClaimsAsync()
        {
            if (_options.SourceClaimCheck is not { } check)
            {
                return;
            }

            if (sourceClaimTick is { IsCompleted: false })
            {
                return;
            }

            if (sourceClaimTick is { } finished)
            {
                sourceClaimTick = null;
                IReadOnlyList<string> lost = [];
                try
                {
                    lost = await finished.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // A failed check stops nothing: each step of a task confirms its own claim.
                }

                foreach (var id in lost)
                {
                    if (!taskStops.TryGetValue(id, out var stop))
                    {
                        continue;
                    }

                    goneStopped[id] = "its claim in the task source ended";
                    Record(PoolRunEvent.TaskDropped, id, "Stopped: the claim on the task in the task source was lost or withdrawn. The branch is left in place.");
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

            if (clock.GetUtcNow() < nextSourceClaimCheckAt)
            {
                return;
            }

            nextSourceClaimCheckAt = clock.GetUtcNow() + _options.SourceClaimInterval;
            sourceClaimTick = Task.Run(() => check(ct), CancellationToken.None);
        }

        void ClearPersonStop(string id)
        {
            try
            {
                state?.ClearSlotStop(id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // An old request that stays is dropped at the next turn, when the task is not running.
            }
        }
    }
}
