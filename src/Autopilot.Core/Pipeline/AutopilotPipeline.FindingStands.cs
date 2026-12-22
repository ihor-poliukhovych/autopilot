using Autopilot.Core.Config;
using Autopilot.Core.Diff;
using Autopilot.Core.Facts;
using Autopilot.Core.Local;
using Autopilot.Core.Git;
using Autopilot.Core.Prompts;

namespace Autopilot.Core.Pipeline;

public sealed partial class AutopilotPipeline
{
    /// <summary>
    /// Ends the fix rounds before the cap (ADR 0052): the reviewer's finding is still open after a fix round in which the
    /// implementer changed nothing, or said itself that it did not fix it (<paramref name="notFixed"/>). Another round, or a
    /// new attempt, would repeat the same thing, so the run is rejected with a reason for a person
    /// (<see cref="ImplementResult.PersonReason"/>) and the pool parks the task.
    /// </summary>
    private async Task<ImplementResult> FindingStandsAsync(StepRun run, IReadOnlyList<string> findings, IReadOnlyList<string>? notFixed, CancellationToken ct, string? because = null)
    {
        var why = because ?? (notFixed is { Count: > 0 }
            ? "The implementer says it did not fix what the reviewer asked for (" + string.Join("; ", notFixed) + "), and the reviewer still asks for changes."
            : "The reviewer's finding is still open and the fix round did not change the branch.");
        var reason = why + " Another round would repeat it, so a person decides.";
        Write($"{run.Id}: no more fix rounds: {FixRoundCap.FindingStands}");
        await FixRoundCap.WriteReasonAsync(run.RunFolder, FixRoundCap.FindingStands, ct).ConfigureAwait(false);
        await WriteRejectedAsync(run.RunFolder, run.Item, run.Branch, reason, [], null, reviewerFindings: findings).ConfigureAwait(false);
        var message = new System.Text.StringBuilder(reason);
        if (findings.Count > 0)
        {
            message.Append("\nThe reviewer asked for:");
            foreach (var finding in findings)
            {
                message.Append("\n- ").Append(finding);
            }
        }

        return new ImplementResult(run.Id, ImplementOutcome.Rejected, message.ToString(), run.Branch, run.RunFolder) { PersonReason = reason };
    }

    /// <summary>What the rerun of an unchanged fix round left: the commit it made, the self-review it gave, or the end of the run.</summary>
    private sealed record UnchangedRerun(string? Commit, SelfReview? SelfReview, ImplementResult? Stop);

    /// <summary>
    /// The fix round for the reviewer's finding committed nothing (ADR 0239). Runs the implementer once more with the finding
    /// quoted as the first instruction and asks for a reason when it again changes nothing. A rerun takes one fix round of the
    /// cap and happens once per open finding. A reason in <c>notFixed</c> ends the run as a question; no reason ends it as
    /// before (ADR 0052). Off (<see cref="AutopilotPipelineOptions.RerunUnchangedFix"/>), at the cap or already tried: as before.
    /// </summary>
    private async Task<UnchangedRerun> RerunUnchangedFixAsync(StepRun run, IReadOnlyList<string> findings, int round, CancellationToken ct)
    {
        if (!Options.RerunUnchangedFix || findings.Count == 0 || !run.RerunFindings.Add(string.Join("\n", findings))
            || !await TryTakeFixRoundAsync(run, ct).ConfigureAwait(false))
        {
            return new UnchangedRerun(null, null, await FindingStandsAsync(run, findings, null, ct).ConfigureAwait(false));
        }

        Write($"{run.Id}: the fix round changed nothing; the implementer runs once more with the reviewer's finding first");
        var writable = _config.WritablePaths;
        var prompt = RerunInstruction(findings) + "\n\n"
            + PromptLibrary.ImplementerPrompt(run.Item, run.Triage, writable, _config.Commands, findings, run.Context, blockedPaths: BlockedPaths(), alwaysRunTests: _config.Gate.AlwaysRunTests);
        var fix = await RunAgentAsync(run.Id, AgentRole.Implementer, run.Worktree, prompt, writable, ct, round: round, images: run.Item.Images).ConfigureAwait(false);
        if (!fix.Succeeded)
        {
            if (Evals.InfrastructureErrors.ClassifyRun(fix) is null)
            {
                return new UnchangedRerun(null, null, await FindingStandsAsync(run, findings, null, ct).ConfigureAwait(false));
            }

            await TrySaveUnfinishedAsync(run.Id, run.Worktree).ConfigureAwait(false);
            return new UnchangedRerun(null, null, await RejectAsync(run.Item, run.Branch, run.RunFolder, ImplementOutcome.Failed, $"The implementer run failed: {fix.Error}", fix.Kind).ConfigureAwait(false));
        }

        SelfReview? selfReview = null;
        if (OutputParser.TryParseSelfReview(fix, out var parsed, out _))
        {
            selfReview = parsed;
            run.SelfReview = parsed;
        }

        var commit = await _git.CommitAllAsync(run.Worktree, NamingTemplates.Commit(_config, run.Item, 2), ct, dropRunOutput: true).ConfigureAwait(false);
        await DiffScopes.RecordAsync(run.RunFolder, DiffScopes.SelfReview, commit, ct).ConfigureAwait(false);
        if (commit is not null)
        {
            return new UnchangedRerun(commit, selfReview, null);
        }

        Write($"{run.Id}: the rerun changed nothing either");
        return new UnchangedRerun(null, selfReview, selfReview is { SaysNotFixed: true }
            ? await QuestionStopAsync(run, findings, selfReview.NotFixed!, ct).ConfigureAwait(false)
            : await FindingStandsAsync(run, findings, null, ct).ConfigureAwait(false));
    }

