using System.Globalization;
using Autopilot.Core.Config;
using Autopilot.Core.Diff;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Policy;
using Autopilot.Core.Prompts;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pipeline;

public sealed partial class AutopilotPipeline
{
    /// <summary>The id of the goal check step (D-071). A task without a stored goal check passes through it untouched.</summary>
    public const string GoalCheckStepId = "goal-check";

    /// <summary>The name the implementer's fix prompt gives the failed command.</summary>
    private const string GoalCheckName = "goal check";

    /// <summary>
    /// The goal check (D-071): Autopilot runs the command a person stored on the task and only its exit code counts. A failure
    /// gives the implementer one fix round with the end of the output, then the command runs again. The loop stops at the first
    /// of the caps (rounds, minutes, spend of the fix rounds) or when a fix round changes nothing, and the run is then rejected.
    /// Every check is stored as a step "goal-check" with its round, and its output is kept in the run folder.
    /// </summary>
    private sealed class GoalCheckStep(AutopilotPipeline p) : IPipelineStep
    {
        public bool NeedsWorktree => true;

        public async Task<ImplementResult?> RunAsync(StepRun run, PipelineStep definition, CancellationToken ct)
        {
            var id = run.Id;
            var goal = p.Options.GoalChecks?.Get(id);
            if (goal is null)
            {
                return null;
            }

            var command = goal.Command.Trim();
            var decision = GoalCheckPolicy.Evaluate(p._config, command);
            if (!decision.Allowed)
            {
                // A stored command is never run on trust: the shell policy of the agents decides, now as well as when it was set.
                return await p.RejectAsync(run.Item, run.Branch, run.RunFolder, ImplementOutcome.Rejected,
                    $"The goal check command is not allowed: {decision.Reason}").ConfigureAwait(false);
            }

            var maxRounds = GoalCheckLimits.Rounds(goal.MaxRounds);
            var maxMinutes = GoalCheckLimits.Minutes(goal.MaxMinutes);
            var maxSpend = GoalCheckLimits.SpendUsd(goal.MaxSpendUsd);
            var clock = p.Options.Clock ?? TimeProvider.System;
            var started = clock.GetUtcNow();
            var deadline = started + TimeSpan.FromMinutes(maxMinutes);
            var spent = 0m;
            p.Write($"{id}: goal check: up to {maxRounds} round(s), {maxMinutes} minute(s) and ${maxSpend.ToString("0.00", CultureInfo.InvariantCulture)} for fix rounds");

            for (var round = 1; ; round++)
            {
                var remaining = deadline - clock.GetUtcNow();
                var step = p.AgentRunRecorder?.Begin(id, AgentRunRoles.GoalCheck, round);
                var result = await RunOnceAsync(command, run.Worktree, remaining, ct).ConfigureAwait(false);
                var file = $"goal-check-round-{round}.txt";
                await File.WriteAllTextAsync(Path.Combine(run.RunFolder, file), result.Output, ct).ConfigureAwait(false);
                if (result.Succeeded)
                {
                    step?.End(true, null);
                    p.AgentRunRecorder?.RecordOutcome(id, AgentRunRoles.GoalCheck, "passed", $"round {round}");
                    p.Write($"{id}: goal check passed in round {round}");
                    return null;
                }

                step?.End(false, $"exit code not zero (output in {file})");
                string? stop = null;
                if (round >= maxRounds)
                {
                    stop = $"round cap ({maxRounds})";
                }
                else if (clock.GetUtcNow() >= deadline)
                {
                    stop = $"time cap ({maxMinutes} minutes)";
                }
                else if (spent >= maxSpend)
                {
                    stop = $"spend cap (${maxSpend.ToString("0.00", CultureInfo.InvariantCulture)}, spent ${spent.ToString("0.00", CultureInfo.InvariantCulture)})";
                }

                if (stop is not null)
                {
                    return await StopAsync(run, round, $"stopped at the {stop}", "capped", file, ct).ConfigureAwait(false);
                }

                p.Write($"{id}: goal check failed in round {round}; the implementer gets one fix round");
                var fixRound = await FixAsync(run, TailOf(result.Output), ct).ConfigureAwait(false);
                if (fixRound.Failure is not null)
                {
                    return fixRound.Failure;
                }

                spent += fixRound.Cost;
                if (!fixRound.Changed)
                {
                    // The same tree would give the same answer: stop instead of using up the rounds.
                    return await StopAsync(run, round, "the fix round changed nothing", "no-change", file, ct).ConfigureAwait(false);
                }
            }
        }

