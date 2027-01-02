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
    /// Set when the test command picks its projects from the diff (<c>nx affected</c>, turbo <c>...[ref]</c>): the base and the
    /// branch counted different project sets, so the count check is skipped with a warning that carries this text (ADR 0176, ADR 0185: only when the reports name no project both runs tested).
    /// </summary>
    public string? CountsNotComparable { get; init; }

    /// <summary>
    /// For a diff-scoped test command whose reports name their projects: the projects both runs tested. The two test counts
    /// then cover only these projects (ADR 0185). Null for a command that is not scoped by the diff, or when no project is shared.
    /// </summary>
    public IReadOnlyList<string>? CountedProjects { get; init; }

    /// <summary>Changed projects that no test project covers (ADR 0108). Empty when every changed project has a test or the gate scope is full.</summary>
    public IReadOnlyList<string> UncoveredProjects { get; init; } = [];

    /// <summary>With gate.scope "ci" (ADR 0236): the test filter each test project ran with ("project: filter"). Empty for every other scope.</summary>
    public IReadOnlyList<string> TestFilters { get; init; } = [];

    /// <summary>The shell did not start a test command of the branch because its line is too long (issue 973): no test failed.</summary>
    public bool CommandTooLong { get; init; }

    /// <summary>With gate.scope "ci": where the base result came from (a fresh run, the cache, or another task's run). Null for every other scope.</summary>
    public string? BaseResultSource { get; init; }

    /// <summary>
    /// True when the branch's test command ended without complete results (stopped, killed or crashed): it failed, yet
    /// its result files name no failed test, or fewer result files were written than for the base (ADR 0052). The counts
    /// of such a run are not a fact about the branch.
    /// </summary>
    public bool TestsCutOff { get; init; }

    /// <summary>
    /// The full names of the tests that ran on the base, read from the same report files that were counted (ADR 0088).
    /// Null when the names could not be read, for example for a report kind that carries none.
    /// </summary>
    public IReadOnlyList<string>? TestNamesBefore { get; init; }

    /// <summary>The full names of the tests that ran on the branch; null when they could not be read.</summary>
    public IReadOnlyList<string>? TestNamesAfter { get; init; }

    /// <summary>
    /// The tests of the branch's Jest or Vitest report with status; null when the report has none. Used only to match
    /// the acceptance tests the reviewer cited by their test name (not by the added and removed test rules).
    /// </summary>
    public IReadOnlyList<Facts.ReportedTest>? ReportedTestsAfter { get; init; }

    /// <summary>The tests that failed on the base; null when their names are unknown.</summary>
    public IReadOnlyList<string>? FailedTestsBefore { get; init; }

    /// <summary>The tests that failed on the branch; null when their names are unknown.</summary>
    public IReadOnlyList<string>? FailedTestsAfter { get; init; }

    /// <summary>The failed tests of the branch run with the first line of each failure message, read from the same reports; null when none could be read (issue 665).</summary>
    public IReadOnlyList<Facts.FailedTestDetail>? FailedDetailsAfter { get; init; }

    /// <summary>Tests that ran on the branch and not on the base; null when the names of either side are unknown.</summary>
    public IReadOnlyList<string>? AddedTests { get; init; }

    /// <summary>Tests that ran on the base and not on the branch; null when the names of either side are unknown.</summary>
    public IReadOnlyList<string>? RemovedTests { get; init; }

    /// <summary>How long the gate waited for another task's build and test of the same base. Not the gate's own work.</summary>
    public TimeSpan Waited { get; init; }

    /// <summary>When that waiting began; null when the gate did not wait.</summary>
    public DateTimeOffset? WaitStarted { get; init; }

    /// <summary>
    /// How the branch's new or changed test classes behave on the base commit, one entry per class. Null when the branch
    /// added or changed no test file, or the base run was not possible (another stack, a failed setup, a timeout, a crash).
    /// Empty for a .NET change whose changed test files declare no test class, but null when all of them that gained a line are
    /// web code (<c>*.test.tsx</c>, ADR 0264). <c>evidence.test-change</c> reads it (ADR 0191).
    /// </summary>
    public IReadOnlyList<BaseTestResult>? NewTestsOnBase { get; init; }

    /// <summary>
    /// Set when the base commit's own test run has failed tests (ADR 0162): the commit, how many and which. Null when the base is
    /// green or its failures are unknown. The comparison of the branch with the base does not read it.
    /// </summary>
    public BaseRedFact? BaseRed { get; init; }

    /// <summary>Tests of the branch run that failed first and passed when run again alone. Advice only; empty when none.</summary>
    public IReadOnlyList<string> FlakyTests { get; init; } = [];
}

/// <summary>The base commit whose tests fail in the gate's clean checkout: how many, and their names (empty when the report names none).</summary>
public sealed record BaseRedFact(string Commit, int Count, IReadOnlyList<string> Names)
{
    /// <summary>How many names the sentence lists before it only counts the rest.</summary>
    public const int MaxListed = 10;

    /// <summary>The sentence the gate log, gate.json, REJECTED.md and the draft show: "the base is red: N tests".</summary>
    public string Message
    {
        get
        {
            var head = $"the base is red: {Count} {(Count == 1 ? "test" : "tests")}";
            if (Names.Count == 0)
            {
                return head;
            }

            var shown = string.Join(", ", Names.Take(MaxListed));
            return head + $" ({shown}{(Names.Count > MaxListed ? $" and {Names.Count - MaxListed} more" : string.Empty)})";
        }
    }
}

/// <summary>What happened to a new or changed test class when it ran on the base commit.</summary>
public enum BaseTestOutcome
{
    /// <summary>At least one test of the class fails on the base: it tests the new behaviour.</summary>
    FailsOnBase,

    /// <summary>The class builds and all its tests pass on the base.</summary>
    PassesOnBase,

    /// <summary>The base with the class copied in does not build, or its run timed out or gave no result.</summary>
    DoesNotBuildOnBase,

    /// <summary>The filter of <c>commands.test</c> left the class out, so nothing is known about it. It proves nothing.</summary>
    NotRunOnBase,

    /// <summary>The class failed on the base only because of the computer: the inotify limit, the limit of open files or a crashed test host (ADR 0346). It proves nothing.</summary>
    EnvironmentOnBase,
}

/// <summary>One test class from a test file the branch added or changed, and its outcome on the base commit.</summary>
public sealed record BaseTestResult(string ClassName, string File, BaseTestOutcome Outcome);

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

    /// <summary>The effective size limits with what the change used and where each limit came from.</summary>
    public IReadOnlyList<GateLimitLine> Limits { get; init; } = [];

    public bool HighRisk => Findings.Any(f => f.HighRisk);
}
