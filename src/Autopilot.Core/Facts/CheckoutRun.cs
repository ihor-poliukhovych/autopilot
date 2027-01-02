using Autopilot.Core.Gate;
using Autopilot.Core.Process;

namespace Autopilot.Core.Facts;

/// <summary>The test command of an agent's folder: its result, the whole output, and the tests that only passed when run again alone.</summary>
public sealed record TestCommandRun(bool Succeeded, string Output, IReadOnlyList<string> FlakyTests);

/// <summary>
/// Build and test of one commit on a clean checkout. <see cref="Build"/> and <see cref="Test"/> hold the
/// full output; both are null when the result came from the base cache, and Test is null when the build failed.
/// </summary>
public sealed record CheckoutRun(
    bool BuildSucceeded,
    bool TestsSucceeded,
    TrxCounts Counts,
    ProcessResult? Build,
    ProcessResult? Test,
    string TestCommand,
    bool FromCache = false,
    TestPlan? Plan = null,
    IReadOnlyList<string>? FlakyTests = null,
    bool SetupFailed = false)
{
    /// <summary>How long this run waited for another task's run of the same commit before it had a result. Zero for none.</summary>
    public TimeSpan Waited { get; init; }

    /// <summary>Where a base result came from (ADR 0236): a fresh run, the cache for the base tree, or another task's run. Null for a branch run.</summary>
    public string? BaseSource { get; init; }

    /// <summary>When that waiting began; null when there was none.</summary>
    public DateTimeOffset? WaitStarted { get; init; }

    /// <summary>True when the round stopped after the always-run entries: the counts cover only those tests.</summary>
    public bool EarlyStop { get; init; }

    /// <summary>False when one test project of an affected run reported no executed test (ADR 0296).</summary>
    public bool EveryProjectRanTests { get; init; } = true;

    /// <summary>
    /// The named cause when this run failed because of the computer it ran on, else null (ADR 0346): its test host crashed, or a test
    /// that stands as failed met the inotify limit or the limit of open files. Such a run says nothing about the code.
    /// Null for a run of only the failing tests: it is checked when it is read, and it keeps no report here, so its output must not be searched.
    /// </summary>
    public string? Environment =>
        Test is { TimedOut: true } || BaseSource == GateFactsCollector.FilteredSource ? null
        : Counts.HostCrashed || (!Counts.Found && Test is { Succeeded: false } && BaseRunProof.SaysHostCrashed(Test.Output)) ? BaseRunProof.HostCrashCause
        : Counts.FailedDetails?.FirstOrDefault(d => d.Environment is not null
            && Counts.FailedNames?.Any(n => GateFactsCollector.SameTest(n, d.Name)) != false)?.Environment;

    /// <summary>The names of the tests this run counted (<see cref="TrxCounts.Names"/>); null when unknown.</summary>
    public IReadOnlyList<string>? TestNames => Counts.Names;
}
