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
        // Starts a re-check of the parked tasks (rules in PoolParkedRecheck) when Autopilot mode may put tasks back.
        // Only one runs at a time; a call while one runs makes it look once more when it is done.

        void Recheck()
        {
            var config = _options.Config();
            if (recheck is null || !unattended || !config.Master.Enabled || _options.Master is null || stopped is not null)
            {
                return;
            }

            lock (putBack)
            {
                if (!recheckTask.IsCompleted)
                {
                    recheckAgain = true;
                    return;
                }

                recheckTask = Task.Run(() => RecheckAsync(aheadCts.Token), CancellationToken.None);
            }
        }

        async Task RecheckAsync(CancellationToken token)
        {
            while (true)
            {
                try
                {
                    // Each put-back is handed over at once, before its task is in the queue again.
                    await recheck!.RunAsync(MergedSince, (w, k) => Reserve(w, k, pause: false),
                        decisionLimit, token,
                        decision =>
                        {
                            lock (decisions) { decisions.Add(decision); }
                            putBack.Enqueue((decision.WorkItemId, Interlocked.Increment(ref seq)));
                        }).ConfigureAwait(false);

                    // Autopilot mode: the master also decides the process-improvement questions of the Inbox (ADR 0059).
                    if (_options.Master is { } inboxMaster && state is not null && _options.Tasks is { } inboxTasks)
                    {
                        var made = await new ProcessImprovementReview(state, pool, inboxTasks, _options.Config, clock, inboxMaster)
                            .RunAsync((w, k) => Reserve(w, k, pause: false), decisionLimit, token).ConfigureAwait(false);
                        lock (decisions) { decisions.AddRange(made); }
                        var checks = await new WeeklyCheckReview(state, pool, inboxTasks, _options.Config, clock, inboxMaster)
                            .RunAsync((w, k) => Reserve(w, k, pause: false), decisionLimit, token).ConfigureAwait(false);
                        lock (decisions) { decisions.AddRange(checks); }
                    }
                }
                catch (Exception)
                {
                    // A failing re-check never stops the pool: the tasks stay parked for a person.
                }

                lock (putBack)
                {
                    if (!recheckAgain || token.IsCancellationRequested)
                    {
                        return;
                    }

                    recheckAgain = false;
                }
            }
        }

        // The reason a rejected task is left for a person: the text of its REJECTED.md before the first section ("## ..."),
        // else the result's message. The run folder is the result's location.
        static string RejectedReason(ImplementResult result)
        {
            try
            {
                var path = result.Location is { Length: > 0 } folder ? Path.Combine(folder, "REJECTED.md") : null;
                if (path is not null && File.Exists(path))
                {
                    var lines = File.ReadAllLines(path).Skip(1).TakeWhile(l => !l.StartsWith("## ", StringComparison.Ordinal));
                    var text = string.Join('\n', lines).Trim();
                    if (text.Length > 0)
                    {
                        return text.Length <= 1500 ? text : text[..1500].TrimEnd() + "…";
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // The message below says enough.
            }

            return result.Message;
        }

        bool MergedSince(string id, DateTimeOffset since) =>
            (mergedAt.TryGetValue(id, out var at) && at > since)
            || (_options.Events?.MergesAndParks().Any(e => e.Event == PoolRunEvent.TaskMerged && e.TaskId == id && e.At > since) ?? false);

        private async Task HandleOutcomeAsync(string doneId, DateTimeOffset doneStarted, Processed outcome)
        {
            state?.StartTaskIdle(doneId, IdleKind(outcome), clock.GetUtcNow());
            finished.Add(doneId);
            switch (outcome.Bucket)
            {
                case BucketStopped:
                    var firstStop = stopped is null;
                    stopped ??= outcome.StopBecause;
                    if (firstStop && unattended && (outcome.Paused || (state?.CurrentPause() is { } stopPause && !PoolStateStore.IsPersonPause(stopPause))))
                    {
                        pauseResumable = true;
                    }

                    if (pauseResumable)
                    {
                        stoppedIds.Add(doneId);
                    }

                    if (unattended && Evals.InfrastructureErrors.EndsByItself(outcome.Message))
                    {
                        stoppedByPause = true;
                        stoppedByUsageLimit = true;
                    }

                    notReached.Add($"{doneId}: stopped here. {outcome.Message ?? outcome.StopBecause}");
                    failedIds.Add(doneId);
                    break;
                case BucketSkipped:
                    notReached.Add($"{doneId}: {outcome.Message}");
                    break;
                case BucketHeld:
                    // The task stays in the pool and waits for the master's decision window; nothing is parked
                    // and its dependents keep waiting for it. It starts again in this run once the window frees a place.
                    // Its next start is the same task again, so it is not counted twice against --limit.
                    handled.Remove(doneId);
                    finished.Remove(doneId);
                    tried--;
                    decisionHeld.Add(doneId);
                    lastWait.Remove(doneId);
                    SetWait(doneId, outcome.Message ?? decisionLimit.WaitText());
                    break;
                case BucketReport:
                    // The report is written and the task stays open for a person; the pool is done with it.
                    pool.Remove(doneId);
                    handledGone.Add(doneId);
                    break;
                default:
                    runs.Record(outcome.Result!, doneStarted, null, _options.ResolveModels?.Invoke(doneId));
                    pool.Remove(doneId);
                    handledGone.Add(doneId);
                    switch (outcome.Bucket)
                    {
                        case BucketDone:
                            done.Add(outcome.Result!);
                            mergedAt[doneId] = clock.GetUtcNow();
                            if (outcome.Unmerged)
                            {
                                unmergedBranches[doneId] = outcome.Result!.BranchName!;
                            }
                            else
                            {
                                unmergedBranches.Remove(doneId);
                            }

                            // Merged or published, the task is not parked any more: an old parked entry left here would hide
                            // the published branch from the next run.
                            // An entry written during the run (a person's undo of the master's answer) is newer and stays.
                            if (state is not null && state.Parked().FirstOrDefault(p => p.WorkItemId == doneId) is { } oldEntry && oldEntry.ParkedAt < doneStarted)
                            {
                                state.RemoveParked(doneId);
                            }

                            parkedBehind.Remove(doneId);

                            // The event says where the merge went ("Merged into <branch> as <sha>"): the Tasks page shows the task as Merged from it.
                            Record(PoolRunEvent.TaskMerged, doneId, outcome.Message);
                            await ReleaseCheckAsync().ConfigureAwait(false);
                            Recheck();
                            break;
                        case BucketNeedsHuman:
                            needsHuman.Add(outcome.Result!);
                            failedIds.Add(doneId);
                            forPerson.Add(doneId);
                            break;
                        case BucketParked:
                            parked.Add(new ParkedTask(doneId, null, outcome.Message ?? outcome.Result!.Message, clock.GetUtcNow()));
                            Record(PoolRunEvent.TaskParked, doneId, outcome.Message ?? outcome.Result!.Message);
                            failedIds.Add(doneId);
                            if (state is null)
                            {
                                // Without a store nothing puts the task back: its dependents are parked behind it.
                                forPerson.Add(doneId);
                            }

                            // Autopilot mode looks at a new park at once: used-up retries and "already done" need no merge.
                            Recheck();
                            break;
                        default:
                            rejected.Add(outcome.Result!);
                            // A row in the store is what the Inbox and `pool parked` list; before, a rejected task showed nowhere.
                            state?.Park(doneId, null, RejectedReason(outcome.Result!), clock.GetUtcNow(), ParkCode.Rejected);
                            failedIds.Add(doneId);
                            forPerson.Add(doneId);
                            break;
                    }

                    Notify(doneId, outcome.Bucket switch
                    {
                        // Merged, but the gate left notes (warnings or a high-risk finding) a person should look at.
                        BucketDone when outcome.Result?.Decision is { } d && (d.HighRisk || d.Warnings.Count > 0) => WebhookEvents.DoneNeedsCheck,
                        BucketDone => WebhookEvents.Done,
                        BucketNeedsHuman or BucketParked => WebhookEvents.NeedsHuman,
                        _ => WebhookEvents.Failed,
                    }, outcome.Result?.Location);

                    switch (outcome.Bucket)
                    {
                        case BucketDone:
                            if (!string.IsNullOrWhiteSpace(outcome.Result?.Location))
                            {
                                SyncTask(doneId, Autopilot.Core.Config.SyncEvents.PullRequest, "pull-request", outcome.Result?.BranchName, outcome.Result?.Location);
                            }

                            SyncTask(doneId, Autopilot.Core.Config.SyncEvents.Merged, "merged", outcome.Result?.BranchName, outcome.Result?.Location, outcome.Message);
                            SyncTask(doneId, Autopilot.Core.Config.SyncEvents.Done, "done", outcome.Result?.BranchName, outcome.Result?.Location);
                            break;
                        case BucketNeedsHuman:
                        case BucketParked:
                            SyncTask(doneId, Autopilot.Core.Config.SyncEvents.NeedsHuman, "needs-human", outcome.Result?.BranchName, outcome.Result?.Location,
                                outcome.Message ?? outcome.Result?.Message);
                            break;
                        default:
                            SyncTask(doneId, Autopilot.Core.Config.SyncEvents.Failed, "failed", outcome.Result?.BranchName, outcome.Result?.Location,
                                outcome.Message ?? outcome.Result?.Message);
                            break;
                    }

                    break;
            }
        }
    }
}