    private static string RerunInstruction(IReadOnlyList<string> findings) =>
        "FIRST INSTRUCTION. The reviewer's finding below is still open: the round before this one changed nothing. Do exactly this before anything else:\n"
        + string.Join("\n", findings.Select(f => "- " + f))
        + "\nMake the change in the files. If you again change nothing, say why in `notFixed`: name the finding and the reason (for example no web access, or a file outside your writable paths).";

    /// <summary>
    /// The implementer changed nothing twice and gave its reason (ADR 0239). The run ends as a question for a person
    /// (<see cref="ImplementResult.QuestionReason"/>), not as "a person decides": REJECTED.md and the park reason name the open
    /// finding and the implementer's own reason.
    /// </summary>
    private async Task<ImplementResult> QuestionStopAsync(StepRun run, IReadOnlyList<string> findings, IReadOnlyList<string> notFixed, CancellationToken ct)
    {
        var reason = "The implementer cannot do what the reviewer asked, even after a second try with the finding first. Open finding: "
            + string.Join(" | ", findings) + ". The implementer's reason: " + string.Join("; ", notFixed);
        Write($"{run.Id}: no more fix rounds: {FixRoundCap.FindingStands}; the implementer says why: {string.Join("; ", notFixed)}");
        await FixRoundCap.WriteReasonAsync(run.RunFolder, FixRoundCap.FindingStands, ct).ConfigureAwait(false);
        await WriteRejectedAsync(run.RunFolder, run.Item, run.Branch, reason, [], null, reviewerFindings: findings).ConfigureAwait(false);
        return new ImplementResult(run.Id, ImplementOutcome.Rejected, reason, run.Branch, run.RunFolder) { QuestionReason = reason };
    }

    /// <summary>
    /// ADR 0208: when the only open findings of a review are on a path the tool policy blocks, no fix round can act on them, so
    /// the run ends as needs a person with the findings in the reason, not as a reject after N rounds. Null when nothing is left for a person.
    /// </summary>
    private async Task<ImplementResult?> BlockedPathStopAsync(StepRun run, ReviewResult? review, CancellationToken ct)
    {
        var held = Autopilot.Core.Review.OutOfScopeFindings.ForPerson(review);
        if (held.Count == 0)
        {
            return null;
        }

        run.Review = review;
        return await FindingStandsAsync(run, held, null, ct,
            "The reviewer's only open findings are on paths the tool policy blocks (a risk path or a protected path), so no agent can fix them: a person must make that change. Findings: "
            + string.Join(" | ", held)).ConfigureAwait(false);
    }
}
