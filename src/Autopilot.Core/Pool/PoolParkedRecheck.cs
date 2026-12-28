using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;

namespace Autopilot.Core.Pool;

/// <summary>
/// Autopilot mode: the pool looks at the parked tasks again (after a park, after a merge into the integration branch
/// and at each self-check) and puts back a task whose cause is gone. The first two rules are plain code over the park
/// reason and the pool's facts. The last two use one master run each, and code checks what the master says. Every
/// agent run counts against the same budget.
/// <list type="bullet">
/// <item>Not ready, or waiting for a task: a depends-on task or a task named in the reason merged since the park,
/// so the task is triaged again and goes back to the pool.</item>
/// <item>An infrastructure error (worktree setup, git lock, usage limit): put back once, after the pool pause has ended.
/// A held lock or a failed helper run (task 745) is put back after each park instead, within the daily cap.</item>
/// <item>Used-up retries: files the agents cannot write are named in the park reason, and the task waits; once they
/// can be written it gets one attempt. Otherwise the master reviews the failure, and the task gets one attempt when
/// <see cref="ParkReviewGuard"/> agrees. One such attempt per task, until a person puts it back.</item>
/// <item>Already done: the master proves each acceptance criterion and code checks the proof. When every criterion is
/// proven, the master closes the task with the evidence in a comment (<see cref="AlreadyDoneClose"/>; ADR 0113), unless
/// it is labelled person or security or touches a risk path. Otherwise the task stays parked; a person closes it or says what is missing.</item>
/// <item>Everything else (stayHuman and always-ask categories, secrets, paid work, a master that was unsure, a
/// defect in Autopilot, a change on a risk path) stays for a person.</item>
/// </list>
/// Each put-back is a <see cref="DecisionKinds.PutBack"/> decision that a person can undo, and a task is put back at
/// most <see cref="MaxPutBacksPerDay"/> times in one (local) day.
/// </summary>
public sealed partial class PoolParkedRecheck(
    PoolStateStore state,
    PoolService pool,
    IPoolTasks tasks,
    Func<PoolConfig> config,
    TimeProvider clock,
    IPoolMaster? master = null,
    Func<IReadOnlyList<string>>? riskPaths = null)
{
    /// <summary>The answer of the one extra attempt after used-up retries.</summary>
    public const string ExtraAttemptAnswer = "Put back for one more attempt. If it fails again, it waits for you.";

    /// <summary>How the note of the extra attempt starts in the task text.</summary>
    public const string NotePrefix = "Notes for the next attempt (pool master): ";

    /// <summary>A task is put back at most this many times in one day.</summary>
    public const int MaxPutBacksPerDay = 2;

    /// <summary>The answer of a put-back after a dependency merged.</summary>
    public const string DependencyAnswer = "Put back and triaged again: the task it waited for has merged.";

    /// <summary>
    /// The answer of a put-back of a dependent whose root has merged (task 746). It is code, not a decision: it counts
    /// against neither <see cref="MaxPutBacksPerDay"/> nor the master's decision limit.
    /// </summary>
    public const string RootMergedAnswer = "Put back: the task it waited for has merged.";

    /// <summary>The answer of a put-back after an infrastructure error.</summary>
    public const string InfrastructureAnswer = "Put back once: the infrastructure error is over and the pool is not paused.";

    /// <summary>The answer of a put-back after a held lock or a failed helper run, which may come again after each park (task 745).</summary>
    public const string TransientAnswer = "Put back: the passing error is over and the pool is not paused.";

    /// <summary>The answer of a put-back of a task whose time budget ended on idle time (task 817).</summary>
    public const string UnderBudgetAnswer = "Put back: its active time is under the budget.";

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// How long an infrastructure park waits before its one extra try when no pool pause came with it.
    /// </summary>
    public static readonly TimeSpan MinInfrastructureWait = TimeSpan.FromMinutes(30);

    /// <summary>Why a parked task may come back, or null when it stays for a person.</summary>
    public enum Cause
    {
        NotReady,
        Infrastructure,
        UsedUpRetries,
        AlreadyDone,
    }

    /// <summary>
    /// What kind of park this is, from its category and reason. Null when the task stays for a person.
    /// <paramref name="stayHuman"/> and <paramref name="alwaysAsk"/> are the categories a person decides.
    /// </summary>
    public static Cause? Classify(ParkedTask parked, IReadOnlyList<string> stayHuman, IReadOnlyList<string> alwaysAsk)
    {
        ArgumentNullException.ThrowIfNull(parked);
        if (parked.Category is { } category && !string.Equals(category, PoolCategories.Other, StringComparison.OrdinalIgnoreCase)
            && (stayHuman.Contains(category, StringComparer.OrdinalIgnoreCase) || alwaysAsk.Contains(category, StringComparer.OrdinalIgnoreCase)))
        {
            return null;
        }

        // The safety net stays a check of the words. What kind of park it is comes from its code and the property
        // table; a row written before the code column has none, and gets one from ParkCodes.Infer.
        if (MasterGuard.SafetyNet(ParkTexts.Original(parked.Reason), [], PoolCategories.All) is not null)
        {
            return null;
        }

        return ParkCodes.CodeOf(parked) is { } known ? ParkCodes.Of(known).Recheck : null;
    }

    /// <summary>Task ids a park reason names: "task 565", "tasks 12 and 13", "#565".</summary>
    public static IReadOnlyList<string> NamedTasks(string reason)
    {
        var ids = new List<string>();
        foreach (Match match in NamedTask().Matches(reason ?? string.Empty))
        {
            foreach (Capture capture in match.Groups["id"].Captures)
            {
                if (!ids.Contains(capture.Value, StringComparer.Ordinal))
                {
                    ids.Add(capture.Value);
                }
            }
        }

        return ids;
    }

    /// <summary>
    /// Looks at the parked tasks one at a time and puts back the ones whose cause is gone. Does nothing unless
    /// Autopilot mode answers questions. <paramref name="mergedSince"/> tells whether a task merged after a time;
    /// <paramref name="reserve"/> counts an agent run against the budget (null when allowed, else why not);
    /// <paramref name="decisionLimit"/> holds the master's sliding decision window (task 747): each master run counts
    /// one decision, a put-back by code counts none. At the limit the parks that need the master wait for the next
    /// re-check; the others are still looked at.
    /// <paramref name="putBack"/>, when given, hears of each put-back at once, just before the task is added to the pool.
    /// Returns the decisions made, in order; their tasks are back in the pool.
    /// </summary>
    public async Task<IReadOnlyList<PoolDecision>> RunAsync(
        Func<string, DateTimeOffset, bool> mergedSince,
        Func<string?, string, string?> reserve,
        PoolDecisionLimit decisionLimit,
        CancellationToken ct,
        Action<PoolDecision>? putBack = null)
    {
        ArgumentNullException.ThrowIfNull(mergedSince);
        ArgumentNullException.ThrowIfNull(reserve);
        ArgumentNullException.ThrowIfNull(decisionLimit);
        var settings = config();
        var resolved = PoolSettingsResolver.Resolve(settings, state.Override(), state.AutopilotMode());
        if (resolved.AnswerHumanQuestions?.Value != true)
        {
            return [];
        }

        IReadOnlyList<string> stayHuman = resolved.StayHuman?.Value ?? settings.Master.StayHuman;
        var made = new List<PoolDecision>();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Counts a master run against the decision window and the budget. False at the decision limit skips the park
            // (limitHit); false for the budget ends this re-check.
            var limitHit = false;
            bool MayAskMaster(string id)
            {
                if (!decisionLimit.TryReserve())
                {
                    limitHit = true;
                    return false;
                }

                if (reserve(id, "master") is not null)
                {
                    decisionLimit.Unused();
                    return false;
                }

                return true;
            }

            // After the master run: a decision only when the master really ran.
            void Asked(string id, bool decided)
            {
                if (decided)
                {
                    decisionLimit.Made(id);
                }
                else
                {
                    decisionLimit.Unused();
                }
            }

            // The decision limit only skips the parks that need the master; the budget ends the re-check.
            bool Ends()
            {
                var ends = !limitHit;
                limitHit = false;
                return ends;
            }

            foreach (var parked in state.Parked())
            {
                ct.ThrowIfCancellationRequested();
                var review = state.ParkReview(parked.WorkItemId);
                if (review.Held)
                {
                    continue;
                }

                // Task 748: a task whose budget is used up is never put back as it is; the master chooses its final outcome once.
                var classified = Classify(parked, stayHuman, settings.AlwaysAsk);
                var use = TaskBudget.Of(state, settings.Budget, parked.WorkItemId, clock.GetUtcNow());
                // ADR 0051: a task that only waits for its merge runs no agent again, so a used-up budget does not end it.
                var mergeWaits = ParkCodes.CodeOf(parked) == ParkCode.MergeWaiting;
                // Task 861: a task the integration branch already holds is never put back, nor split or rewritten at a
                // budget end. The "already done" check only adds evidence to the park, so it still runs.
                var mightPutBack = (classified is { } kind && kind != Cause.AlreadyDone) || ParkCodes.CodeOf(parked) is ParkCode.Budget or ParkCode.BudgetPending;
                if (mightPutBack && await IntegratedAsync(parked.WorkItemId, ct).ConfigureAwait(false))
                {
                    continue;
                }

                // Task 817: a budget end for time alone whose active time is under the cap (idle time was counted then).
                if (EndedOnIdleTime(parked, use, stayHuman, settings.AlwaysAsk))
                {
                    if (PutBacksToday(parked.WorkItemId) < MaxPutBacksPerDay)
                    {
                        made.Add(PutBackUnderBudget(parked, use, putBack));
                    }

                    continue;
                }

                if (ParkCodes.CodeOf(parked) == ParkCode.BudgetPending || (classified is { } putsBack && putsBack != Cause.AlreadyDone && use.UsedUp && !mergeWaits))
                {
                    var end = new TaskBudgetEnd(state, pool, tasks, master, config, clock);
                    var ended = await end.DecideAsync(parked.WorkItemId, use, parked.Category, MayAskMaster, Asked, ct).ConfigureAwait(false);
                    if (ended.Decision is { } budgetDecision)
                    {
                        made.Add(budgetDecision);
                        if (ended.Outcome == BudgetOutcomes.Rewrite)
                        {
                            // The rewritten task is back in the pool with a fresh budget: the caller hears of it like a put-back.
                            putBack?.Invoke(budgetDecision);
                        }
                    }
                    else if (Ends())
                    {
                        break;
                    }

                    continue;
                }

                if (classified is not { } cause)
                {
                    continue;
                }

                if (cause == Cause.AlreadyDone)
                {
                    if (!await CheckDoneAsync(parked, review, MayAskMaster, Asked, reserve, ct).ConfigureAwait(false) && Ends())
                    {
                        break;
                    }

                    continue;
                }

                // Task 746: a dependent parked behind its root comes back by code when the root merges, outside the caps.
                var behindRoot = ParkCodes.CodeOf(parked) == ParkCode.DependencyParked;
                if (!behindRoot && PutBacksToday(parked.WorkItemId) >= MaxPutBacksPerDay)
                {
                    continue;
                }

                ExtraAttempt? extra = null;
                string? why;
                if (cause == Cause.UsedUpRetries)
                {
                    var (attempt, goOn) = await UsedUpAsync(parked, review, MayAskMaster, Asked, ct).ConfigureAwait(false);
                    if (!goOn)
                    {
                        if (Ends())
                        {
                            break;
                        }

                        continue;
                    }

                    extra = attempt;
                    why = attempt?.Why;
                }
                else
                {
                    why = cause == Cause.Infrastructure
                        ? InfrastructureGone(parked)
                        : await DependencyGoneAsync(parked, mergedSince, ct).ConfigureAwait(false);
                }

                if (why is null)
                {
                    continue;
                }

                // A put-back by code is not a master decision (task 747): it counts nothing against the decision window.
                if (cause == Cause.NotReady)
                {
                    if (reserve(parked.WorkItemId, "triage") is not null)
                    {
                        break;
                    }

                    try
                    {
                        await tasks.RetriageAsync(parked.WorkItemId, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // The task's own run triages it and reports what is wrong.
                    }
                }

                var failures = state.Failures(parked.WorkItemId);
                if (extra is not null)
                {
                    try
                    {
                        // As before any retry: the failed attempt makes room, then the notes reach the task.
                        await tasks.PrepareRetryAsync(parked.WorkItemId, ct).ConfigureAwait(false);
                        if (extra.Note is { } note)
                        {
                            await tasks.AnswerAsync(parked.WorkItemId, note, ct).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        state.Park(parked.WorkItemId, parked.Category, ParkTexts.Stays($"One more attempt could not be prepared: {ex.Message}", parked.Reason), parked.ParkedAt, ParkCode.StaysForYou);
                        continue;
                    }
                }

                state.RemoveParked(parked.WorkItemId);
                // A held lock or a failed helper run is not the task's fault, and gives no fresh set of retries either: the count stays.
                var everyPark = cause == Cause.Infrastructure && EveryPark(parked);
                if (extra is null && !everyPark)
                {
                    state.ClearFailures(parked.WorkItemId);
                }
                else if (extra is not null)
                {
                    // One attempt, not a new set of retries: the next failure parks the task again.
                    state.SetFailures(parked.WorkItemId, settings.OnFailure.HighestRetries(), clock.GetUtcNow());
                    state.SetParkReview(parked.WorkItemId, state.ParkReview(parked.WorkItemId) with { ExtraAttemptUsed = true, Blocked = [] });
                }

                var answer = cause switch
                {
                    Cause.Infrastructure => everyPark ? TransientAnswer : InfrastructureAnswer,
                    Cause.UsedUpRetries => ExtraAttemptAnswer,
                    _ => behindRoot ? RootMergedAnswer : DependencyAnswer,
                };
                var decision = state.AddDecision(parked.WorkItemId, DecisionKinds.PutBack, SelfAnsweredAudit.ParkedPrefix + parked.Reason, answer, why, null, clock.GetUtcNow());
                state.SetPutBackUndo(decision.Id, new PutBackUndo(parked.Category, parked.Reason, failures, extra?.Note, ParkCodes.CodeOf(parked) is { } kept ? ParkCodes.Name(kept) : null));
                made.Add(decision);

                // The caller hears of the put-back before the task is in the queue, so it never sees the task run first.
                putBack?.Invoke(decision);
                pool.Add(parked.WorkItemId);
            }
        }
        finally
        {
            _gate.Release();
        }

        return made;
    }

    // When git cannot say, the task is treated as not merged: the pool asks again before any agent runs.
    private async Task<bool> IntegratedAsync(string id, CancellationToken ct)
    {
        try
        {
            return await tasks.IntegratedAsync(id, ct).ConfigureAwait(false) is not null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static bool EndedOnIdleTime(ParkedTask parked, TaskBudgetUse use, IReadOnlyList<string> stayHuman, IReadOnlyList<string> alwaysAsk) =>
        ParkCodes.CodeOf(parked) is ParkCode.Budget or ParkCode.BudgetPending
        && !use.UsedUp
        && parked.Reason.Contains(TaskBudgetUse.TimeOnlyEnd, StringComparison.Ordinal)
        && !(parked.Category is { } category && !string.Equals(category, PoolCategories.Other, StringComparison.OrdinalIgnoreCase)
            && (stayHuman.Contains(category, StringComparer.OrdinalIgnoreCase) || alwaysAsk.Contains(category, StringComparer.OrdinalIgnoreCase)));

    private PoolDecision PutBackUnderBudget(ParkedTask parked, TaskBudgetUse use, Action<PoolDecision>? putBack)
    {
        var failures = state.Failures(parked.WorkItemId);
        state.RemoveParked(parked.WorkItemId);
        var decision = state.AddDecision(parked.WorkItemId, DecisionKinds.PutBack, SelfAnsweredAudit.ParkedPrefix + parked.Reason, UnderBudgetAnswer,
            $"Its time budget ended with idle time counted; with active time only it has used {use.Text}.", null, clock.GetUtcNow());
        state.SetPutBackUndo(decision.Id, new PutBackUndo(parked.Category, parked.Reason, failures, null, ParkCodes.CodeOf(parked) is { } kept ? ParkCodes.Name(kept) : null));
        putBack?.Invoke(decision);
        pool.Add(parked.WorkItemId);
        return decision;
    }

    private sealed record ExtraAttempt(string Why, string? Note, bool Reviewed);

    // A used-up task: name the files the agents cannot write, or give the one attempt once they can, or let the master
    // review the failure. GoOn is false when the budget, the decision cap or the master itself stops the re-check.
    private async Task<(ExtraAttempt? Attempt, bool GoOn)> UsedUpAsync(ParkedTask parked, ParkReviewState review, Func<string, bool> mayAskMaster, Action<string, bool> asked, CancellationToken ct)
    {
        var id = parked.WorkItemId;
        var reviewed = review.ReviewedParkedAt == parked.ParkedAt;
        if (reviewed && review.Blocked.Count == 0)
        {
            return (null, true);
        }

        ParkEvidence? evidence;
        try
        {
            evidence = await tasks.ParkEvidenceAsync(id, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, true);
        }

        if (evidence is null)
        {
            return (null, true);
        }

        if (evidence.Blocked.Count > 0)
        {
            var reason = ParkTexts.Blocked(evidence.Blocked, parked.Reason);
            if (reason != parked.Reason)
            {
                state.Park(id, parked.Category, reason, parked.ParkedAt, ParkCode.BlockedFiles);
            }

            state.SetParkReview(id, review with { Blocked = [.. evidence.Blocked.Select(b => b.ToString())] });
            return (null, true);
        }

        if (review.ExtraAttemptUsed)
        {
            return (null, true);
        }

        if (review.Blocked.Count > 0)
        {
            return (new ExtraAttempt($"What the agents could not change before is allowed now: {string.Join(", ", review.Blocked)}.", null, false), true);
        }

        if (master is null)
        {
            return (null, true);
        }

        void Stays(string line)
        {
            state.Park(id, parked.Category, ParkTexts.Stays(line, parked.Reason), parked.ParkedAt, ParkCode.StaysForYou);
            state.SetParkReview(id, review with { ReviewedParkedAt = parked.ParkedAt });
        }

        if (evidence.HighRisk)
        {
            Stays("The change touches a risk path.");
            return (null, true);
        }

        if (!mayAskMaster(id))
        {
            return (null, false);
        }

        ParkReview said;
        try
        {
            var info = await tasks.DescribeAsync(id, ct).ConfigureAwait(false);
            said = await master.ReviewParkAsync(new ParkReviewQuestion(id, info?.Title ?? id, info?.Body ?? string.Empty, ParkTexts.Original(parked.Reason), evidence), ct).ConfigureAwait(false);
        }
        catch
        {
            asked(id, false);
            throw;
        }

        asked(id, !(said.Failure is { } ran && InfrastructureErrors.Classify(ran) is not null));
        if (said.Failure is { } failure && InfrastructureErrors.Classify(failure) is not null)
        {
            // The master could not run: nothing was reviewed, so a later re-check asks again.
            return (null, false);
        }

        var outcome = ParkReviewGuard.Check(said, evidence);
        if (!outcome.Retry)
        {
            Stays(outcome.Line);
            return (null, true);
        }

        state.SetParkReview(id, review with { ReviewedParkedAt = parked.ParkedAt });
        var note = said.Verdict == ParkVerdicts.Real ? NotePrefix + said.Notes.Trim() : null;
        return (new ExtraAttempt(outcome.Line, note, true), true);
    }

    // "Already done" is checked once per park. Nothing is closed and nothing goes back to the pool: the park reason
    // gets the evidence, and a person closes the task or says what is missing. False ends this re-check.
    private async Task<bool> CheckDoneAsync(ParkedTask parked, ParkReviewState review, Func<string, bool> mayAskMaster, Action<string, bool> asked, Func<string?, string, string?> reserve, CancellationToken ct)
    {
        var id = parked.WorkItemId;
        if (master is null || review.ReviewedParkedAt == parked.ParkedAt)
        {
            return true;
        }

        var question = await tasks.DoneQuestionAsync(id, ct).ConfigureAwait(false);
        if (question is { Criteria.Count: 0 })
        {
            // A triage of an older build gave no criteria for such a task: triage once more to get them.
            if (reserve(id, "triage") is not null)
            {
                return false;
            }

            await tasks.RetriageAsync(id, ct).ConfigureAwait(false);
            question = await tasks.DoneQuestionAsync(id, ct).ConfigureAwait(false);
        }

        if (question is null)
        {
            return true;
        }

        DoneCheck check = new([]);
        if (question.Criteria.Count > 0)
        {
            if (!mayAskMaster(id))
            {
                return false;
            }

            try
            {
                check = await master.VerifyDoneAsync(question, ct).ConfigureAwait(false);
            }
            catch
            {
                asked(id, false);
                throw;
            }

            asked(id, !(check.Failure is { } ran && InfrastructureErrors.Classify(ran) is not null));
            if (check.Failure is { } failure && InfrastructureErrors.Classify(failure) is not null)
            {
                return false;
            }
        }

        DoneProof? proof;
        try
        {
            proof = await tasks.ProveDoneAsync(id, question.Criteria, check, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            proof = new DoneProof(false, [$"The proof could not be checked: {ex.Message}"]);
        }

        if (proof is null)
        {
            return true;
        }

        string? held = null;
        if (proof.AllProven)
        {
            var closed = await AlreadyDoneClose.TryCloseAsync(state, tasks, riskPaths?.Invoke() ?? [], clock, parked, question, proof, ct).ConfigureAwait(false);
            if (closed.Decision is not null)
            {
                // Closed, with the evidence in a comment and a decision a person can undo; the stale park record goes.
                state.Unpark(id);
                return true;
            }

            held = closed.Held;
        }

        var read = proof.Read is null ? string.Empty : $" Read: {proof.Read}.";
        var head = proof.AllProven
            ? $"{ParkTexts.AlreadyDonePrefix}, and every criterion was proven.{read} Close the task, or say what is missing."
            : $"{ParkTexts.AlreadyDonePrefix}, but not all of it could be proven.{read} Close the task if you know it is done, or say what is missing.";
        state.Park(id, parked.Category, head + "\n" + string.Join('\n', held is null ? proof.Lines : [.. proof.Lines, held]), parked.ParkedAt, ParkCode.AlreadyDone);
        state.SetParkReview(id, review with { ReviewedParkedAt = parked.ParkedAt, DoneProven = proof.AllProven });
        return true;
    }

    private int PutBacksToday(string id)
    {
        var zone = clock.LocalTimeZone;
        var today = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).Date;
        return state.Decisions().Count(d => d.Kind == DecisionKinds.PutBack && d.WorkItemId == id && d.Answer != RootMergedAnswer && TimeZoneInfo.ConvertTime(d.CreatedAt, zone).Date == today);
    }

    private static bool EveryPark(ParkedTask parked) => ParkCodes.CodeOf(parked) is { } code && ParkCodes.Of(code).EveryPark;

    private string? InfrastructureGone(ParkedTask parked)
    {
        var now = clock.GetUtcNow();
        var pause = state.CurrentPause();
        if (pause is not null && (PoolStateStore.IsPersonPause(pause) || pause.RetryAt is null || pause.RetryAt > now))
        {
            return null;
        }

        // The pause the park came with has ended; without one (a lock never pauses the pool) wait a while first, so
        // the one extra try is not spent while the cause is still there.
        var pauseEnded = pause?.RetryAt is { } retryAt && retryAt >= parked.ParkedAt;
        if (!pauseEnded && now - parked.ParkedAt < MinInfrastructureWait)
        {
            return null;
        }

        // A held lock or a failed helper run (task 745) comes back after each park, within the daily cap.
        if (EveryPark(parked))
        {
            return $"It was parked for a passing error ({Short(parked.Reason)}); the pool is not paused any more, so it is tried again.";
        }

        // Once: a task that was already put back after an infrastructure error waits for a person the next time.
        if (state.Decisions().Any(d => d.Kind == DecisionKinds.PutBack && d.WorkItemId == parked.WorkItemId && d.Answer == InfrastructureAnswer))
        {
            return null;
        }

        return $"It was parked for an infrastructure error ({Short(parked.Reason)}); the pool is not paused any more, so it gets one more try.";
    }

    private async Task<string?> DependencyGoneAsync(ParkedTask parked, Func<string, DateTimeOffset, bool> mergedSince, CancellationToken ct)
    {
        IReadOnlyList<string> dependsOn;
        try
        {
            dependsOn = (await tasks.DescribeAsync(parked.WorkItemId, ct).ConfigureAwait(false))?.DependsOn ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            dependsOn = [];
        }

        // A dependent parked behind its root (task 746) names the root; a root or a depends-on task that is closed counts like a merged one.
        var root = ParkCodes.CodeOf(parked) == ParkCode.DependencyParked ? ParkCodes.DependencyOf(parked.Reason) : null;
        var merged = new List<string>();
        foreach (var id in dependsOn.Concat(NamedTasks(parked.Reason)).Concat(root is null ? [] : [root])
            .Where(id => !string.Equals(id, parked.WorkItemId, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal))
        {
            if (mergedSince(id, parked.ParkedAt) || ((id == root || dependsOn.Contains(id)) && await GoneAsync(id, ct).ConfigureAwait(false)))
            {
                merged.Add(id);
            }
        }

        if (merged.Count == 0)
        {
            return null;
        }

        var named = merged.Count == 1 ? $"task {merged[0]} has" : $"tasks {string.Join(", ", merged)} have";
        return $"It was parked as not ready or waiting ({Short(parked.Reason)}); {named} merged since, so it is triaged again.";
    }

    private async Task<bool> GoneAsync(string id, CancellationToken ct)
    {
        try
        {
            return await tasks.IsGoneAsync(id, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Whether the re-check may still put this park back on its own (task 746): the dependents of such a task wait for
    /// it instead of being parked. False when it is left for a person: Autopilot mode is off, a person holds it, its kind
    /// never comes back, its one extra attempt or its one infrastructure retry is spent, or the master's review left it
    /// for a person. <see cref="ParkCode.DependencyParked"/> is not judged here: the caller follows it to its root.
    /// </summary>
    public bool MayPutBack(ParkedTask parked)
    {
        ArgumentNullException.ThrowIfNull(parked);
        var settings = config();
        var resolved = PoolSettingsResolver.Resolve(settings, state.Override(), state.AutopilotMode());
        if (resolved.AnswerHumanQuestions?.Value != true)
        {
            return false;
        }

        var review = state.ParkReview(parked.WorkItemId);
        IReadOnlyList<string> stayHuman = resolved.StayHuman?.Value ?? settings.Master.StayHuman;
        if (review.Held)
        {
            return false;
        }

        switch (Classify(parked, stayHuman, settings.AlwaysAsk))
        {
            case Cause.NotReady:
                return true;
            case Cause.Infrastructure:
                return EveryPark(parked)
                    || !state.Decisions().Any(d => d.Kind == DecisionKinds.PutBack && d.WorkItemId == parked.WorkItemId && d.Answer == InfrastructureAnswer);
            case Cause.UsedUpRetries:
                if (review.ExtraAttemptUsed || (review.ReviewedParkedAt == parked.ParkedAt && review.Blocked.Count == 0))
                {
                    return false;
                }

                return review.Blocked.Count > 0 || master is not null;
            default:
                // Already done stays parked until a person closes it; anything else is left for a person.
                return false;
        }
    }

    private static string Short(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= 200 ? line : line[..200] + "...";
    }

    [GeneratedRegex(@"(?:\btasks?\s+#?(?<id>\d+)(?:(?:\s*,\s*|\s+and\s+)#?(?<id>\d+))*)|(?:#(?<id>\d+)\b)", RegexOptions.IgnoreCase)]
    private static partial Regex NamedTask();
}
