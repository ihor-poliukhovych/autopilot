using Autopilot.Core.Config;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// A gate rejection that is known before the gate builds and tests anything (ADR 0052). The reviewer's verdict for the
/// head is part of the gate's evidence: when it is missing or not Approve, the gate rejects whatever the build and the
/// tests say, so running them (40 to 60 minutes on a large suite) only delays the same answer. The gate then decides on
/// the evidence and the diff alone and says that it did not build or test.
/// </summary>
public static class KnownRejection
{
    /// <summary>What <c>gate.json</c> and the gate log say when the gate did not build or test.</summary>
    public const string NotBuilt = "not built or tested: the reviewer did not approve this head";

    private static readonly string[] RunRules = ["tests.build", "tests.pass", "tests.count", "tests.skips", MergeGate.TestsCutOffRule];

    /// <summary>The facts of a gate that did not run: no build, no tests, no counts, and why.</summary>
    public static GateInput Input(IReadOnlyList<FileChange> changes, Evidence evidence, string headCommit)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        var verdict = evidence.Review is null ? "there is no reviewer verdict" : $"the reviewer said {evidence.Review.Verdict}";
        var log = $"== gate-head ({headCommit[..Math.Min(12, headCommit.Length)]}): {NotBuilt} ({verdict}).{Environment.NewLine}"
            + "The gate rejects a change without the reviewer's approval whatever the build and the tests say, so they were not run."
            + Environment.NewLine;
        return new GateInput(changes, new TestFacts(false, false, 0, 0, 0, log, TestCountsKnown: false) { NotRun = NotBuilt }, evidence);
    }

    /// <summary>
    /// The decision of the gate when the evidence alone rejects the change, or null when the build and the tests must run.
    /// The gate itself is asked (<paramref name="evaluate"/>), on facts that say nothing was run: only when it answers with
    /// an <c>evidence.review</c> finding is the rejection known. Findings about a build or test run are left out, because
    /// there was none; every other rule (size, paths, risk, deleted tests, evidence) is kept as the gate found it.
    /// </summary>
    public static GateDecision? Decide(GateInput notRun, AutopilotConfig config, Func<GateInput, AutopilotConfig, GateDecision> evaluate)
    {
        ArgumentNullException.ThrowIfNull(notRun);
        ArgumentNullException.ThrowIfNull(evaluate);
        if (MergeGate.ReviewFinding(notRun.Evidence?.Review) is null)
        {
            return null;
        }

        var decision = evaluate(notRun, config);
        if (decision.Outcome != GateOutcome.Rejected || !decision.Findings.Any(f => f.RuleId == MergeGate.ReviewRule))
        {
            // This gate does not reject on the reviewer's verdict alone: it runs in full, as before.
            return null;
        }

        var findings = decision.Findings.Where(f => !RunRules.Contains(f.RuleId, StringComparer.Ordinal)).ToList();
        return new GateDecision(GateOutcome.Rejected, findings) { Warnings = [.. decision.Warnings.Where(w => !RunRules.Contains(w.RuleId, StringComparer.Ordinal))] };
    }
}