        // The check command, bounded by what is left of the minutes. A command that runs past it counts as failed.
        private async Task<SliceCommandResult> RunOnceAsync(string command, string worktree, TimeSpan remaining, CancellationToken ct)
        {
            if (remaining <= TimeSpan.Zero)
            {
                return new SliceCommandResult(false, "The goal check did not run: the time cap was reached.");
            }

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(remaining);
            try
            {
                return await p.RunCommandAsync(command, worktree, limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new SliceCommandResult(false, "The goal check was stopped: the time cap was reached.");
            }
        }

        private sealed record Fix(bool Changed, decimal Cost, ImplementResult? Failure = null);

        // One implementer round on the same branch with the end of the check output, committed like a gate fix round.
        private async Task<Fix> FixAsync(StepRun run, string output, CancellationToken ct)
        {
            var id = run.Id;
            var writable = p._config.WritablePaths;
            var round = run.ReviewRound + 1;
            var fixRun = await p.RunAgentAsync(id, AgentRole.Implementer, run.Worktree,
                PromptLibrary.ImplementerPrompt(run.Item, run.Triage, writable, p._config.Commands, run.Review?.Findings, run.Context,
                    blockedPaths: p.BlockedPaths(), checkFailure: new PromptLibrary.CheckFailure(GoalCheckName, output), alwaysRunTests: p._config.Gate.AlwaysRunTests),
                writable, ct, round: round, images: run.Item.Images).ConfigureAwait(false);
            var cost = fixRun.CostUsd ?? 0m;
            if (!fixRun.Succeeded)
            {
                // A usage limit or a lost sign-in says nothing about the change: the work is kept for the next run.
                await p.TrySaveUnfinishedAsync(id, run.Worktree).ConfigureAwait(false);
                return new Fix(false, cost, await p.RejectAsync(run.Item, run.Branch, run.RunFolder, ImplementOutcome.Failed,
                    $"The implementer run of the goal check failed: {fixRun.Error}").ConfigureAwait(false));
            }

            if (OutputParser.TryParseSelfReview(fixRun, out var selfReview, out _))
            {
                run.SelfReview = selfReview;
            }

            var commit = await p._git.CommitAllAsync(run.Worktree, NamingTemplates.Commit(p._config, run.Item, 2), ct, dropRunOutput: true).ConfigureAwait(false);
            await DiffScopes.RecordAsync(run.RunFolder, DiffScopes.SelfReview, commit, ct).ConfigureAwait(false);
            if (commit is null)
            {
                return new Fix(false, cost);
            }

            run.ReviewRound = round;
            await p.MarkImplementedAsync(run.Branch, run.RunFolder, run.SelfReview, run.ReviewRound, ct).ConfigureAwait(false);
            return new Fix(true, cost);
        }

        private async Task<ImplementResult> StopAsync(StepRun run, int round, string why, string outcome, string file, CancellationToken ct)
        {
            var message = $"The goal check did not pass: {why} after {round} round(s). The output of the last check is in {file}.";
            p.AgentRunRecorder?.RecordOutcome(run.Id, AgentRunRoles.GoalCheck, outcome, $"round {round}");
            var findings = new List<GateFinding> { new("goalcheck.failed", message) };
            var gate = new GateDecision(GateOutcome.Rejected, findings);
            await WriteRejectedAsync(run.RunFolder, run.Item, run.Branch, "The goal check did not pass.", findings, gate).ConfigureAwait(false);
            return new ImplementResult(run.Id, ImplementOutcome.Rejected, RejectedMessage(gate, null), run.Branch, run.RunFolder, gate);
        }
    }
}
