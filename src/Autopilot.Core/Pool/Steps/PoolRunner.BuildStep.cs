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
    private async Task<StepResult> BuildAsync(TaskRunContext c)
    {
        var config = c.Config;
        var master = c.Master;
        ImplementResult result;
        // An approved assertion hold goes back to the gate on the kept head: no implementer, no reviewer, so no run is reserved.
        var gateOnly = c.ApprovedHold;
        c.ApprovedHold = false;
        if (!gateOnly)
        {
            if (!c.FirstAttempt && await BudgetEndAsync(c).ConfigureAwait(false) is { } budgetEnded)
            {
                return StepResult.Finish(budgetEnded);
            }

            if (c.Reserve(c.Id, c.FirstAttempt ? "implement" : "retry") is { } budget)
            {
                return StepResult.Finish(new Processed(BucketStopped, null, budget, true));
            }

            c.ReservedKind = c.FirstAttempt ? "implement" : "retry";
        }

        c.FirstAttempt = false;
        Stage(c, PoolStages.Build, c.Attempts + 1);
        try
        {
            result = await implement(c.Id, c.Ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = new ImplementResult(c.Id, ImplementOutcome.Failed, ex.Message);
        }

        // ADR 0070: Windows stopped git or Claude Code inside the run. The reserved run is given back, the attempt is
        // set aside, and WorkAsync tries again or pauses the pool; no failure is counted.
        if (result.Outcome is ImplementOutcome.Failed or ImplementOutcome.NotReady && HostFailures.IsText(result.Message))
        {
            if (c.ReservedKind is { } unused)
            {
                _options.State?.ReleaseAgentRun(c.Id, unused);
            }

            if (_options.Tasks is { } setAside)
            {
                await setAside.PrepareRetryAsync(c.Id, c.Ct).ConfigureAwait(false);
            }

            throw new HostFailureException(result.Message);
        }

        // ADR 0074: a usage limit or a lost login of one sign-in. Another sign-in is usable, so the pool goes on: the reserved
        // run is given back, the attempt is set aside and the task starts again on the next sign-in. No failure is counted.
        if (result.Outcome is ImplementOutcome.Failed or ImplementOutcome.NotReady && RetryOnAnotherSignIn(c.Id, result.Message, result.Kind))
        {
            if (c.ReservedKind is { } given)
            {
                _options.State?.ReleaseAgentRun(c.Id, given);
            }

            if (_options.Tasks is { } setAsideForSignIn)
            {
                await setAsideForSignIn.PrepareRetryAsync(c.Id, c.Ct).ConfigureAwait(false);
            }

            throw new SignInRetryException(result.Message);
        }

        // A NotReady whose message is an infrastructure error is the agent failing (triage inside the run), not a question for a person.
        // ADR 0325: a refused pull request text is not an agent failure: no failure is stored and no retry is counted.
        if (result.PublishRefusedReason is null && (result.Outcome == ImplementOutcome.Failed
            || (result.Outcome == ImplementOutcome.NotReady && InfrastructureErrors.Classify(result.Message) is not null)))
        {
            // The agent ended in an error: say so on the task and in the events, and never count it as worked.
            var failure = AgentFailure.Describe(result.Message, result.Kind);

            // A usage limit or an ended plan pauses the pool; it is not a failure of the task or the run, and the pause event says it.
            if (!(c.Unattended && InfrastructureErrors.EndsByItself(failure.Reason)))
            {
                _options.State?.SetAgentFailure(c.Id, failure.Reason, _options.Clock.GetUtcNow());
                c.Record(PoolRunEvent.AgentFailed, c.Id, failure.Reason);
            }

            if (failure.Environment)
            {
                // Not signed in, claude missing, usage limit: every task would fail the same way, so the run stops once.
                // ADR 0086: a usage limit also gives back the run it had reserved; the agent never worked.
                if (c.ReservedKind is { } held && (InfrastructureErrors.EndsByItself(failure.Reason) || UsageLimit.IsUsageLimit(result.Message)))
                {
                    _options.State?.ReleaseAgentRun(c.Id, held);
                }

                return StepResult.Finish(InfrastructurePause(c, result.Message, config, result.Kind) ?? Pause(c, c.Id, failure.Reason, config));
            }

            // ADR 0209: the same unrecognised runner error in two different tasks within an hour pauses the pool. The attempt
            // still fails as before; only the second task's failure pauses instead of using a retry.
            if (c.Unattended && result.Outcome == ImplementOutcome.Failed && result.Kind == AgentFailureKind.Other
                && _unknownErrors.Record(c.Id, result.Message, _options.Clock.GetUtcNow(), out var quoted))
            {
                return StepResult.Finish(Pause(c, c.Id, $"Claude Code failed two different tasks within an hour with the same unrecognised error: \"{quoted}\"", config));
            }
        }

        switch (result.Outcome)
        {
            case ImplementOutcome.Published when result.NeedsPersonHold is not null:
            {
                // ADR 0258, ADR 0307: the gate passed and the draft waits for a person (a path that always needs one, a security
                // task a person answered, or tests that did not run, ADR 0336). It is not merged into the integration branch, no failure or retry is counted, and the park names the pull request.
                var link = string.IsNullOrWhiteSpace(result.Location) ? $"branch {result.BranchName}" : result.Location;
                // The security warning and the one about tests that did not run carry their own reason and say that it is not auto-merged.
                var why = result.NeedsPersonHold.RuleId is PullRequests.AutoMergeRules.AnsweredSecurityRule or Gate.MergeGate.TestsNotRunRule
                    ? result.NeedsPersonHold.Message
                    : "It touches a path that always needs a person; it is not auto-merged.";
                var holdText = $"{link} waits for a person's review. {why}";
                return StepResult.Finish(Parked(c, result, null, holdText, ParkCode.NeedsPersonReview));
            }

            case ImplementOutcome.Published:
                c.Published = result;
                return StepResult.Go(RunState.WaitingToMerge);

            case ImplementOutcome.NotReady when master is not null && _options.Tasks is { } tasks:
            {
                // The text changed after the triage. The pool triages it again by itself, within the daily cap
                // and the agent-run budget, and the task goes on when it is agent-ready.
                if (StaleTriageText.Is(result.Message))
                {
                    if (await RetriageStaleAsync(c, result, tasks).ConfigureAwait(false) is { } staleEnd)
                    {
                        return StepResult.Finish(staleEnd);
                    }

                    return StepResult.Go(RunState.Building);
                }

                // The stored triage changed under us (an edit, a person): look at it again once.
                if (c.Retriages++ > 0)
                {
                    var notMade = $"The task could not be made ready: {result.Message}";
                    return StepResult.Finish(Parked(c, result, null, notMade, ParkCodes.ForText(notMade, ParkCode.NotMadeReady)));
                }

                if (await PrepareAsync(c, master, config, tasks).ConfigureAwait(false) is { } notReady)
                {
                    return StepResult.Finish(notReady);
                }

                return StepResult.Go(RunState.Building);
            }

            case ImplementOutcome.Rejected when result.AssertionChangeReason is { } changes:
                // ADR 0203: only changed assertions of existing tests reject the change. A person approves them in the Inbox, so the
                // park says so in either mode: any other park clears the hold (ADR 0285).
                return StepResult.Finish(Parked(c, result, null, changes, ParkCode.AssertionChanges));

            case ImplementOutcome.Rejected when c.Unattended && result.QuestionReason is { } cannot:
                // ADR 0239: the fix round changed nothing twice and the implementer said why. A question with its reason, no new attempt.
                return StepResult.Finish(Parked(c, result, null, cannot, ParkCode.CannotFix));

            case ImplementOutcome.Rejected when c.Unattended && result.PersonReason is { } stands:
                // ADR 0052: the reviewer's finding is still open and the implementer could not or did not change the
                // branch. A new attempt would repeat it, so no master run, no retry: a person decides.
                return StepResult.Finish(Parked(c, result, null, stands, ParkCode.FindingStands));

            case ImplementOutcome.Failed when result.PublishRefusedReason is { } refused:
                // ADR 0325: the pull request text holds a secret and nothing was pushed. A new attempt starts from a fresh run (the
                // checkpoint and the stored review are deleted), but a person decides first: no retry, no master run.
                return StepResult.Finish(Parked(c, result, null, refused, ParkCode.PublishRefused));

            case ImplementOutcome.Failed when c.Unattended && result.BaseRedReason is { } baseRed:
                // ADR 0086: the same tests fail on a clean base worktree. No retry, no master run: the base must be fixed.
                return StepResult.Finish(Parked(c, result, null, baseRed, ParkCode.BaseRed));

            case ImplementOutcome.Rejected or ImplementOutcome.Failed when c.Unattended && _options.Tasks is { } tasks:
            {
                if (result.Outcome == ImplementOutcome.Failed && AgentTimeout.IsTimeout(result.Message) && c.TimeoutContinues++ < config.OnFailure.PolicyFor(StepFailureKind.Timeout).Retries)
                {
                    // The first time a run runs out of its time (roles.<role>.timeoutMinutes) is not a failure: the pipeline
                    // committed what was there as "not finished", and the next attempt continues from it. No retry is used up.
                    await tasks.PrepareRetryAsync(c.Id, c.Ct).ConfigureAwait(false);
                    await tasks.AnswerAsync(c.Id, "The earlier attempt ran out of its time. What it did is committed on the branch as not finished: continue it from there and do not start over.", c.Ct).ConfigureAwait(false);
                    return StepResult.Go(RunState.Building);
                }

                var verdict = master is null
                    ? new FailureVerdict(FailureKind.Task, string.Empty, "No pool master, so the failure is treated as the task's own.", null)
                    : await ClassifyAsync(c.Id, result, master, config, c.Reserve, c.Ct).ConfigureAwait(false);
                if (verdict.Kind == FailureKind.Budget)
                {
                    // Not the task's fault and not a decision: no failure is recorded, no retry is used up.
                    // The failed attempt's branch is set aside so the task starts clean when the budget has room.
                    await tasks.PrepareRetryAsync(c.Id, c.Ct).ConfigureAwait(false);
                    return StepResult.Finish(new Processed(BucketStopped, null, verdict.Reason, true, "The budget ran out before the failed run could be looked at, so the task stays queued."));
                }

                if (verdict.Kind == FailureKind.Helper)
                {
                    // The master gave no answer on any try. That says nothing about the task: no failure is
                    // counted and no decision recorded; the failed attempt is set aside and the pool pauses (or, past the
                    // cap, parks the task for the re-check).
                    await tasks.PrepareRetryAsync(c.Id, c.Ct).ConfigureAwait(false);
                    return StepResult.Finish(HelperDown(c, verdict.Reason, config));
                }

                if (master is not null)
                {
                    lock (c.Decisions) { c.Decisions.Add(Store(c.Id, DecisionKinds.Failure, result.Message, verdict.Kind.ToString(), verdict.Reason, null)); }
                }

                switch (verdict.Kind)
                {
                    case FailureKind.Infrastructure:
                        return StepResult.Finish(InfrastructurePause(c, verdict.Reason, config) ?? Pause(c, c.Id, verdict.Reason, config));
                    case FailureKind.AutopilotDefect:
                        var title = string.IsNullOrWhiteSpace(verdict.BugTitle) ? $"Autopilot defect while working on task {c.Id}" : verdict.BugTitle!;
                        var bugId = await tasks.CreateBugAsync(c.Id, title, $"Found by the pool master while task {c.Id} failed.\n\n{verdict.Reason}\n\nLog excerpt:\n{Excerpt(result.Message)}", c.Ct).ConfigureAwait(false);
                        lock (c.Bugs) { c.Bugs.Add($"{bugId}: {title}"); }
                        return StepResult.Finish(Parked(c, result, null, $"The pool master suspects a defect in Autopilot (bug task {bugId}): {verdict.Reason}", ParkCode.Defect));
                    default:
                        // The kind of this failure picks the policy: a build or test failure, a goal check and any other failure of the agent each have their own number of retries.
                        // A timeout whose free continuations are used up is an ordinary agent failure.
                        var failedKind = StepFailures.Classify(result) is var found && found != StepFailureKind.Timeout ? found : StepFailureKind.AgentFailure;
                        if (c.Attempts < config.OnFailure.PolicyFor(failedKind).Retries)
                        {
                            CountFailure(c);
                            await tasks.PrepareRetryAsync(c.Id, c.Ct).ConfigureAwait(false);
                            if (!string.IsNullOrWhiteSpace(verdict.Notes))
                            {
                                await tasks.AnswerAsync(c.Id, $"{PipelinePoolTasks.NextAttemptNotePrefix} {verdict.Notes.Trim()}", c.Ct).ConfigureAwait(false);
                            }

                            return StepResult.Go(RunState.Building);
                        }

                        var usedUp = await NameBlockedFilesAsync(c, tasks, config, $"It failed {c.Attempts + 1} time(s) and the retries are used up: {Excerpt(result.Message)}").ConfigureAwait(false);
                        // A reason that names the files the agents cannot write is its own kind: the page names the files.
                        return StepResult.Finish(Parked(c, result, null, usedUp, ParkCodes.ForUsedUpText(usedUp)));
                }
            }

            case ImplementOutcome.NotReady or ImplementOutcome.NotFound when master is not null && c.Unattended:
            {
                // A task the master worked on never only leaves the queue: it is parked with a code and the reason, so a person sees it.
                var notDone = result.Outcome == ImplementOutcome.NotFound
                    ? $"The task could not be found when its run started: {result.Message}"
                    : $"The task is not ready: {result.Message}";
                return StepResult.Finish(Parked(c, result, null, notDone, result.Outcome == ImplementOutcome.NotFound ? ParkCode.NotMadeReady : ParkCodes.ForText(notDone, ParkCode.NotMadeReady)));
            }

            case ImplementOutcome.NotReady or ImplementOutcome.NotFound:
                return StepResult.Finish(new Processed(BucketNeedsHuman, result, null, false));

            default:
                return StepResult.Finish(new Processed(BucketRejected, result, null, false));
        }
    }
}
