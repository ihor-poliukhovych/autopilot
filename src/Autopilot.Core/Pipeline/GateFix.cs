using Autopilot.Core.Gate;

namespace Autopilot.Core.Pipeline;

/// <summary>What the gate rejected for, when one fix round on the same branch can still help.</summary>
/// <param name="Review">The reviewer asked for changes (a blocking finding).</param>
/// <param name="BuildFailed">The build failed on the clean checkout.</param>
/// <param name="TestsFailed">The tests failed on the clean checkout.</param>
public sealed record GateFix(bool Review, bool BuildFailed, bool TestsFailed)
{
    /// <summary>How many fix rounds a failed gate gets before it decides as it always did.</summary>
    public const int MaxRounds = 1;

    /// <summary>The check that failed, as the agent is told: "build" or "test".</summary>
    public string? FailedCheck => BuildFailed ? "build" : TestsFailed ? "test" : null;

    /// <summary>The words of the event the pipeline stores when a fix round made the gate pass.</summary>
    public string Outcome => Review ? "fixed-after-review" : "fixed-after-tests";

    /// <summary>
    /// A rejection that is only the reviewer's request for changes, a failed build or failed tests can be fixed in one round.
    /// Size, paths, risk, a deleted or skipped test, a missing triage or review and the like end the attempt as before.
    /// Null when the rejection cannot be fixed this way.
    /// </summary>
    public static GateFix? Classify(GateDecision decision, ReviewResult? review)
    {
        ArgumentNullException.ThrowIfNull(decision);
        if (decision.Outcome == GateOutcome.Passed || decision.Findings.Count == 0)
        {
            return null;
        }

        var reviewFinding = false;
        var build = false;
        var tests = false;
        foreach (var finding in decision.Findings)
        {
            switch (finding.RuleId)
            {
                case "evidence.review":
                    reviewFinding = true;
                    break;
                case "tests.build":
                    build = true;
                    break;
                case "tests.pass":
                    tests = true;
                    break;
                default:
                    return null;
            }
        }

        // Without a verdict nothing was judged: there is nothing to fix.
        if (reviewFinding && review is not { Verdict: ReviewVerdict.RequestChanges })
        {
            return null;
        }

        return new GateFix(reviewFinding, build, tests);
    }
}
