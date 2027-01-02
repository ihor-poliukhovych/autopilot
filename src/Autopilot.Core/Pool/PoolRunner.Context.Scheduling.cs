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
        private async Task LoopAsync()
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    // A task entering the gate, leaving it or asking for a slot wakes the loop; a change before this line is read below.
                    var gateChanged = _runner.GateSlots.Watch();
                    if (!stopNow.IsCancellationRequested && state?.CurrentPause() is { } hardPause && PoolStateStore.StopsRunningTasks(hardPause))
                    {
                        stopped = PersonPauseNowStop;
                        stoppedByPause = true;
                        await stopNow.CancelAsync().ConfigureAwait(false);
                    }

                    ResumeWhenPauseEnded();

                    // While a pause record exists, every waiting task says so instead of "all N slot(s) are busy".
                    HoldForPause();

                    // A task this run already handled that is back in the queue with a newer time was put back by a person
                    // ("pool unpark", "pool add"): it is taken like a put-back of the master. One still parked stays for a person.
                    var readded = new List<string>();
                    foreach (var entry in pool.List())
                    {
                        if (queuedAt.TryGetValue(entry.WorkItemId, out var seenAt) && entry.AddedAt > seenAt && handled.Contains(entry.WorkItemId))
                        {
                            readded.Add(entry.WorkItemId);
                        }

                        queuedAt[entry.WorkItemId] = entry.AddedAt;
                    }

                    if (readded.Count > 0)
                    {
                        var parkedNow = state?.Parked().Select(p => p.WorkItemId).ToHashSet(StringComparer.Ordinal) ?? [];
                        foreach (var again in readded.Where(r => !parkedNow.Contains(r)))
                        {
                            lastWait.Remove(again);
                            putBack.Enqueue((again, Interlocked.Increment(ref seq)));
                        }
                    }

                    // Tasks the master put back since the last turn may run again in this run. A task that runs, or was
                    // started after its put-back, already counts as put back: its state is left alone.
                    while (putBack.TryDequeue(out var entry))
                    {
                        var back = entry.Id;
                        if (running.Values.Any(r => r.Id == back) || (startedSeq.TryGetValue(back, out var startSeq) && startSeq > entry.Seq))
                        {
                            continue;
                        }

                        handled.Remove(back);
                        failedIds.Remove(back);
                        forPerson.Remove(back);
                        parkedBehind.Remove(back);
                        finished.Remove(back);
                        infos.Remove(back);
                        parked.RemoveAll(p => p.WorkItemId == back);
                        needsHuman.RemoveAll(r => r.WorkItemId == back);
                        lastWait.Remove(back);
                    }

                    // A queued task whose auto-merge pull request was merged is closed and leaves the queue, even when every slot is busy.
                    await MergedTurnCheckAsync().ConfigureAwait(false);

                    // Read the queue again: a task added, unparked or moved by a person takes effect at once, and a task
                    // removed while it waits is never started. Tasks this run already started or parked are not added again.
                    await DropGoneParkedAsync(ct).ConfigureAwait(false);
                    var inPool = (await DropGoneAsync(pool.List().Select(e => e.WorkItemId).ToList(), ct, id => running.Values.Any(r => r.Id == id)).ConfigureAwait(false)).ToList();
                    // A task this run handled and removed from the pool that is in the pool again (unparked, retried from the
                    // site, added again) was put back by a person: it is a new task for this run and gets a slot like any other.
                    var inPoolSet = inPool.ToHashSet(StringComparer.Ordinal);
                    foreach (var h in handled.ToList())
                    {
                        if (running.Values.Any(r => r.Id == h))
                        {
                            continue;
                        }

                        if (!inPoolSet.Contains(h))
                        {
                            handledGone.Add(h);
                        }
                        else if (handledGone.Remove(h))
                        {
                            handled.Remove(h);
                            failedIds.Remove(h);
                            forPerson.Remove(h);
                            parkedBehind.Remove(h);
                            finished.Remove(h);
                            infos.Remove(h);
                            parked.RemoveAll(p => p.WorkItemId == h);
                            needsHuman.RemoveAll(r => r.WorkItemId == h);
                            lastWait.Remove(h);
                        }
                    }

                    var current = inPool.Where(id => !handled.Contains(id) && !running.Values.Any(r => r.Id == id)).ToList();
                    foreach (var gone in pending.Except(current, StringComparer.Ordinal).ToList())
                    {
                        state?.ClearSlot(gone);
                        lastWait.Remove(gone);
                    }

                    pending = PoolOrder.StartedFirst(current, state?.StartedTasks() ?? new HashSet<string>());
                    var analyze = string.Equals(_options.Config().Overlap, PoolOverlapModes.Strict, StringComparison.OrdinalIgnoreCase);
                    if (analyze)
                    {
                        // ADR 0237: strict mode reads every queued task's expected paths, orders the free ones and drops a merged task from the overlap.
                        foreach (var queued in pending.ToList())
                        {
                            await InfoAsync(queued).ConfigureAwait(false);
                        }

                        foreach (var gone in unmergedBranches.Keys.ToList())
                        {
                            if (_options.Tasks is { } merger && (await merger.IsGoneAsync(gone, ct).ConfigureAwait(false)
                                || await merger.IsBranchMergedAsync(unmergedBranches[gone], ct).ConfigureAwait(false)))
                            {
                                unmergedBranches.Remove(gone);
                            }
                        }

                        pending = PoolPlanner.Order(pending, infos, state?.StartedTasks() ?? new HashSet<string>(), _options.Config());
                    }

                    // pool.maxTasksInFlight (ADR 0272): a task back from the gate for a fix round gets the next free slot before any new task.
                    var slotLimit = Math.Clamp(_options.Config().Concurrency, 1, PoolConfig.MaxConcurrency);
                    foreach (var returned in _runner.GateSlots.TakeLeft())
                    {
                        AssignSlot(returned, slotLimit);
                    }

                    foreach (var wanting in _runner.GateSlots.Wanting())
                    {
                        if (AgentsRunning() >= slotLimit)
                        {
                            break;
                        }

                        _runner.GateSlots.Take(wanting);
                        AssignSlot(wanting, slotLimit);
                        _runner.GateSlots.Grant(wanting);
                    }

                    // Fill the free slots, in run order (started tasks first, ADR 0075), with tasks that may start now.
                    if (stopped is null)
                    {
                        var slots = slotLimit;
                        reviewHeld.Clear();

                        // A task whose paths are only the project's writable paths may have been triaged since (by its own
                        // run, which holds a slot while it triages): look again, so tasks with disjoint paths start together.
                        foreach (var known in infos.Where(p => p.Value.PathSource == PathSource.Project).Select(p => p.Key).ToList())
                        {
                            infos.Remove(known);
                            await InfoAsync(known).ConfigureAwait(false);
                        }

                        string? loadHeld = null;
                        passMerges = null;
                        for (var i = 0; i < pending.Count && stopped is null;)
                        {
                            var id = pending[i];
                            if (limit is { } max && tried >= max)
                            {
                                break;
                            }

                            // A person may pause the pool while it runs: no new task starts, the started ones finish.
                            if (state?.CurrentPause() is { } personPause && PoolStateStore.IsPersonPause(personPause))
                            {
                                stopped = PersonPauseStop;
                                stoppedByPause = true;
                                break;
                            }

                            if (deadline is { } end && clock.GetUtcNow() >= end)
                            {
                                stopped = $"The stop time {_options.Until:HH\\:mm} was reached.";
                                break;
                            }

                            if (BudgetProblem() is { } problem)
                            {
                                stopped = problem;
                                // Unattended, BudgetProblem has just written the budget pause: the run may resume from it. Not
                                // read back from the store, where a person may already have removed it ("Resume now"); the top
                                // of the loop then resumes at once, and a person pause set since ends the run there.
                                pauseResumable = unattended && state is not null;
                                break;
                            }

                            // A task the master's decision limit holds waits in the queue until the window has room.
                            if (decisionHeld.Contains(id))
                            {
                                if (!decisionLimit.HasRoom())
                                {
                                    SetWait(id, decisionLimit.WaitText());
                                    i++;
                                    continue;
                                }

                                decisionHeld.Remove(id);
                            }

                            // Labels change while the pool runs. A waiting task is read again on a slow timer (so a removed label is seen
                            // without a tracker call per pass); one that has passed every slot and load check is read again right before it starts.
                            var firstSeen = !infos.ContainsKey(id);
                            var refreshedNow = InfoRefreshDue(id);
                            var info = await InfoAsync(id, refresh: refreshedNow).ConfigureAwait(false);
                            await RefreshClosedDependenciesAsync(info, ct).ConfigureAwait(false);
                            var wait = WaitReason(id, info, out var heldBy);

                            rootWaits.Remove(id);
                            mergeWaits.Remove(id);
                            if (wait is not null)
                            {
                                var setupRefusal = wait.StartsWith(SetupRefusalPrefix, StringComparison.Ordinal);
                                if (setupRefusal || heldBy is { Root: not null })
                                {
                                    ParkForWait(id, wait, heldBy);
                                    pending.RemoveAt(i);
                                    continue;
                                }

                                if (heldBy is { ParkedRoot: true })
                                {
                                    rootWaits.Add(id);
                                }

                                if (heldBy is { Unmerged: true })
                                {
                                    mergeWaits.Add(id);
                                }

                                SetWait(id, wait);
                                i++;
                                continue;
                            }

                            // pool.maxWaitingForYou: too many tasks wait for a person, so no new task starts. The task stays queued
                            // (never parked) with a wait text; running tasks go on. 0 is off and reads nothing.
                            if (_options.Config().MaxWaitingForYou is > 0 and var youLimit)
                            {
                                var youNow = WaitingForYou();
                                if (youNow >= youLimit)
                                {
                                    reviewHeld.Add(id);
                                    SetWait(id, PoolWaiting.ReviewLimitText(youNow, youLimit));
                                    i++;
                                    continue;
                                }
                            }

                            // pool.maxTasksInFlight: the cap counts tasks holding a slot and tasks in the gate. At the cap no new task starts, even with a free slot.
                            if (_options.Config().MaxTasksInFlight is > 0 and var inFlightCap && running.Count >= inFlightCap)
                            {
                                SetWait(id, state?.CurrentPause() is { } capPause ? PoolWaiting.PauseText(capPause, clock.LocalTimeZone) : PoolWaiting.InFlightLimitText(running.Count, inFlightCap));
                                i++;
                                continue;
                            }

                            if (AgentsRunning() >= slots)
                            {
                                SetWait(id, state?.CurrentPause() is { } slotPause ? PoolWaiting.PauseText(slotPause, clock.LocalTimeZone) : $"all {slots} slot(s) are busy");
                                i++;
                                continue;
                            }

                            // The first agent always starts; one more waits while the machine is over a limit.
                            // Once the load has held a task in this pass, no later task starts and the load is not read again,
                            // so a lower reading cannot let a later task take the place of the first one.
                            if (running.Count > 0 && (loadHeld ?? BusyReason(id)) is { } busy)
                            {
                                loadHeld = busy;
                                SetWait(id, busy);
                                i++;
                                continue;
                            }

                            // Right before it starts: read the labels again (not when they were read in this pass) and check the waits once more.
                            if (!refreshedNow && !firstSeen)
                            {
                                info = await InfoAsync(id, refresh: true).ConfigureAwait(false);
                                await RefreshClosedDependenciesAsync(info, ct).ConfigureAwait(false);
                                var lateWait = WaitReason(id, info, out var lateHeld);
                                if (lateWait is not null)
                                {
                                    // A dependency whose root is parked or left for a person parks the task now, as the first check does.
                                    if (lateHeld is { Root: not null })
                                    {
                                        ParkForWait(id, lateWait, lateHeld);
                                        pending.RemoveAt(i);
                                        continue;
                                    }

                                    if (lateHeld is { ParkedRoot: true })
                                    {
                                        rootWaits.Add(id);
                                    }

                                    if (lateHeld is { Unmerged: true })
                                    {
                                        mergeWaits.Add(id);
                                    }

                                    SetWait(id, lateWait);
                                    i++;
                                    continue;
                                }
                            }

                            // A published task whose pull request is merged is closed, never started again.
                            if (await MergedCheckAsync([id], autoMergeOnly: false).ConfigureAwait(false))
                            {
                                pending.RemoveAt(i);
                                handled.Add(id);
                                handledGone.Add(id);
                                continue;
                            }

                            // A person's fix moved the pull request head, so the red CI that sent the task back is out of date.
                            if (await CiReworkSkippedAsync(id).ConfigureAwait(false))
                            {
                                pending.RemoveAt(i);
                                handled.Add(id);
                                handledGone.Add(id);
                                continue;
                            }

                            pending.RemoveAt(i);
                            handled.Add(id);
                            startedIds[id] = true;
                            startedSeq[id] = Interlocked.Increment(ref seq);
                            tried++;
                            lastWait.Remove(id);
                            var started = clock.GetUtcNow();

                            // The lowest slot number no running task holds, so the numbers shown are the real slots.
                            var slot = Enumerable.Range(1, slots).First(n => running.Values.All(r => r.Slot != n || _runner.GateSlots.Contains(r.Id)));
                            // The time it was queued, parked or paused until now is not its own.
                            state?.EndTaskIdle(id, started);
                            EndWaitSpan(id, started);
                            state?.SetSlot(id, "running", $"slot {slot}", started);
                            Record(PoolRunEvent.SlotGranted, id, $"slot {slot}");
                            SyncTask(id, Autopilot.Core.Config.SyncEvents.Started, "started");
                            signalParked.TryRemove(id, out _);
                            ClearPersonStop(id);
                            var taskStop = CancellationTokenSource.CreateLinkedTokenSource(stopNow.Token);
                            taskStops[id] = taskStop;
                            running[_runner.Work(id, unattended, (w, k) => Reserve(w, k), decisions, bugs, cleanedUp, decisionLimit, Record, AheadWaitAsync, taskStop.Token)] = (id, started, slot);
                        }

                        if (state is not null)
                        {
                            state.SavePlan(analyze
                                ? PoolPlanner.Build(pending, infos, [.. running.Values.Select(r => r.Id)], [.. unmergedBranches.Keys], _options.Config(), clock.GetUtcNow())
                                : null);
                        }
                    }

                    // A run that takes no new tasks on purpose says so on the slot row of each queued task.
                    var holdReason = stopped is not null
                        ? $"starts after the current tasks: the run takes no new tasks ({stopped.TrimEnd('.')})"
                        : limit is { } cap && tried >= cap ? $"starts after the current tasks: the run's limit of {cap} task(s) is reached" : null;
                    // While a pause record exists, the pause text stays on every slot (set by HoldForPause); it is not overwritten.
                    if (holdReason is not null && state?.CurrentPause() is null)
                    {
                        foreach (var queued in pending)
                        {
                            SetWait(queued, holdReason);
                        }
                    }

                    // The tasks that still wait (the others have their slot) are the ones worth triaging ahead of time.
                    Volatile.Write(ref queuedNow, [.. pending]);

                    if (running.Count == 0)
                    {
                        // A re-check of the parked tasks may still put tasks back: wait for it and look at the queue again.
                        if (!recheckTask.IsCompleted || !putBack.IsEmpty)
                        {
                            await recheckTask.ConfigureAwait(false);
                            continue;
                        }

                        // Tasks that wait for a root the re-check may still put back, and the tasks that wait for them,
                        // stay queued; the re-check is asked once in this run whether the root can come back now.
                        var waitingForRoot = RootWaiters();
                        var waitingForLimit = Waiters(decisionHeld);
                        if (waitingForRoot.Count > 0 && !recheckedForWaits && stopped is null)
                        {
                            recheckedForWaits = true;
                            Recheck();
                            if (!recheckTask.IsCompleted)
                            {
                                await recheckTask.ConfigureAwait(false);
                                continue;
                            }
                        }

                        // Tasks the decision limit holds, and their dependents, stay queued.
                        // Tasks pool.maxWaitingForYou holds, and their dependents, stay queued the same way.
                        var waitingForReview = Waiters(reviewHeld);
                        // So do the tasks that wait for a task of another release; only that release's run can merge it.
                        var waitingForRelease = Waiters(pending.Where(p => infos.TryGetValue(p, out var known) && known.DependsOn.Any(QueuedForOtherRelease)).ToHashSet(StringComparer.Ordinal));
                        var waitingForMerge = Waiters(mergeWaits);
                        bool StaysQueued(string p) => waitingForRoot.Contains(p) || waitingForMerge.Contains(p) || waitingForLimit.Contains(p) || waitingForReview.Contains(p) || waitingForRelease.Contains(p);
                        var limitReached = limit is { } m && tried >= m;

                        // Unattended, a run with nothing else to do waits for the master's decision window, as for a slot: the
                        // held tasks start as soon as it has room. Not past --until; a pause or Ctrl+C still ends the run.
                        var waitForWindow = unattended && stopped is null && !limitReached && waitingForLimit.Count > 0 && pending.All(StaysQueued)
                            && decisionLimit.HasRoomBy(deadline);
                        // A task added to the pool after the queue was read is not in the list yet: look at the queue again (once per task).
                        var newlyAdded = stopped is null && !limitReached
                            ? pool.List().Select(e => e.WorkItemId).Where(t => !handled.Contains(t) && !pending.Contains(t) && !otherRelease.Contains(t) && addedLate.Add(t)).ToList()
                            : [];
                        if (newlyAdded.Count > 0)
                        {
                            continue;
                        }

                        if (!waitForWindow)
                        {
                            if (pending.Any(p => !StaysQueued(p)) && stopped is null && !limitReached)
                            {
                                // Nothing runs and nothing can start: tasks that wait on each other.
                                foreach (var id in pending.Where(p => !StaysQueued(p)).ToList())
                                {
                                    parked.Add(Park(id, null, "It waits for tasks that can never finish first (a dependency cycle).", ParkCode.DependencyCycle));
                                    Record(PoolRunEvent.TaskParked, id, "dependency cycle");
                                    handled.Add(id);
                                    state?.ClearSlot(id);
                                    pool.Remove(id);
                                    handledGone.Add(id);
                                }

                                pending.RemoveAll(p => !StaysQueued(p));
                            }

                            break;
                        }
                    }

                    // While tasks wait for a slot, look again now and then: a person may have raised the concurrency.
                    // The pool also beats now and then, so a run that dies is noticed.
                    beat.Touch();
                    RefreshSignInUsage();

                    if (selfCheck?.Tick(runId) is not null)
                    {
                        Recheck();
                    }

                    foreach (var signal in selfCheck?.TakeSignals() ?? [])
                    {
                        openSignals.Enqueue((signal, 0));
                    }

                    await ConflictCheckAsync().ConfigureAwait(false);
                    ActOnSignals();
                    await StopByPersonAsync().ConfigureAwait(false);
                    await StopGoneRunningAsync().ConfigureAwait(false);
                    await StopMergedRunningAsync().ConfigureAwait(false);
                    await StopLostClaimsAsync().ConfigureAwait(false);

                    var waiting = new List<Task>(running.Keys);
                    waiting.Add(Task.Delay(Min(_options.PollInterval, _options.HeartbeatInterval), ct));
                    waiting.Add(gateChanged);

                    var woken = await Task.WhenAny(waiting).ConfigureAwait(false);
                    if (woken is not Task<Processed> completed)
                    {
                        continue;
                    }

                    var (doneId, doneStarted, _) = running[completed];
                    running.Remove(completed);
                    _runner.GateSlots.Forget(doneId);
                    state?.ClearSlot(doneId);
                    if (taskStops.TryRemove(doneId, out var doneStop))
                    {
                        doneStop.Dispose();
                    }

                    Processed outcome;
                    try
                    {
                        outcome = await completed.ConfigureAwait(false);
                        if (signalParked.TryRemove(doneId, out _) && outcome.Bucket != BucketParked)
                        {
                            // The run ended by itself before the stop reached it: its own outcome stands, the park does not.
                            state?.Unpark(doneId);
                            if (outcome.Keep)
                            {
                                pool.Add(doneId);
                            }
                        }
                    }
                    catch (OperationCanceledException) when (!stopNow.IsCancellationRequested && signalParked.TryRemove(doneId, out var signalReason))
                    {
                        // The master parked the task after a task signal: its run was stopped, its work is saved on its branch.
                        _options.AgentRuns?.StopRunning(doneId, signalReason == PoolStateStore.PersonSlotStopReason ? "stopped by a person" : "stopped by the pool master");
                        outcome = new Processed(BucketParked, new ImplementResult(doneId, ImplementOutcome.Failed, signalReason), null, false, signalReason);
                    }
                    catch (OperationCanceledException) when (!stopNow.IsCancellationRequested && goneStopped.TryRemove(doneId, out var goneReason))
                    {
                        // The task was closed or taken out of the pool while it ran. Its run ends here, the slot is free,
                        // and nothing is published; the next loop turn forgets it like any task that left the pool.
                        _options.AgentRuns?.StopRunning(doneId, goneReason);
                        outcome = new Processed(BucketSkipped, null, null, false, goneReason);
                    }
                    catch (OperationCanceledException) when (stopNow.IsCancellationRequested && !ct.IsCancellationRequested)
                    {
                        _options.AgentRuns?.StopRunning(doneId, "stopped by a person (Pause now)");
                        outcome = new Processed(BucketStopped, null, PersonPauseNowStop, true, "Stopped by \"Pause now\": the work is saved and the next run goes on from it.");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // An exception no handler of the slot took ends the run; the log names it and the slot's task.
                        state?.LogCrash(clock.GetUtcNow(), pid, doneId, ex);
                        ex.Data["poolLogged"] = true;
                        throw;
                    }

                    await HandleOutcomeAsync(doneId, doneStarted, outcome).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Whatever went wrong, the report is still written and the exit code follows the result.
                stopped ??= IsDatabaseBusy(ex)
                    ? $"Infrastructure stop: database busy in {StoreNameOf(ex)}. Another process held the workspace database longer than the wait ({ex.Message}). Start the pool again."
                    : $"The pool stopped on an unexpected error: {ex.GetType().Name}: {ex.Message}";
                crashed = true;
                if (!ex.Data.Contains("poolLogged"))
                {
                    state?.LogCrash(clock.GetUtcNow(), pid, null, ex);
                }
            }
            finally
            {
                // Stopped from outside (Ctrl+C): each task stops its agent and commits what it had not committed. The
                // process must not exit before that is done.
                if (ct.IsCancellationRequested && running.Count > 0)
                {
                    await Process.ProcessRunner.WaitAtMostAsync(Task.WhenAll(running.Keys), TimeSpan.FromMinutes(1)).ConfigureAwait(false);
                    foreach (var cut in running.Values)
                    {
                        state?.StartTaskIdle(cut.Id, TaskWaitKinds.Queued, clock.GetUtcNow());
                    }
                }
            }
        }

        // The running tasks that hold an agent slot: all of them, but those in the gate (pool.maxTasksInFlight, ADR 0272).
        int AgentsRunning() => running.Values.Count(r => !_runner.GateSlots.Contains(r.Id));

        // A task that took its slot back after the gate gets the lowest number no other slot holds, and the slot row says so.
        void AssignSlot(string id, int slotLimit)
        {
            var entry = running.FirstOrDefault(r => r.Value.Id == id);
            if (entry.Key is null)
            {
                return;
            }

            var number = Enumerable.Range(1, slotLimit + running.Count).First(n => running.Values.All(r => r.Id == id || _runner.GateSlots.Contains(r.Id) || r.Slot != n));
            running[entry.Key] = (id, entry.Value.Started, number);
            state?.SetSlotDetail(id, $"slot {number}");
        }

        bool InfoRefreshDue(string id) =>
            infos.ContainsKey(id) && (!infoReadAt.TryGetValue(id, out var at) || clock.GetUtcNow() - at >= InfoRefreshInterval);

        async Task<PoolTaskInfo> InfoAsync(string id, bool refresh = false)
        {
            if (refresh && infos.TryGetValue(id, out var cached))
            {
                infoReadAt[id] = clock.GetUtcNow();
                // Labels change while the pool runs: read the task again before it may start; keep the old copy when that fails.
                try
                {
                    if (_options.Tasks is { } current
                        && await current.DescribeAsync(id, ct).ConfigureAwait(false) is { } fresh)
                    {
                        infos[id] = fresh;
                        return fresh;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The earlier copy stays: a failed read must not stop the loop.
                }

                return cached;
            }

            if (!infos.TryGetValue(id, out var info))
            {
                PoolTaskInfo? described = null;
                try
                {
                    described = _options.Tasks is { } tasks ? await tasks.DescribeAsync(id, ct).ConfigureAwait(false) : null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A task that cannot be read is tried alone; its own run records what is wrong.
                }

                info = described ?? new PoolTaskInfo(id, string.Empty, ["**"], []);
                infos[id] = info;
                infoReadAt[id] = clock.GetUtcNow();
            }

            return info;
        }

        bool QueuedForOtherRelease(string task) => otherRelease.Contains(task) && pool.List().Any(e => e.WorkItemId == task);

        // The pending tasks that wait for a root the re-check may still put back, directly or through another such task.
        HashSet<string> RootWaiters() => Waiters(rootWaits);

        // The pending tasks in roots, and the pending tasks that wait for one of them, directly or through another such task.
        HashSet<string> Waiters(IReadOnlySet<string> roots)
        {
            var held = new HashSet<string>(pending.Where(roots.Contains), StringComparer.Ordinal);
            for (var grew = true; grew;)
            {
                grew = false;
                foreach (var id in pending)
                {
                    if (!held.Contains(id) && infos.TryGetValue(id, out var waiting) && waiting.DependsOn.Any(held.Contains))
                    {
                        grew = held.Add(id) || grew;
                    }
                }
            }

            return held;
        }

        // Looks up the dependencies of a task (and the roots its parked dependents wait behind) that have a parked record
        // and tells which of them are closed. A dependency without a record holds nothing back, so it needs no look.
        async Task RefreshClosedDependenciesAsync(PoolTaskInfo info, CancellationToken cancel)
        {
            closedDeps.Clear();
            staleParks.Clear();
            var rows = state?.Parked().ToDictionary(p => p.WorkItemId, StringComparer.Ordinal) ?? [];
            var candidates = new HashSet<string>(info.DependsOn, StringComparer.Ordinal);
            candidates.UnionWith(parkedBehind.Values);
            candidates.UnionWith(rows.Values.Where(p => ParkCodes.CodeOf(p) == ParkCode.DependencyParked)
                .Select(p => ParkCodes.DependencyOf(p.Reason)).OfType<string>());
            // A task that failed or was left for a person in this run is not done, whatever an earlier run recorded.
            var parkedCandidates = candidates.Where(c => rows.ContainsKey(c) && !failedIds.Contains(c) && !forPerson.Contains(c)).ToList();
            if (parkedCandidates.Count > 0 && (passMerges ??= _options.Events?.LatestMerges()) is { } merges)
            {
                staleParks.UnionWith(parkedCandidates.Where(c => merges.TryGetValue(c, out var at) && at > rows[c].ParkedAt));
            }

            if (_options.Tasks is { } merger)
            {
                // Issue 726: a dependency published but not merged by the pool holds its dependents until its branch is in
                // the base or integration branch, or the task is closed (ADR 0148).
                // This run's memory is not enough: an earlier run may have published the dependency, so ask the repository too.
                // The merge event is recorded for a task that is only published too, so a stale parked entry does not skip the question.
                foreach (var dependency in info.DependsOn.Where(d => !unmergedBranches.ContainsKey(d) && !pending.Contains(d)
                    && !running.Values.Any(r => r.Id == d) && (!rows.ContainsKey(d) || staleParks.Contains(d)) && !parkedBehind.ContainsKey(d)
                    && !failedIds.Contains(d) && !forPerson.Contains(d)).ToList())
                {
                    if (await merger.PublishedBranchAsync(dependency, cancel).ConfigureAwait(false) is { } published)
                    {
                        unmergedBranches[dependency] = published;
                    }
                }

                // The root of a parked chain a dependency leads to may be published too: its dependents wait for the merge.
                var roots = new List<string>();
                foreach (var dependency in info.DependsOn)
                {
                    var root = dependency;
                    var seen = new HashSet<string>(StringComparer.Ordinal);
                    while (seen.Add(root))
                    {
                        var next = parkedBehind.TryGetValue(root, out var behind) ? behind
                            : rows.TryGetValue(root, out var row) && ParkCodes.CodeOf(row) == ParkCode.DependencyParked ? ParkCodes.DependencyOf(row.Reason)
                            : null;
                        if (next is null)
                        {
                            break;
                        }

                        root = next;
                    }

                    if (root == dependency || unmergedBranches.ContainsKey(root) || pending.Contains(root)
                        || running.Values.Any(r => r.Id == root) || rows.ContainsKey(root) && !staleParks.Contains(root) || parkedBehind.ContainsKey(root)
                        || failedIds.Contains(root) || forPerson.Contains(root))
                    {
                        if (root != dependency && unmergedBranches.ContainsKey(root))
                        {
                            roots.Add(root);
                        }

                        continue;
                    }

                    if (await merger.PublishedBranchAsync(root, cancel).ConfigureAwait(false) is { } publishedRoot)
                    {
                        unmergedBranches[root] = publishedRoot;
                        roots.Add(root);
                    }
                }

                foreach (var dependency in info.DependsOn.Concat(roots).Where(unmergedBranches.ContainsKey).Distinct(StringComparer.Ordinal).ToList())
                {
                    if (await merger.IsGoneAsync(dependency, cancel).ConfigureAwait(false))
                    {
                        closedDeps.Add(dependency);
                    }
                    else if (await merger.IsBranchMergedAsync(unmergedBranches[dependency], cancel).ConfigureAwait(false))
                    {
                        unmergedBranches.Remove(dependency);
                    }
                }
            }

            if (_options.Tasks is not { } gate || state is null)
            {
                return;
            }

            // A task rejected or left for a person in this run has no parked row, but a person may close it afterwards.
            foreach (var candidate in candidates.Where(c => rows.ContainsKey(c) || parkedBehind.ContainsKey(c)
                || forPerson.Contains(c) || failedIds.Contains(c)))
            {
                if (await gate.IsGoneAsync(candidate, cancel).ConfigureAwait(false))
                {
                    closedDeps.Add(candidate);
                }
            }
        }

        string? WaitReason(string id, PoolTaskInfo info, out DependencyHold? heldBy)
        {
            heldBy = null;
            if (_options.SetupTask?.Invoke() is { } setupId && !string.Equals(setupId, id, StringComparison.Ordinal))
            {
                return $"{SetupRefusalPrefix} The project was added without a passing build and test. Task {setupId} \"Set up build and test\" must be merged first, or turn the setup warning off on the Pool page.";
            }

            foreach (var dependency in info.DependsOn)
            {
                if (HoldOf(dependency) is { } hold)
                {
                    heldBy = hold;
                    return hold.Text;
                }
            }

            var pool = _options.Config();
            var strict = string.Equals(pool.Overlap, PoolOverlapModes.Strict, StringComparison.OrdinalIgnoreCase);
            // Strict mode (ADR 0237) also waits for a task that is published and not merged yet.
            var overlapping = running.Values.Select(r => r.Id).Concat(strict ? unmergedBranches.Keys.Where(k => k != id) : []).Distinct(StringComparer.Ordinal);
            foreach (var other in overlapping)
            {
                // Outside strict mode a task whose paths are not known never waits and is never waited for.
                if (infos.TryGetValue(other, out var otherInfo)
                    && (strict || (info.PathSource != PathSource.Project && otherInfo.PathSource != PathSource.Project))
                    && PathOverlap.Find(info.Paths, otherInfo.Paths, pool.Overlap, pool.SerialPaths) is { } overlap)
                {
                    var otherRuns = running.Values.Any(r => r.Id == other);
                    var why = PathOverlap.Describe(overlap) + (otherRuns ? string.Empty : "; it is published and waits to be merged");
                    if (!otherRuns)
                    {
                        // Like a depends-on merge wait: the task stays queued until the other task is merged, never a cycle.
                        heldBy = new DependencyHold(string.Empty, null, false, true);
                    }

                    var unknown = info.PathSource == PathSource.Project ? id : otherInfo.PathSource == PathSource.Project ? other : null;
                    return unknown is null
                        ? $"shares files with task {other} ({why})"
                        : $"shares files with task {other} ({why}); the expected paths of task {unknown} are not known yet, so the project's writable paths stand in";
                }
            }

            return null;
        }

        // The reason names the limit, not the reading, so it does not change at every look.
        string? BusyReason(string heldId)
        {
            if (_options.MachineLoad is not { } machine)
            {
                return null;
            }

            var limits = _options.Config().Resources;
            var load = machine.Read();
            if (load.CpuPercent is { } reading && limits.MaxCpuPercent < 100)
            {
                // The limit is judged over a short window, so one build spike does not hold a slot for a whole round.
                var now = clock.GetUtcNow();
                cpuSamples.Enqueue((now, reading));
                while (cpuSamples.Count > 0 && now - cpuSamples.Peek().At > PoolWaitDiagnostics.CpuWindow)
                {
                    cpuSamples.Dequeue();
                }

                var average = cpuSamples.Average(s => s.Cpu);
                if (average > limits.MaxCpuPercent)
                {
                    // One pool log line when CPU first holds a task back, none while the state stays the same.
                    if (!cpuLogged)
                    {
                        cpuLogged = true;
                        var top = _options.ProcessProbe?.TopByCpu(5) ?? [];
                        state?.AppendPoolLog(PoolWaitDiagnostics.CpuLine(now, heldId, average, limits.MaxCpuPercent, top));
                    }

                    return $"machine busy: CPU is over {limits.MaxCpuPercent}%";
                }
            }

            cpuLogged = false;

            if (load.MemoryPercent is { } memory && limits.MaxMemoryPercent < 100 && memory > limits.MaxMemoryPercent)
            {
                // One pool log line when memory first holds a task back, none while the state stays the same.
                if (!memoryLogged)
                {
                    memoryLogged = true;
                    var top = _options.ProcessProbe?.Top(5) ?? [];
                    state?.AppendPoolLog(PoolWaitDiagnostics.MemoryLine(clock.GetUtcNow(), heldId, memory, limits.MaxMemoryPercent, top));
                }

                return $"machine busy: memory is over {limits.MaxMemoryPercent}%";
            }

            memoryLogged = false;
            return null;
        }

        // The run folder keeps each wait of a task between rounds with its reason and start and end times.
        void EndWaitSpan(string id, DateTimeOffset at)
        {
            if (waitSpans.Remove(id, out var span) && _options.RunFolder?.Invoke(id) is { } folder)
            {
                PoolWaitDiagnostics.Record(folder, span.Reason, span.Started, at);
            }
        }

        // The pause text for every task still pending and every stored waiting slot. Depends-on and decision
        // limit reasons are classified before the pause by PoolWaiting, so they keep their own text there.
        void HoldForPause()
        {
            if (state?.CurrentPause() is not { } paused)
            {
                return;
            }

            var text = PoolWaiting.PauseText(paused, clock.LocalTimeZone);
            var keep = state.Slots()
                .Where(s => s.State == "waiting" && s.Detail is { } d
                    && (d.StartsWith("waits for task ", StringComparison.Ordinal) || d.StartsWith(PoolDecisionLimit.WaitPrefix, StringComparison.Ordinal)))
                .Select(s => s.WorkItemId)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var waiting in pending.Where(p => !keep.Contains(p)).ToList())
            {
                SetWait(waiting, text);
            }

            foreach (var slot in state.Slots().Where(s => s.State == "waiting" && !keep.Contains(s.WorkItemId)))
            {
                SetWait(slot.WorkItemId, text);
            }
        }

        // pool.maxWaitingForYou: the number of tasks the Pool page counts under "Waiting for you", worked out from what the
        // run has (parked records, agent failures, tasks that need an answer) with the one classifier the page uses.
        int WaitingForYou()
        {
            var parkedNow = (state?.Parked() ?? []).ToList();
            foreach (var p in parked.Where(p => parkedNow.TrueForAll(k => k.WorkItemId != p.WorkItemId)))
            {
                parkedNow.Add(p);
            }

            var failures = new Dictionary<string, string>(state?.AgentFailures() ?? new Dictionary<string, string>(), StringComparer.Ordinal);
            foreach (var (failedId, why) in agentFailed)
            {
                failures.TryAdd(failedId, why);
            }

            var answers = needsHuman.Select(r => r.WorkItemId).ToHashSet(StringComparer.Ordinal);
            var ids = pending.Concat(parkedNow.Select(p => p.WorkItemId)).Concat(failures.Keys).Concat(answers).Distinct(StringComparer.Ordinal);
            var queue = ids.Select(id => (id, (string?)(answers.Contains(id) ? "needs an answer" : null)));
            var reasons = PoolWaiting.ClassifyQueue(queue, parkedNow, state?.Slots() ?? [], state?.CurrentPause(), unattended && _options.Config().Master.Enabled, failures);
            return PoolWaiting.Count(reasons).You;
        }

        void SetWait(string id, string reason)
        {
            if (!lastWait.TryGetValue(id, out var last) || last != reason)
            {
                lastWait[id] = reason;
                EndWaitSpan(id, clock.GetUtcNow());
                waitSpans[id] = (reason, clock.GetUtcNow());
                state?.SetSlot(id, "waiting", reason, clock.GetUtcNow());
                state?.StartTaskIdle(id, reason.StartsWith(PoolDecisionLimit.WaitPrefix, StringComparison.Ordinal) ? TaskWaitKinds.Held
                    : state.CurrentPause() is { AccountEndsByItself: true } ? TaskWaitKinds.UsageLimit
                    : TaskWaitKinds.Queued, clock.GetUtcNow());
            }
        }

        string IdleKind(Processed outcome) =>
            outcome.Bucket == BucketParked ? TaskWaitKinds.Parked
            : Evals.InfrastructureErrors.EndsByItself(outcome.Message) || state?.CurrentPause() is { AccountEndsByItself: true } ? TaskWaitKinds.UsageLimit
            : outcome.Bucket == BucketHeld ? TaskWaitKinds.Held
            : TaskWaitKinds.Queued;

        // What a dependency holds a task back with, or null when it does not (it merged, or the pool does not
        // know it). A dependency counts as done only when it is not queued, not running and not parked, in this run or
        // an earlier one. A parked dependency is followed through the dependents parked behind a root to that root: while
        // the re-check may still put the root back, the task waits; when the root is left for a person, the task is parked
        // behind the same root.
        DependencyHold? HoldOf(string dependency)
        {
            // A closed dependency is completed, as a merged one is (its parked record, if any, is stale).
            if (closedDeps.Contains(dependency))
            {
                return null;
            }

            // A task added to the pool after the pending list was read is queued too, not merged.
            bool Queued(string task) => pending.Contains(task) || running.Values.Any(r => r.Id == task)
                || (!handled.Contains(task) && !otherRelease.Contains(task) && pool.List().Any(e => e.WorkItemId == task));
            if (Queued(dependency))
            {
                return new($"waits for task {dependency} (depends-on)", null, false);
            }

            if (unmergedBranches.ContainsKey(dependency))
            {
                return new($"waits for task {dependency} (depends-on): it is published and waits to be merged", null, false, Unmerged: true);
            }

            // Queued but not this run's to start. It is not done, so its dependent waits for it.
            if (QueuedForOtherRelease(dependency))
            {
                return new($"waits for task {dependency} (depends-on): it is queued for another release", null, false);
            }

            // It merged after its parked entry was written (a published one was held above): the entry, and the root it names, are stale.
            if (staleParks.Contains(dependency))
            {
                return null;
            }

            var rows = state?.Parked().ToDictionary(p => p.WorkItemId, StringComparer.Ordinal) ?? [];
            var root = dependency;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (seen.Add(root) && !staleParks.Contains(root))
            {
                var next = parkedBehind.TryGetValue(root, out var behind) ? behind
                    : rows.TryGetValue(root, out var row) && ParkCodes.CodeOf(row) == ParkCode.DependencyParked ? ParkCodes.DependencyOf(row.Reason)
                    : null;
                if (next is null)
                {
                    break;
                }

                root = next;
            }

            var via = root == dependency ? null : dependency;
            if (via is not null && (staleParks.Contains(root) || closedDeps.Contains(root)))
            {
                // The root merged or is closed: the re-check puts the task parked behind it back.
                return new($"waits for task {dependency} (depends-on): it is parked until task {root} has merged", null, false);
            }

            if (via is not null && Queued(root))
            {
                return new($"waits for task {dependency} (depends-on): it is parked until task {root}, which is queued again, has merged", null, false);
            }

            // The root is published and waits to be merged: the task waits for the merge, it is no cycle.
            if (via is not null && unmergedBranches.ContainsKey(root))
            {
                return new($"waits for task {dependency} (depends-on): it is parked until task {root}, which is published, has merged", null, false, Unmerged: true);
            }

            if (forPerson.Contains(root))
            {
                return new(ParkTexts.DependencyFailed(root, via), root, false);
            }

            if (!rows.TryGetValue(root, out var rootRow))
            {
                // The root is not parked: it merged (the re-check puts the parked task in between back), or it was put back
                // and is about to be queued again. A dependency that did not start in this run holds nothing back.
                return via is not null ? new($"waits for task {dependency} (depends-on): it is parked until task {root} has merged", null, false)
                    : failedIds.Contains(root) ? new($"waits for task {root} (depends-on)", null, false)
                    : null;
            }

            var config = _options.Config();
            var recheckable = recheck is not null && unattended && config.Master.Enabled && _options.Master is not null;
            return recheckable && recheck!.MayPutBack(rootRow)
                ? new($"waits for task {root} (depends-on): it is parked, and the pool may still put it back", null, true)
                : new(ParkTexts.DependencyFailed(root, via), root, false);
        }

        // Parks a task for a wait that will not end (a setup refusal or a dependency root left for a person); the caller removes it from pending.
        void ParkForWait(string id, string wait, DependencyHold? heldBy)
        {
            var setupRefusal = wait.StartsWith(SetupRefusalPrefix, StringComparison.Ordinal);
            var why = setupRefusal ? wait[SetupRefusalPrefix.Length..].Trim() : wait;
            // A setup refusal carries the setup task's own words, which decide what the re-check does with it.
            parked.Add(setupRefusal
                ? Park(id, null, why, ParkCodes.ForText(why, ParkCode.SetupRefused))
                : Park(id, null, why, ParkCode.DependencyParked));
            if (!setupRefusal)
            {
                // Its own dependents follow it to the same root.
                parkedBehind[id] = heldBy!.Value.Root!;
            }

            Record(PoolRunEvent.TaskParked, id, setupRefusal ? "setup warning" : "dependency failed");
            handled.Add(id);
            state?.ClearSlot(id);
            pool.Remove(id);
            handledGone.Add(id);
        }

        ParkedTask Park(string id, string? category, string reason, ParkCode code)
        {
            var at = clock.GetUtcNow();
            state?.Park(id, category, reason, at, code);
            return new ParkedTask(id, category, reason, at, ParkCodes.Name(code));
        }
    }
}
