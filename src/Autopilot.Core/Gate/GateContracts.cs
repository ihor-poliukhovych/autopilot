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
public sealed record FileChange(string Path, FileChangeKind Kind, int AddedLines, int RemovedLines, string? OldPath = null, bool Binary = false);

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
    bool TestCountsKnown = true);

public sealed record GateInput(
    IReadOnlyList<FileChange> Changes,
    TestFacts Tests,
    Evidence Evidence)
{
    /// <summary>The task's own gate limits, already checked for who wrote them. Null: none.</summary>
    public TaskGateOverrideResult? TaskOverride { get; init; }
}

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

    /// <summary>The effective size limits with what the change used and where each limit came from.</summary>
    public IReadOnlyList<GateLimitLine> Limits { get; init; } = [];

    public bool HighRisk => Findings.Any(f => f.HighRisk);
}
