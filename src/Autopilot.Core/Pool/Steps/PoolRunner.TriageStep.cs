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
    private async Task<StepResult> TriageAsync(TaskRunContext c)
    {
        if (_options.Tasks is not { } preparing)
        {
            return StepResult.Go(RunState.Triaged);
        }

        Stage(c, PoolStages.Triage);
        if (await PrepareAsync(c, c.Master, c.Config, preparing).ConfigureAwait(false) is { } unready)
        {
            return StepResult.Finish(unready);
        }

        return StepResult.Go(RunState.Triaged);
    }

    // Task 907: triages a task again that the triage step refused because its text changed. Null when the new triage is
    // agent-ready (the caller runs the task again). A needs-human result is parked as the question it is; when the
    // cap or the agent-run budget says no, the task waits for a person (cap) or stays queued (budget).
    private async Task<Processed?> RetriageStaleAsync(TaskRunContext c, ImplementResult stale, IPoolTasks tasks)
    {
        var now = _options.Clock.GetUtcNow();
        var cap = Math.Max(0, _options.StaleRetriageMax?.Invoke() ?? TriageConfig.DefaultAutoRetriageMax);
        if ((_options.State?.AgentRunsInLastDay(now, StaleRetriageKind) ?? 0) >= cap)
        {
            var capped = $"The text of the task changed since it was triaged, and the pool triaged it again {cap} time(s) in 24 hours already (triage.autoRetriageMax). Triage it again by hand.";
            return Parked(c, stale, null, capped, ParkCode.StaleTriage);
        }

        if (TriageHolderPark(c) is { } busy)
        {
            return busy;
        }

        // The triage-ahead step may have triaged the edited text between the refusal and now (or still does): wait for
        // it and use its stored result, so the text is not triaged twice.
        await c.AheadWait(c.Id).ConfigureAwait(false);
        var triage = await tasks.TriageStateAsync(c.Id, c.Ct).ConfigureAwait(false);
        if (triage.State == PoolTriageState.Missing)
        {
            if (c.Reserve(c.Id, StaleRetriageKind) is { } problem)
            {
                return new Processed(BucketStopped, null, problem, true);
            }

            triage = await tasks.RetriageAsync(c.Id, c.Ct).ConfigureAwait(false);
        }

        if (triage.State == PoolTriageState.Missing && HostFailures.IsText(triage.Detail))
        {
            throw new HostFailureException(triage.Detail);
        }

        if (triage.State == PoolTriageState.Missing)
        {
            return InfrastructurePause(c, triage.Detail, _options.Config())
                ?? Parked(c, stale, null, $"The text of the task changed since it was triaged, and triaging it again failed: {Excerpt(triage.Detail)}", ParkCode.StaleTriage);
        }

        if (triage.State == PoolTriageState.AgentReady)
        {
            return null;
        }

        // Needs-human: the question is what the Inbox shows, not the stale-triage parking.
        if (AlreadyDonePark(c, triage, _options.Config()) is { } done)
        {
            return done;
        }

        var question = $"Triage marked the task needs-human: {Excerpt(triage.Detail)}";
        return NotReadyPark(c, null, question, ParkCodes.ForNotReadyText(question));
    }

    // Makes the task ready to implement: reads the stored triage, triages when there is none, lets the pool
    // master answer a needs-human question and triages again. Null when the task is agent-ready.
    private async Task<Processed?> PrepareAsync(TaskRunContext c, IPoolMaster? master, PoolConfig config, IPoolTasks tasks)
    {
        // A background triage of this task may be running: wait for it, so the task is not triaged twice.
        await c.AheadWait(c.Id).ConfigureAwait(false);
        var triage = await tasks.TriageStateAsync(c.Id, c.Ct).ConfigureAwait(false);
        if (triage.State == PoolTriageState.Missing)
        {
            if (TriageHolderPark(c) is { } busy)
            {
                return busy;
            }

            if (c.Reserve(c.Id, "triage") is { } problem)
            {
                return new Processed(BucketStopped, null, problem, true);
            }

            triage = await tasks.RetriageAsync(c.Id, c.Ct).ConfigureAwait(false);

            // Task 745: a triage run that gave no result is asked again after a pause, unless the agent cannot run at all.
            for (var retry = 0; triage.State == PoolTriageState.Missing && !triage.BranchMoved && InfrastructureErrors.Classify(triage.Detail) is null
                && retry < config.OnFailure.PolicyFor(StepFailureKind.HelperFailure).Retries; retry++)
            {
                await WaitAsync(FreeWait(StepFailureKind.HelperFailure, retry), c.Ct).ConfigureAwait(false);
                if (c.Reserve(c.Id, "triage") is { } again)
                {
                    return new Processed(BucketStopped, null, again, true);
                }

                triage = await tasks.RetriageAsync(c.Id, c.Ct).ConfigureAwait(false);
            }

            // The triage ran, but the branch moved meanwhile: the result is stale for that reason only. Triage is
            // cheap, so run it again, a fixed number of times, each run taken from the budget.
            for (var moved = 0; triage.State == PoolTriageState.Missing && triage.BranchMoved && moved < MaxMovedBranchRetriages; moved++)
            {
                if (c.Reserve(c.Id, "triage") is { } again)
                {
                    return new Processed(BucketStopped, null, again, true);
                }

                triage = await tasks.RetriageAsync(c.Id, c.Ct).ConfigureAwait(false);
            }

            if (triage.State == PoolTriageState.Missing && triage.BranchMoved)
            {
                var kept = $"The task could not be triaged: the branch kept moving, and the triage went stale {MaxMovedBranchRetriages + 1} times. {triage.Detail}";
                return NotReadyPark(c, null, kept, ParkCodes.ForNotReadyText(kept));
            }

            if (triage.State == PoolTriageState.Missing && HostFailures.IsText(triage.Detail))
            {
                throw new HostFailureException(triage.Detail);
            }

            if (triage.State == PoolTriageState.Missing)
            {
                return InfrastructurePause(c, triage.Detail, config)
                    ?? NotReadyPark(c, null, $"The task could not be triaged: {Excerpt(triage.Detail)}", ParkCodes.ForNotReadyText($"The task could not be triaged: {Excerpt(triage.Detail)}"));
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
            return new Processed(BucketNeedsHuman, new ImplementResult(c.Id, ImplementOutcome.NotReady, $"Triage marked {c.Id} as needs-human: {triage.Detail}"), null, false);
        }

        if (AlreadyDonePark(c, triage, config) is { } done)
        {
            return done;
        }

        // The master already answered this task as often as it may and triage kept asking: a third answer would
        // not unblock it either, so it waits for a person without one.
        if (_options.State?.MasterAnswersLeftOpen(c.Id) is { } answered && answered >= ParkTexts.MaxMasterAnswers)
        {
            return NotReadyPark(c, null, ParkTexts.MasterStopped(answered, triage.Label, Excerpt(triage.Detail)), ParkCode.MasterStopped);
        }

        // Triage asks again what the master already answered for this task (a put-back clears the counter above, the
        // stored decisions stay): do not ask the master in a loop, a person decides (ADR 0062).
        if (_options.State is { } known
            && TriageRepeat.Answered(c.Id, triage.Detail, known.Decisions()) is var earlier && earlier > 0
            && !CarriesOver(c, c.Id, triage))
        {
            return NotReadyPark(c, null, ParkTexts.TriageAskedAgain(earlier, Excerpt(triage.Detail)), ParkCode.MasterStopped);
        }

        var info = await tasks.DescribeAsync(c.Id, c.Ct).ConfigureAwait(false);
        AnswerVerdict verdict;
        IReadOnlyList<string> askedOptions;
        int? askedRecommended;
        try
        {
            var parsed = Autopilot.Core.Tasks.TriageQuestion.Resolve(triage.Detail, triage.Options, triage.Recommended);
            askedOptions = parsed.Options;
            askedRecommended = parsed.Recommended is { } zeroBased ? zeroBased + 1 : null;
            verdict = await AnswerAsync(c.Id, info, triage.Detail, parsed.Options, parsed.Recommended is { } zero ? zero + 1 : null, master, config, c.Reserve, c.Decisions, c.DecisionLimit, tasks, c.Ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            var cannot = $"Triage marked the task needs-human, and it cannot be answered: {ex.Message}";
            return NotReadyPark(c, null, cannot, ParkCodes.ForNotReadyText(cannot));
        }

        if (verdict.Stop is { } stop)
        {
            return new Processed(BucketStopped, null, stop, true);
        }

        if (verdict.Held is { } limitHeld)
        {
            return new Processed(BucketHeld, null, null, true, limitHeld);
        }

        if (verdict.Down is { } down && InfrastructurePause(c, down, config) is { } masterDown)
        {
            return masterDown;
        }

        if (verdict.HelperDown is { } helperDown)
        {
            return HelperDown(c, helperDown, config);
        }

        if (verdict.Park is { } park)
        {
            return NotReadyPark(c, verdict.Category, park, verdict.Code ?? ParkCode.AlwaysHuman);
        }

        if (TriageHolderPark(c) is { } held)
        {
            // Someone else triages it now: use what is stored, if it is good.
            triage = await tasks.TriageStateAsync(c.Id, c.Ct).ConfigureAwait(false);
            return triage.State == PoolTriageState.AgentReady ? null : held;
        }

        if (c.Reserve(c.Id, "triage") is { } budget)
        {
            return new Processed(BucketStopped, null, budget, true);
        }

        triage = await tasks.RetriageAsync(c.Id, c.Ct).ConfigureAwait(false);
        if (triage.State == PoolTriageState.AgentReady)
        {
            _options.State?.ClearMasterAnswers(c.Id);
            return null;
        }

        if (AlreadyDonePark(c, triage, config) is { } doneAfter)
        {
            return doneAfter;
        }

        // Autopilot mode: the master's answer did not settle it, so the question's safe default is recorded as an assumption
        // and the task goes on instead of parking (ADR 0036).
        if (await ApplyDefaultAsync(c, triage, info, askedOptions, askedRecommended, verdict.Category, config, tasks).ConfigureAwait(false))
        {
            _options.State?.ClearMasterAnswers(c.Id);
            return null;
        }

        // Each answer that leaves the task needs-human counts; at the cap the park says the master stops here.
        var leftOpen = _options.State?.CountMasterAnswerLeftOpen(c.Id) ?? 1;
        var stopped = leftOpen >= ParkTexts.MaxMasterAnswers;
        var stillText = stopped
            ? ParkTexts.MasterStopped(leftOpen, triage.Label, Excerpt(triage.Detail))
            : $"{ParkTexts.StillNotReadyPrefix} Triage says {triage.Label}: {Excerpt(triage.Detail)}";
        return NotReadyPark(c, verdict.Category, stillText, stopped ? ParkCode.MasterStopped : ParkCodes.ForNotReadyText(stillText));
    }

    // Task 844: true when the question repeats an earlier decision by the meaning of its options, so AnswerAsync carries it
    // over instead of the repeat park.
    private bool CarriesOver(TaskRunContext c, string taskId, PoolTriage again)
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
    private Processed? TriageHolderPark(TaskRunContext c) =>
        _options.TaskLock?.TriageHolder(projectKey, c.Id) is { } holder
            ? NotReadyPark(c, null, $"Waiting: the triage of this task is running in {holder.Owner} (process {holder.Pid}) and no stored result exists yet. Run the pool again when it has finished.", ParkCode.TriageElsewhere)
            : null;

    // In Autopilot mode a task triage calls already done is not put to the master as a question: it is parked,
    // and the re-check of parked tasks verifies it. Null otherwise.
    private Processed? AlreadyDonePark(TaskRunContext c, PoolTriage triage, PoolConfig config) =>
        triage is { State: PoolTriageState.NeedsHuman, AlreadyDone: true } && AutopilotMode(config)
            ? NotReadyPark(c, null, $"{ParkTexts.AlreadyDonePrefix}: {Excerpt(triage.Detail)}", ParkCode.AlreadyDone)
            : null;

    // Autopilot mode only. True when the question's default option was written into the task as an assumption and a
    // self-answered decision with Undo was stored; false (and nothing written) for every exemption.
    private async Task<bool> ApplyDefaultAsync(TaskRunContext c, PoolTriage again, PoolTaskInfo? before, IReadOnlyList<string> askedOptions, int? askedRecommended,
        string? category, PoolConfig config, IPoolTasks tasks)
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

        var info = await tasks.DescribeAsync(c.Id, c.Ct).ConfigureAwait(false) ?? before;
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
        await tasks.AnswerAsync(c.Id, MasterGuard.AssumedLine(option, options, why), c.Ct).ConfigureAwait(false);
        await tasks.AcceptAssumptionAsync(c.Id, $"Ready by an assumption: option {option}.", c.Ct).ConfigureAwait(false);
        lock (c.Decisions)
        {
            c.Decisions.Add(Store(c.Id, DecisionKinds.Answer, again.Detail, $"option {option} — {options[option - 1].Trim().ReplaceLineEndings(" ")}", why,
                category ?? PoolCategories.Other, selfAnsweredForHuman: true));
        }

        return true;
    }
}
