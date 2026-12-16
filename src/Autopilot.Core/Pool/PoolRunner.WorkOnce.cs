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

            BeginTaskRun(id);
            var config = _options.Config();
            var master = unattended && config.Master.Enabled ? _options.Master : null;
            var clock = _options.Clock;

            // A run that was stopped after its merge left nothing to do.
            if (_options.Tasks is { } earlier && await earlier.FinishedEarlierAsync(id, ct).ConfigureAwait(false) is { } finishedEarlier)
            {
                _options.State?.ClearFailures(id);
                return new Processed(BucketDone, finishedEarlier, null, false);
            }

            // Task 861: the integration branch already holds the task's work (a master decision, a budget end or a person
            // queued it again). An agent would have nothing to do, so none runs: no triage, implementer or gate.
            if (_options.Tasks is { } merging && await merging.IntegratedAsync(id, ct).ConfigureAwait(false) is { } integrated)
            {
                _options.State?.ClearFailures(id);
                _options.State?.ClearNotes(id);
                await merging.AddHistoryAsync(id, integrated.Message, ct).ConfigureAwait(false);
                return new Processed(BucketDone, integrated, null, false, integrated.Message);
            }

            // ADR 0051: a run whose change passed the gate and was published, but whose merge found the integration branch
            // checked out in a person's folder. Only the merge is left: its branch is kept, and no agent and no budget is used.
            var gatedEarlier = _options.Tasks is { } waitingTasks ? await waitingTasks.GatedEarlierAsync(id, ct).ConfigureAwait(false) : null;

            // We hold the task's lock, so no live run owns it: what a dead run left (its branch, its worktree) goes.
            if (gatedEarlier is null && _options.Tasks is { } cleaning)
            {
                try
                {
                    if (await cleaning.ReleaseLeftoversAsync(id, ct).ConfigureAwait(false) is { } cleaned)
                    {
                        lock (cleanedUp) { cleanedUp.Add($"{id}: {cleaned}"); }
                    }
                }
                catch (Autopilot.Core.Git.GitException ex) when (!TransientLocks.Is(ex) && !HostFailures.Is(ex))
                {
                    // Saving or keeping what a dead run left failed: the repository, not the task. No retry is used and
                    // the re-check puts the task back. A held git lock goes to WorkAsync (ADR 0037).
                    var reason = $"Infrastructure problem: {ex.Message}";
                    return Parked(new ImplementResult(id, ImplementOutcome.Failed, reason), null, reason, ParkCode.TransientLock);
                }
            }

            // Failures already counted for this task, also by an earlier pool run: a restart gives no fresh retries (D-037).
            _options.State?.ClearAgentFailure(id);
            var attempts = _options.State?.Failures(id) ?? 0;
            void CountFailure()
            {
                attempts++;
                _options.State?.SetFailures(id, attempts, clock.GetUtcNow());
            }

            // A second merge conflict uses a retry, like a failure.
            bool CountRetry()
            {
                if (attempts >= config.OnFailure.PolicyFor(StepFailureKind.MergeConflict).Retries)
                {
                    return false;
                }

                CountFailure();
                return true;
            }

            var retriages = 0;
            var conflictRequeues = 0;
            var timeoutContinues = 0;
            var firstAttempt = true;
            string? reservedKind = null;

            // Task 748: a task whose budget is used up does not run again; the master chooses its final outcome once.
            if (gatedEarlier is null && await BudgetEndAsync().ConfigureAwait(false) is { } ended)
            {
                return ended;
            }

            // A research task is done by the research agent: no triage, worktree, gate or merge. It ends with a report for a person.
            if (gatedEarlier is null && _options.Research is { } research && await research.IsResearchAsync(id, ct).ConfigureAwait(false))
            {
                if (reserve(id, "research") is { } researchBudget)
                {
                    return new Processed(BucketStopped, null, researchBudget, true);
                }

                Stage(PoolStages.Research);
                try
                {
                    var report = await research.RunAsync(id, next => Stage(next), ct).ConfigureAwait(false);
                    _options.State?.ClearFailures(id);
                    record(PoolRunEvent.ReportReady, id, report.ReportPath);
                    return new Processed(BucketReport, null, null, false, report.ReportPath);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && !HostFailures.Is(ex))
                {
                    var failure = AgentFailure.Describe(ex.Message);
                    if (failure.Environment)
                    {
                        // Not signed in, claude missing, usage limit: the run stops once, as for the implementer.
                        // ADR 0127: a usage limit gives back the reserved research run too.
                        if (UsageLimit.IsUsageLimit(ex.Message))
                        {
                            _options.State?.ReleaseAgentRun(id, "research");
                        }

                        return InfrastructurePause(ex.Message, config) ?? Pause(id, failure.Reason, config);
                    }

                    _options.State?.SetAgentFailure(id, failure.Reason, clock.GetUtcNow());
                    record(PoolRunEvent.AgentFailed, id, failure.Reason);
                    CountFailure();
                    _options.State?.Park(id, null, ex.Message, clock.GetUtcNow(), ParkCode.ResearchFailed);
                    return new Processed(BucketParked, new ImplementResult(id, ImplementOutcome.Failed, ex.Message), null, false, ex.Message);
                }
            }

            // Triage comes first: implementing a task that has no triage only wastes an agent run. Task 928: this holds with
            // or without a pool master; without one (attended pool) the task is only triaged, no question is answered.
            if (gatedEarlier is null && _options.Tasks is { } preparing)
            {
                Stage(PoolStages.Triage);
                if (await PrepareAsync(master, config, preparing).ConfigureAwait(false) is { } unready)
                {
                    return unready;
                }
            }

            while (true)
            {
                ImplementResult result;
                if (gatedEarlier is { } gated)
                {
                    // Straight to the merge step below: implement, review and gate are not run again and no run is reserved.
                    result = gated;
                    gatedEarlier = null;
                    firstAttempt = false;
                }
                else
                {
                    if (!firstAttempt && await BudgetEndAsync().ConfigureAwait(false) is { } budgetEnded)
                    {
                        return budgetEnded;
                    }

                    if (reserve(id, firstAttempt ? "implement" : "retry") is { } budget)
                    {
                        return new Processed(BucketStopped, null, budget, true);
                    }

                    reservedKind = firstAttempt ? "implement" : "retry";
                    firstAttempt = false;
                    Stage(PoolStages.Build, attempts + 1);
                    try
                    {
                        result = await implement(id, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        result = new ImplementResult(id, ImplementOutcome.Failed, ex.Message);
                    }
                }

                // ADR 0070: Windows stopped git or Claude Code inside the run. The reserved run is given back, the attempt is
                // set aside, and WorkAsync tries again or pauses the pool; no failure is counted.
                if (result.Outcome is ImplementOutcome.Failed or ImplementOutcome.NotReady && HostFailures.IsText(result.Message))
                {
                    if (reservedKind is { } unused)
                    {
                        _options.State?.ReleaseAgentRun(id, unused);
                    }

                    if (_options.Tasks is { } setAside)
                    {
                        await setAside.PrepareRetryAsync(id, ct).ConfigureAwait(false);
                    }

                    throw new HostFailureException(result.Message);
                }

                // ADR 0074: a usage limit or a lost login of one sign-in. Another sign-in is usable, so the pool goes on: the reserved
                // run is given back, the attempt is set aside and the task starts again on the next sign-in. No failure is counted.
                if (result.Outcome is ImplementOutcome.Failed or ImplementOutcome.NotReady && RetryOnAnotherSignIn(id, result.Message, result.Kind))
                {
                    if (reservedKind is { } given)
                    {
                        _options.State?.ReleaseAgentRun(id, given);
                    }

                    if (_options.Tasks is { } setAsideForSignIn)
                    {
                        await setAsideForSignIn.PrepareRetryAsync(id, ct).ConfigureAwait(false);
                    }

                    throw new SignInRetryException(result.Message);
                }

                // A NotReady whose message is an infrastructure error is the agent failing (triage inside the run), not a question for a person.
                if (result.Outcome == ImplementOutcome.Failed
                    || (result.Outcome == ImplementOutcome.NotReady && InfrastructureErrors.Classify(result.Message) is not null))
                {
                    // The agent ended in an error: say so on the task and in the events, and never count it as worked.
                    var failure = AgentFailure.Describe(result.Message, result.Kind);

                    // A usage limit pauses the pool; it is not a failure of the task or the run, and the pause event says it.
                    if (!(unattended && failure.Reason == UsageLimit.Reason))
                    {
                        _options.State?.SetAgentFailure(id, failure.Reason, _options.Clock.GetUtcNow());
                        record(PoolRunEvent.AgentFailed, id, failure.Reason);
                    }

                    if (failure.Environment)
                    {
                        // Not signed in, claude missing, usage limit: every task would fail the same way, so the run stops once.
                        // ADR 0086: a usage limit also gives back the run it had reserved; the agent never worked.
                        if (reservedKind is { } held && (result.Kind == AgentFailureKind.UsageLimit || UsageLimit.IsUsageLimit(result.Message)))
                        {
                            _options.State?.ReleaseAgentRun(id, held);
                        }

                        return InfrastructurePause(result.Message, config, result.Kind) ?? Pause(id, failure.Reason, config);
                    }
                }

                switch (result.Outcome)
                {
                    case ImplementOutcome.Published:
                        _options.State?.ClearNotes(id);
                        // All merges share one lock: until it is free the slot shows that it waits, not that it merges.
                        Stage(PoolStages.MergeWait, attempts + 1);
                        AgentRunRecorder.Scope? mergeStep = null;
                        IntegrationResult? merged;
                        try
                        {
                            merged = _options.Tasks is { } integrator
                                ? await integrator.IntegrateAsync(result, ct, () =>
                                {
                                    Stage(PoolStages.Merging);
                                    mergeStep = _options.AgentRuns?.Begin(id, AgentRunRoles.Merge);
                                }, () =>
                                {
                                    // The check of the merge result is a step of its own, so the merge shows as done first (#488).
                                    mergeStep?.End(true, null);
                                    mergeStep = _options.AgentRuns?.Begin(id, AgentRunRoles.Recheck);
                                }).ConfigureAwait(false)
                                : null;
                        }
                        catch (IntegrationBranchBusyException ex)
                        {
                            // ADR 0051: a person has the integration branch open in a folder of their own. Nothing is wrong with
                            // the task: no failure is counted and the run stays "published". The gated head is kept, and the
                            // re-check (or a person) puts the task back; that pass only merges.
                            mergeStep?.End(false, ex.Message);
                            return Parked(result, null, $"The gate passed and the change is published; only the merge waits. {ex.Message} No agent runs again and no run of the task's budget is used.", ParkCode.MergeWaiting);
                        }
                        catch (Exception ex)
                        {
                            mergeStep?.End(false, ex.Message);
                            throw;
                        }

                        mergeStep?.End(merged is not { Merged: false }, merged is { Merged: false } ? merged.Message : null);
                        if (merged is { Merged: false, ConflictFiles: { } conflictFiles } && _options.Tasks is { } requeue
                            && (conflictRequeues++ == 0 || CountRetry()))
                        {
                            // The merge conflicts with what other tasks put in the integration branch: the task runs again on top
                            // of its kept branch, merged with the new head. The first conflict is free; a second one uses a retry.
                            // ADR 0056: a conflict is not a change of the task. Nothing is written into its text, so its hash and
                            // its triage stay; the note is the run folder's gated record and this event.
                            var files = conflictFiles.Count > 0 ? string.Join(", ", conflictFiles) : "unknown files";
                            await requeue.PrepareRetryAsync(id, ct).ConfigureAwait(false);
                            record(PoolRunEvent.DeltaAttempt, id, $"The merge conflicted with the integration branch in: {files}. The task text and its triage are unchanged; the next attempt resolves the conflict on top of the earlier work and keeps what other tasks changed.");
                            continue;
                        }

                        if (merged is not { Merged: false })
                        {
                            _options.State?.ClearFailures(id);
                        }

                        return Integrated(result, merged);

                    case ImplementOutcome.NotReady when master is not null && _options.Tasks is { } tasks:
                    {
                        // Task 907: the text changed after the triage. The pool triages it again by itself, within the daily cap
                        // and the agent-run budget, and the task goes on when it is agent-ready.
                        if (StaleTriageText.Is(result.Message))
                        {
                            if (await RetriageStaleAsync(result, tasks).ConfigureAwait(false) is { } staleEnd)
                            {
                                return staleEnd;
                            }

                            continue;
                        }

                        // The stored triage changed under us (an edit, a person): look at it again once.
                        if (retriages++ > 0)
                        {
                            var notMade = $"The task could not be made ready: {result.Message}";
                            return Parked(result, null, notMade, ParkCodes.ForText(notMade, ParkCode.NotMadeReady));
                        }

                        if (await PrepareAsync(master, config, tasks).ConfigureAwait(false) is { } notReady)
                        {
                            return notReady;
                        }

                        continue;
                    }

                    case ImplementOutcome.Rejected when unattended && result.PersonReason is { } stands:
                        // ADR 0052: the reviewer's finding is still open and the implementer could not or did not change the
                        // branch. A new attempt would repeat it (task 762 did so three times), so no master run, no retry: a person decides.
                        return Parked(result, null, stands, ParkCode.FindingStands);

                    case ImplementOutcome.Failed when unattended && result.BaseRedReason is { } baseRed:
                        // ADR 0086: the same tests fail on a clean base worktree. No retry, no master run: the base must be fixed.
                        return Parked(result, null, baseRed, ParkCode.BaseRed);

                    case ImplementOutcome.Rejected or ImplementOutcome.Failed when unattended && _options.Tasks is { } tasks:
                    {
                        if (result.Outcome == ImplementOutcome.Failed && AgentTimeout.IsTimeout(result.Message) && timeoutContinues++ < config.OnFailure.PolicyFor(StepFailureKind.Timeout).Retries)
                        {
                            // The first time a run runs out of its time (roles.<role>.timeoutMinutes) is not a failure: the pipeline
                            // committed what was there as "not finished", and the next attempt continues from it. No retry is used up.
                            await tasks.PrepareRetryAsync(id, ct).ConfigureAwait(false);
                            await tasks.AnswerAsync(id, "The earlier attempt ran out of its time. What it did is committed on the branch as not finished: continue it from there and do not start over.", ct).ConfigureAwait(false);
                            continue;
                        }

                        var verdict = master is null
                            ? new FailureVerdict(FailureKind.Task, string.Empty, "No pool master, so the failure is treated as the task's own.", null)
                            : await ClassifyAsync(id, result, master, config, reserve, ct).ConfigureAwait(false);
                        if (verdict.Kind == FailureKind.Budget)
                        {
                            // Not the task's fault and not a decision: no failure is recorded, no retry is used up.
                            // The failed attempt's branch is set aside so the task starts clean when the budget has room.
                            await tasks.PrepareRetryAsync(id, ct).ConfigureAwait(false);
                            return new Processed(BucketStopped, null, verdict.Reason, true, "The budget ran out before the failed run could be looked at, so the task stays queued.");
                        }

                        if (verdict.Kind == FailureKind.Helper)
                        {
                            // Task 745: the master gave no answer on any try. That says nothing about the task: no failure is
                            // counted and no decision recorded; the failed attempt is set aside and the pool pauses (or, past the
                            // cap, parks the task for the re-check).
                            await tasks.PrepareRetryAsync(id, ct).ConfigureAwait(false);
                            return HelperDown(verdict.Reason, config);
                        }

                        if (master is not null)
                        {
                            lock (decisions) { decisions.Add(Store(id, DecisionKinds.Failure, result.Message, verdict.Kind.ToString(), verdict.Reason, null)); }
                        }

                        switch (verdict.Kind)
                        {
                            case FailureKind.Infrastructure:
                                return InfrastructurePause(verdict.Reason, config) ?? Pause(id, verdict.Reason, config);
                            case FailureKind.AutopilotDefect:
                                var title = string.IsNullOrWhiteSpace(verdict.BugTitle) ? $"Autopilot defect while working on task {id}" : verdict.BugTitle!;
                                var bugId = await tasks.CreateBugAsync(title, $"Found by the pool master while task {id} failed.\n\n{verdict.Reason}\n\nLog excerpt:\n{Excerpt(result.Message)}", ct).ConfigureAwait(false);
                                lock (bugs) { bugs.Add($"{bugId}: {title}"); }
                                return Parked(result, null, $"The pool master suspects a defect in Autopilot (bug task {bugId}): {verdict.Reason}", ParkCode.Defect);
                            default:
                                // The kind of this failure picks the policy: a build or test failure, a goal check and any other failure of the agent each have their own number of retries.
                                // A timeout whose free continuations are used up is an ordinary agent failure.
                                var failedKind = StepFailures.Classify(result) is var found && found != StepFailureKind.Timeout ? found : StepFailureKind.AgentFailure;
                                if (attempts < config.OnFailure.PolicyFor(failedKind).Retries)
                                {
                                    CountFailure();
                                    await tasks.PrepareRetryAsync(id, ct).ConfigureAwait(false);
                                    if (!string.IsNullOrWhiteSpace(verdict.Notes))
                                    {
                                        await tasks.AnswerAsync(id, $"Notes for the next attempt (pool master): {verdict.Notes.Trim()}", ct).ConfigureAwait(false);
                                    }

                                    continue;
                                }

                                var usedUp = await NameBlockedFilesAsync(tasks, config, $"It failed {attempts + 1} time(s) and the retries are used up: {Excerpt(result.Message)}").ConfigureAwait(false);
                                // A reason that names the files the agents cannot write is its own kind: the page names the files.
                                return Parked(result, null, usedUp, ParkCodes.ForUsedUpText(usedUp));
                        }
                    }

                    case ImplementOutcome.NotReady or ImplementOutcome.NotFound:
                        return new Processed(BucketNeedsHuman, result, null, false);

                    default:
                        return new Processed(BucketRejected, result, null, false);
                }
            }
        }
        catch (Autopilot.Core.Git.BranchKeepException ex) when (!TransientLocks.Is(ex) && !HostFailures.Is(ex))
        {
            // Saving the earlier attempt's branch failed: a problem of the repository, not of the task. The re-check puts it back.
            // A held git lock is not parked: it goes to WorkAsync, which tries the task again after a pause (ADR 0037).
            var reason = $"Infrastructure problem: {ex.Message}";
            return Parked(new ImplementResult(id, ImplementOutcome.Failed, reason), null, reason, ParkCode.TransientLock);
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
            return Parked(new ImplementResult(id, ImplementOutcome.Failed, reason), null, reason, ParkCodes.ForText(reason, ParkCode.Interrupted));
        }
        finally
        {
            taskLock?.Dispose();
        }

        // Task 748: when the task's budget is used up (unattended only), the final outcome replaces the next run. Null while there is budget.
        async Task<Processed?> BudgetEndAsync()
        {
            if (!unattended || _options.State is not { } budgetState || _options.Tasks is not { } budgetTasks)
            {
                return null;
            }

            var current = _options.Config();
            var use = TaskBudget.Of(budgetState, current.Budget, id, _options.Clock.GetUtcNow());
            if (!use.UsedUp)
            {
                return null;
            }

            bool MayAskMaster(string task)
            {
                if (!decisionLimit.TryReserve())
                {
                    return false;
                }

                if (reserve(task, "master") is not null)
                {
                    decisionLimit.Unused();
                    return false;
                }

                return true;
            }

            void Asked(string task, bool decided)
            {
                if (decided)
                {
                    decisionLimit.Made(task);
                }
                else
                {
                    decisionLimit.Unused();
                }
            }

            var end = new TaskBudgetEnd(budgetState, pool, budgetTasks, current.Master.Enabled ? _options.Master : null, _options.Config, _options.Clock);
            var result = await end.DecideAsync(id, use, null, MayAskMaster, Asked, ct).ConfigureAwait(false);
            if (result.Decision is { } decision)
            {
                lock (decisions) { decisions.Add(decision); }
            }

            return result.Outcome switch
            {
                // Rewritten: it is back in the pool with a fresh budget, for the next run.
                BudgetOutcomes.Rewrite => new Processed(BucketSkipped, null, null, true, result.Message),
                // Split or closed: the pool is done with this task.
                BudgetOutcomes.Split or BudgetOutcomes.Close => new Processed(BucketReport, null, null, false, result.Message),
                _ => new Processed(BucketParked, new ImplementResult(id, ImplementOutcome.Failed, result.Message), null, false, result.Message),
            };
        }

        // Writes the stage of this task's slot. A failing state write never stops the task.
        void Stage(string stage, int? attempt = null)
        {
            if (attempt is { } number)
            {
                _attempts[id] = number;
            }

            ReportStage(id, stage);
        }

        bool AutopilotMode(PoolConfig config) =>
            PoolSettingsResolver.Resolve(config, _options.State?.Override(), _options.State?.AutopilotMode()).AnswerHumanQuestions?.Value == true;

        // Autopilot mode: when the task needed a file the agents cannot write, the park says so first, because that
        // is what a person can act on.
        async Task<string> NameBlockedFilesAsync(IPoolTasks tasks, PoolConfig config, string reason)
        {
            if (!AutopilotMode(config))
            {
                return reason;
            }

            ParkEvidence? evidence;
            try
            {
                evidence = await tasks.ParkEvidenceAsync(id, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return reason;
            }

            if (evidence is not { Blocked.Count: > 0 } || _options.State is not { } store)
            {
                return reason;
            }

            store.SetParkReview(id, store.ParkReview(id) with { Blocked = [.. evidence.Blocked.Select(b => b.ToString())] });
            return ParkTexts.Blocked(evidence.Blocked, reason);
        }

        // In Autopilot mode a task triage calls already done is not put to the master as a question: it is parked,
        // and the re-check of parked tasks verifies it. Null otherwise.
        Processed? AlreadyDonePark(PoolTriage triage, PoolConfig config) =>
            triage is { State: PoolTriageState.NeedsHuman, AlreadyDone: true } && AutopilotMode(config)
                ? NotReadyPark(null, $"{ParkTexts.AlreadyDonePrefix}: {Excerpt(triage.Detail)}", ParkCode.AlreadyDone)
                : null;

        Processed Parked(ImplementResult result, string? category, string reason, ParkCode code)
        {
            _options.State?.Park(id, category, reason, _options.Clock.GetUtcNow(), code);
            return new Processed(BucketParked, result, null, false, reason + ((category is not null) ? $" ({category})" : string.Empty));
        }

        // Task 907: triages a task again that the triage step refused because its text changed. Null when the new triage is
        // agent-ready (the caller runs the task again). A needs-human result is parked as the question it is; when the
        // cap or the agent-run budget says no, the task waits for a person (cap) or stays queued (budget).
        async Task<Processed?> RetriageStaleAsync(ImplementResult stale, IPoolTasks tasks)
        {
            var now = _options.Clock.GetUtcNow();
            var cap = Math.Max(0, _options.StaleRetriageMax?.Invoke() ?? TriageConfig.DefaultAutoRetriageMax);
            if ((_options.State?.AgentRunsInLastDay(now, StaleRetriageKind) ?? 0) >= cap)
            {
                var capped = $"The text of the task changed since it was triaged, and the pool triaged it again {cap} time(s) in 24 hours already (triage.autoRetriageMax). Triage it again by hand.";
                return Parked(stale, null, capped, ParkCode.StaleTriage);
            }

            if (TriageHolderPark() is { } busy)
            {
                return busy;
            }

            // The triage-ahead step may have triaged the edited text between the refusal and now (or still does): wait for
            // it and use its stored result, so the text is not triaged twice.
            await aheadWait(id).ConfigureAwait(false);
            var triage = await tasks.TriageStateAsync(id, ct).ConfigureAwait(false);
            if (triage.State == PoolTriageState.Missing)
            {
                if (reserve(id, StaleRetriageKind) is { } problem)
                {
                    return new Processed(BucketStopped, null, problem, true);
                }

                triage = await tasks.RetriageAsync(id, ct).ConfigureAwait(false);
            }

            if (triage.State == PoolTriageState.Missing && HostFailures.IsText(triage.Detail))
            {
                throw new HostFailureException(triage.Detail);
            }

            if (triage.State == PoolTriageState.Missing)
            {
                return InfrastructurePause(triage.Detail, _options.Config())
                    ?? Parked(stale, null, $"The text of the task changed since it was triaged, and triaging it again failed: {Excerpt(triage.Detail)}", ParkCode.StaleTriage);
            }

            if (triage.State == PoolTriageState.AgentReady)
            {
                return null;
            }

            // Needs-human: the question is what the Inbox shows, not the stale-triage parking.
            if (AlreadyDonePark(triage, _options.Config()) is { } done)
            {
                return done;
            }

            var question = $"Triage marked the task needs-human: {Excerpt(triage.Detail)}";
            return NotReadyPark(null, question, ParkCodes.ForNotReadyText(question));
        }

        // Makes the task ready to implement: reads the stored triage, triages when there is none, lets the pool
        // master answer a needs-human question and triages again. Null when the task is agent-ready.
        async Task<Processed?> PrepareAsync(IPoolMaster? master, PoolConfig config, IPoolTasks tasks)
        {
            // A background triage of this task may be running: wait for it, so the task is not triaged twice.
            await aheadWait(id).ConfigureAwait(false);
            var triage = await tasks.TriageStateAsync(id, ct).ConfigureAwait(false);
            if (triage.State == PoolTriageState.Missing)
            {
                if (TriageHolderPark() is { } busy)
                {
                    return busy;
                }

                if (reserve(id, "triage") is { } problem)
                {
                    return new Processed(BucketStopped, null, problem, true);
                }

                triage = await tasks.RetriageAsync(id, ct).ConfigureAwait(false);

                // Task 745: a triage run that gave no result is asked again after a pause, unless the agent cannot run at all.
                for (var retry = 0; triage.State == PoolTriageState.Missing && !triage.BranchMoved && InfrastructureErrors.Classify(triage.Detail) is null
                    && retry < config.OnFailure.PolicyFor(StepFailureKind.HelperFailure).Retries; retry++)
                {
                    await WaitAsync(FreeWait(StepFailureKind.HelperFailure, retry), ct).ConfigureAwait(false);
                    if (reserve(id, "triage") is { } again)
                    {
                        return new Processed(BucketStopped, null, again, true);
                    }

                    triage = await tasks.RetriageAsync(id, ct).ConfigureAwait(false);
                }

                // The triage ran, but the branch moved meanwhile: the result is stale for that reason only. Triage is
                // cheap, so run it again, a fixed number of times, each run taken from the budget.
                for (var moved = 0; triage.State == PoolTriageState.Missing && triage.BranchMoved && moved < MaxMovedBranchRetriages; moved++)
                {
                    if (reserve(id, "triage") is { } again)
                    {
                        return new Processed(BucketStopped, null, again, true);
                    }

                    triage = await tasks.RetriageAsync(id, ct).ConfigureAwait(false);
                }

                if (triage.State == PoolTriageState.Missing && triage.BranchMoved)
                {
                    var kept = $"The task could not be triaged: the branch kept moving, and the triage went stale {MaxMovedBranchRetriages + 1} times. {triage.Detail}";
                    return NotReadyPark(null, kept, ParkCodes.ForNotReadyText(kept));
                }

                if (triage.State == PoolTriageState.Missing && HostFailures.IsText(triage.Detail))
                {
                    throw new HostFailureException(triage.Detail);
                }

                if (triage.State == PoolTriageState.Missing)
                {
                    return InfrastructurePause(triage.Detail, config)
                        ?? NotReadyPark(null, $"The task could not be triaged: {Excerpt(triage.Detail)}", ParkCodes.ForNotReadyText($"The task could not be triaged: {Excerpt(triage.Detail)}"));
                }
            }

            if (triage.State == PoolTriageState.AgentReady)
            {
                return null;
            }

            if (master is null)
            {
                // Task 928: no pool master to answer the question. The task goes to "Needs a person" as before, but only
                // after it was triaged, and no implementer run is reserved for it.
                return new Processed(BucketNeedsHuman, new ImplementResult(id, ImplementOutcome.NotReady, $"Triage marked {id} as needs-human: {triage.Detail}"), null, false);
            }

            if (AlreadyDonePark(triage, config) is { } done)
            {
                return done;
            }

            // The master already answered this task as often as it may and triage kept asking: a third answer would
            // not unblock it either, so it waits for a person without one.
            if (_options.State?.MasterAnswersLeftOpen(id) is { } answered && answered >= ParkTexts.MaxMasterAnswers)
            {
                return NotReadyPark(null, ParkTexts.MasterStopped(answered, triage.Label, Excerpt(triage.Detail)), ParkCode.MasterStopped);
            }

            // Triage asks again what the master already answered for this task (a put-back clears the counter above, the
            // stored decisions stay): do not ask the master in a loop, a person decides (ADR 0062).
            if (_options.State is { } known
                && TriageRepeat.Answered(id, triage.Detail, known.Decisions()) is var earlier && earlier > 0
                && !CarriesOver(id, triage))
            {
                return NotReadyPark(null, ParkTexts.TriageAskedAgain(earlier, Excerpt(triage.Detail)), ParkCode.MasterStopped);
            }

            var info = await tasks.DescribeAsync(id, ct).ConfigureAwait(false);
            AnswerVerdict verdict;
            IReadOnlyList<string> askedOptions;
            int? askedRecommended;
            try
            {
                var parsed = Autopilot.Core.Tasks.TriageQuestion.Resolve(triage.Detail, triage.Options, triage.Recommended);
                askedOptions = parsed.Options;
                askedRecommended = parsed.Recommended is { } zeroBased ? zeroBased + 1 : null;
                verdict = await AnswerAsync(id, info, triage.Detail, parsed.Options, parsed.Recommended is { } zero ? zero + 1 : null, master, config, reserve, decisions, decisionLimit, tasks, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                var cannot = $"Triage marked the task needs-human, and it cannot be answered: {ex.Message}";
                return NotReadyPark(null, cannot, ParkCodes.ForNotReadyText(cannot));
            }

            if (verdict.Stop is { } stop)
            {
                return new Processed(BucketStopped, null, stop, true);
            }

            if (verdict.Held is { } limitHeld)
            {
                return new Processed(BucketHeld, null, null, true, limitHeld);
            }

            if (verdict.Down is { } down && InfrastructurePause(down, config) is { } masterDown)
            {
                return masterDown;
            }

            if (verdict.HelperDown is { } helperDown)
            {
                return HelperDown(helperDown, config);
            }

            if (verdict.Park is { } park)
            {
                return NotReadyPark(verdict.Category, park, verdict.Code ?? ParkCode.AlwaysHuman);
            }

            if (TriageHolderPark() is { } held)
            {
                // Someone else triages it now: use what is stored, if it is good.
                triage = await tasks.TriageStateAsync(id, ct).ConfigureAwait(false);
                return triage.State == PoolTriageState.AgentReady ? null : held;
            }

            if (reserve(id, "triage") is { } budget)
            {
                return new Processed(BucketStopped, null, budget, true);
            }

            triage = await tasks.RetriageAsync(id, ct).ConfigureAwait(false);
            if (triage.State == PoolTriageState.AgentReady)
            {
                _options.State?.ClearMasterAnswers(id);
                return null;
            }

            if (AlreadyDonePark(triage, config) is { } doneAfter)
            {
                return doneAfter;
            }

            // Autopilot mode: the master's answer did not settle it, so the question's safe default is recorded as an assumption
            // and the task goes on instead of parking (ADR 0036).
            if (await ApplyDefaultAsync(triage, info, askedOptions, askedRecommended, verdict.Category, config, decisions, tasks).ConfigureAwait(false))
            {
                _options.State?.ClearMasterAnswers(id);
                return null;
            }

            // Each answer that leaves the task needs-human counts; at the cap the park says the master stops here.
            var leftOpen = _options.State?.CountMasterAnswerLeftOpen(id) ?? 1;
            var stopped = leftOpen >= ParkTexts.MaxMasterAnswers;
            var stillText = stopped
                ? ParkTexts.MasterStopped(leftOpen, triage.Label, Excerpt(triage.Detail))
                : $"{ParkTexts.StillNotReadyPrefix} Triage says {triage.Label}: {Excerpt(triage.Detail)}";
            return NotReadyPark(verdict.Category, stillText, stopped ? ParkCode.MasterStopped : ParkCodes.ForNotReadyText(stillText));
        }

        // Task 844: true when the question repeats an earlier decision by the meaning of its options, so AnswerAsync carries it
        // over instead of the repeat park.
        bool CarriesOver(string taskId, PoolTriage again)
        {
            try
            {
                var parsed = Autopilot.Core.Tasks.TriageQuestion.Resolve(again.Detail, again.Options, again.Recommended);
                return CarryOver(taskId, again.Detail, parsed.Options) is not null;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        // When a live process (the web UI) holds the triage lock of this task, the pool does not triage it: it parks
        // the task as waiting and names the holder. Null when nobody triages it.
        Processed? TriageHolderPark() =>
            _options.TaskLock?.TriageHolder(projectKey, id) is { } holder
                ? NotReadyPark(null, $"Waiting: the triage of this task is running in {holder.Owner} (process {holder.Pid}) and no stored result exists yet. Run the pool again when it has finished.", ParkCode.TriageElsewhere)
                : null;

        // Autopilot mode only. True when the question's default option was written into the task as an assumption and a
        // self-answered decision with Undo was stored; false (and nothing written) for every exemption: a category that is
        // always a person's, a question about security or authentication, a task that touches a risk path.
        async Task<bool> ApplyDefaultAsync(PoolTriage again, PoolTaskInfo? before, IReadOnlyList<string> askedOptions, int? askedRecommended,
            string? category, PoolConfig config, List<PoolDecision> decisions, IPoolTasks tasks)
        {
            var settings = PoolSettingsResolver.Resolve(config, _options.State?.Override(), _options.State?.AutopilotMode());
            if (settings.AnswerHumanQuestions?.Value != true)
            {
                return false;
            }

            // The question as the second triage asks it; the first one when it lists no options.
            var options = askedOptions;
            var recommended = askedRecommended;
            try
            {
                var parsed = Autopilot.Core.Tasks.TriageQuestion.Resolve(again.Detail, again.Options, again.Recommended);
                if (parsed.Options.Count > 0 && parsed.Recommended is { } zero)
                {
                    options = parsed.Options;
                    recommended = zero + 1;
                }
            }
            catch (InvalidOperationException)
            {
                // Keep the first question.
            }

            if (recommended is not { } option || option < 1 || option > options.Count)
            {
                return false;
            }

            var info = await tasks.DescribeAsync(id, ct).ConfigureAwait(false) ?? before;
            IReadOnlyList<string> person = [.. PoolCategories.All, .. config.AlwaysAsk, .. settings.StayHuman?.Value ?? config.Master.StayHuman];
            if ((category is not null && person.Contains(category, StringComparer.OrdinalIgnoreCase))
                || (info?.Topic is { } topic && person.Contains(topic, StringComparer.OrdinalIgnoreCase)))
            {
                return false;
            }

            var text = $"{info?.Title}\n{info?.Body}\n{again.Detail}\n{string.Join('\n', options)}";
            var writePaths = info is { PathSource: not PathSource.Project } ? info.Paths : [];
            if (MasterGuard.IsSecurityOrAuth(text) || MasterGuard.TouchesRiskPath(writePaths, _options.RiskPaths?.Invoke() ?? []))
            {
                return false;
            }

            const string why = "The master's answer did not settle the question, so the question's safe default was applied (Autopilot mode).";
            await tasks.AnswerAsync(id, MasterGuard.AssumedLine(option, options, why), ct).ConfigureAwait(false);
            await tasks.AcceptAssumptionAsync(id, $"Ready by an assumption: option {option}.", ct).ConfigureAwait(false);
            lock (decisions)
            {
                decisions.Add(Store(id, DecisionKinds.Answer, again.Detail, $"option {option} — {options[option - 1].Trim().ReplaceLineEndings(" ")}", why,
                    category ?? PoolCategories.Other, selfAnsweredForHuman: true));
            }

            return true;
        }

        Processed NotReadyPark(string? category, string reason, ParkCode code) =>
            Parked(new ImplementResult(id, ImplementOutcome.NotReady, reason), category, reason, code);

        // A usage limit or a lost sign-in is not the task's fault, whichever agent (triage, implementer, master) met
        // it: the task stays queued, no retry is used, and the pool pauses until the reset time in the message (or
        // the configured minutes). Null when the message is not an infrastructure error.
        // The kind of the failing run, when it reached here, decides first; a null kind falls back to the text check.
        Processed? InfrastructurePause(string? message, PoolConfig config, AgentFailureKind? kind = null)
        {
            if (InfrastructureErrors.ClassifyKind(kind, message) is not { } reason)
            {
                return null;
            }

            // ADR 0074: with sign-ins, the pool pauses only when every one is out. Another usable one takes the task.
            if (RetryOnAnotherSignIn(id, message, kind))
            {
                throw new SignInRetryException(message ?? reason);
            }

            var resetAt = kind == AgentFailureKind.UsageLimit || UsageLimit.IsUsageLimit(message) ? UsageLimit.ParseResetTime(message, _options.Clock) : null;
            if (InfrastructureErrors.IsAccountProblem(reason) && _options.SignIns is { HasConfigured: true } rotation && rotation.EarliestReset() is { } earliest)
            {
                // Every sign-in is out and at least one comes back at a reset time: the pause and the scheduled restart go to the earliest.
                return Pause(id, UsageLimit.Reason, config, earliest);
            }

            return Pause(id, reason, config, resetAt);
        }

        // Task 745: the pool master gave no answer on any try. Not the task's fault: the pool pauses as for infrastructure
        // (helperFailure's waitMinutes), at most maxHelperPauses times in a row for this task; one more parks the task with
        // the HelperFailed code, which the re-check puts back.
        Processed HelperDown(string reason, PoolConfig config)
        {
            var pauses = _options.State?.CountHelperPause(id) ?? 1;
            if (pauses > config.OnFailure.MaxHelperPauses)
            {
                _options.State?.ClearHelperPauses(id);
                var park = $"The pool master gave no answer, also after {pauses - 1} pause(s) in a row for this task: {reason} It can be tried again.";
                return Parked(new ImplementResult(id, ImplementOutcome.Failed, park), null, park, ParkCode.HelperFailed);
            }

            var retryAt = _options.Clock.GetUtcNow().AddMinutes(config.OnFailure.PolicyFor(StepFailureKind.HelperFailure).WaitMinutes);
            return Pause(id, $"The pool master gave no answer (pause {pauses} of {config.OnFailure.MaxHelperPauses} for task {id}): {reason}", config, retryAt);
        }

        Processed Pause(string taskId, string reason, PoolConfig config, DateTimeOffset? resetAt = null)
        {
            var now = _options.Clock.GetUtcNow();
            var retryAt = resetAt ?? now.AddMinutes(config.OnFailure.PolicyFor(StepFailures.ForPause(reason)).WaitMinutes);
            var length = PoolPause.Length(retryAt, now, _options.Clock.LocalTimeZone);
            if (unattended)
            {
                _options.State?.Pause(reason, retryAt, now);
                record(reason.StartsWith(BudgetPausePrefix, StringComparison.Ordinal) ? PoolRunEvent.PauseBudget : PoolRunEvent.PauseInfrastructure, null, $"{reason} Paused {length}.");
            }

            var message = unattended ? $"Stopped at {taskId}: {reason} The pool is paused {length}." : $"Stopped at {taskId}: {reason}";
            return new Processed(BucketStopped, null, message, true, reason, Paused: unattended);
        }
    }
}
