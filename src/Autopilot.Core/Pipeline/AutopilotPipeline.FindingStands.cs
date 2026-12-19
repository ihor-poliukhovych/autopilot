using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Local;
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
