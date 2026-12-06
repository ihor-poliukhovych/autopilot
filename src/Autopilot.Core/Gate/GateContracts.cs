namespace Autopilot.Core.Gate;

public enum FileChangeKind
{
    Added,
    Modified,
    Deleted,
    Renamed,
}

/// <summary>
/// One file in the diff between the base commit and the agent branch. <paramref name="Binary"/> is true
/// when git counts no lines for it (numstat shows "-"), so the line limits cannot see its size.
/// </summary>
public sealed record FileChange(string Path, FileChangeKind Kind, int AddedLines, int RemovedLines, string? OldPath = null, bool Binary = false, bool IsSymlink = false, bool IsSubmodule = false);

/// <summary>Facts the gate collected itself by running build and tests on a clean checkout.</summary>
public sealed record TestFacts(
    bool BuildSucceeded,
    bool TestsSucceeded,
    int TestCountBefore,
    int TestCountAfter,
    /// <summary>Tests newly marked as skipped by the change (for example a new Skip = "...").</summary>
    int SkipsAdded,
    string Log,
    /// <summary>False when no supported test report was found for the base or the branch run.</summary>
    bool TestCountsKnown = true)
{
    /// <summary>
    /// Set when the gate did not build or test at all because its rejection was already known from the evidence
    /// (ADR 0052): the text says why. The other facts are then empty and no <c>tests.*</c> rule reads them.
    /// </summary>
    public string? NotRun { get; init; }

    /// <summary>
    /// True when the branch's test command ended without complete results (stopped, killed or crashed): it failed, yet
    /// its result files name no failed test, or fewer result files were written than for the base (ADR 0052). The counts
    /// of such a run are not a fact about the branch.
    /// </summary>
    public bool TestsCutOff { get; init; }

    /// <summary>How long the gate waited for another task's build and test of the same base. Not the gate's own work.</summary>
    public TimeSpan Waited { get; init; }

    /// <summary>When that waiting began; null when the gate did not wait.</summary>
    public DateTimeOffset? WaitStarted { get; init; }
}

public sealed record GateInput(
    IReadOnlyList<FileChange> Changes,
    TestFacts Tests,
    Evidence Evidence);

public enum GateOutcome
{
    Passed,
    Rejected,
}

public sealed record GateFinding(string RuleId, string Message, bool HighRisk = false);

public sealed record GateDecision(GateOutcome Outcome, IReadOnlyList<GateFinding> Findings)
{
    /// <summary>Notes that do not reject the change, for example "test count unknown".</summary>
    public IReadOnlyList<GateFinding> Warnings { get; init; } = [];

    public bool HighRisk => Findings.Any(f => f.HighRisk);
}
