using Autopilot.Core.Gate;

namespace Autopilot.Core.Pipeline;

/// <summary>What the gate rejected for, when one fix round on the same branch can still help.</summary>
/// <param name="Review">The reviewer asked for changes (a blocking finding).</param>
/// <param name="BuildFailed">The build failed on the clean checkout.</param>
/// <param name="TestsFailed">The tests failed on the clean checkout.</param>
/// <param name="AcceptanceGaps">Acceptance tests that are failed or not covered, each with why (D-097). Publishing refuses them,
/// so a gate that passed with them would only send the task to a whole new attempt.</param>
public sealed record GateFix(bool Review, bool BuildFailed, bool TestsFailed, IReadOnlyList<string>? AcceptanceGaps = null)
{
    /// <summary>How many fix rounds a failed gate gets before it decides as it always did.</summary>
    public const int MaxRounds = 1;

    /// <summary>The check that failed, as the agent is told: "build" or "test".</summary>
    public string? FailedCheck => BuildFailed ? "build" : TestsFailed ? "test" : null;

    /// <summary>The words of the event the pipeline stores when a fix round made the gate pass.</summary>
    public string Outcome => Review ? "fixed-after-review" : BuildFailed || TestsFailed ? "fixed-after-tests" : "fixed-after-acceptance";

    /// <summary>True when the round has acceptance tests to cover; the reviewer's new answer alone then says whether they are.</summary>
    public bool HasAcceptanceGaps => AcceptanceGaps is { Count: > 0 };

    /// <summary>The acceptance tests that block publishing (failed or not covered), as lines for the implementer.</summary>
    public static IReadOnlyList<string> GapsOf(IReadOnlyList<AtResult>? results) =>
        (results ?? []).Where(r => r.Status is AtStatus.Failed or AtStatus.NotCovered)
            .Select(r => $"Acceptance test {AtResult.StatusText(r.Status)}: {r.AcceptanceTest}" + (string.IsNullOrWhiteSpace(r.Detail) ? string.Empty : $" ({r.Detail.Trim()})"))
            .ToList();

    /// <summary>
    /// The part of the gate log that belongs to one step (<c>gate-head</c>, <c>gate-basetests</c>): its marker lines and the command
    /// output under them, in order. Empty when the log has no such step. The gate log runs several steps one after the other, and the
    /// last of them (<c>gate-basetests</c>) is not the one that failed (issue 686).
    /// </summary>
    public static string StepLog(string? log, string step)
    {
        var kept = new List<string>();
        var inStep = false;
        foreach (var line in (log ?? string.Empty).Split('\n'))
        {
            if (line.StartsWith("== ", StringComparison.Ordinal))
            {
                var rest = line.AsSpan(3);
                var end = rest.IndexOfAny(':', ' ');
                var label = end < 0 ? rest : rest[..end];
                if (label.StartsWith("gate-", StringComparison.Ordinal))
                {
                    inStep = label.Equals(step, StringComparison.Ordinal);
                }
            }

            if (inStep)
            {
                kept.Add(line.TrimEnd('\r'));
            }
        }

        return string.Join('\n', kept).Trim();
    }

    /// <summary>The output of the failing step for the fix round: the branch's own run (<c>gate-head</c>), else the whole log.</summary>
    public static string HeadOutput(TestFacts tests)
    {
        ArgumentNullException.ThrowIfNull(tests);
        return StepLog(tests.Log, "gate-head") is { Length: > 0 } head ? head : tests.Log;
    }

    /// <summary>
    /// What the implementer is told about failed tests. When some of them fail on the base too, the log would name those
    /// as well, so only the new failures are given; otherwise <paramref name="logTail"/>.
    /// </summary>
    public static string TestFailureOutput(TestFacts tests, string logTail) =>
        MergeGate.SplitFailures(tests) is { OnBase.Count: > 0, New.Count: > 0 } split
            ? "These tests fail on your branch and not on the base commit. Fix them (run them with --filter to see why):\n"
                + string.Concat(split.New.Select(n => $"- {n}\n"))
                + "Other tests already fail on the base commit. Those failures are out of scope: do not fix them and change no file for them."
            : MergeGate.FailedList(null, tests) is { } named
                ? $"These tests failed on your branch: {named}\n\n{logTail}"
                : logTail;

    /// <summary>
    /// A rejection that is only the reviewer's request for changes, a failed build or failed tests can be fixed in one round.
    /// Size, paths, risk, a deleted or skipped test, a missing triage or review and the like end the attempt as before.
    /// A gate with <paramref name="acceptanceGaps"/> gets a round for them too, even when it passed: publishing would refuse
    /// the change after the gate (D-097). Null when the rejection cannot be fixed this way.
    /// </summary>
    public static GateFix? Classify(GateDecision decision, ReviewResult? review, IReadOnlyList<string>? acceptanceGaps = null)
    {
        ArgumentNullException.ThrowIfNull(decision);
        var gaps = acceptanceGaps is { Count: > 0 } ? acceptanceGaps : null;
        if (decision.Outcome == GateOutcome.Passed || decision.Findings.Count == 0)
        {
            return decision.Outcome == GateOutcome.Passed && gaps is not null ? new GateFix(false, false, false, gaps) : null;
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

        return new GateFix(reviewFinding, build, tests, gaps);
    }
}
