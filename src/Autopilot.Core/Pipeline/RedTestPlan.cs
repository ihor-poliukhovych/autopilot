using Autopilot.Core.Config;
using Autopilot.Core.Paths;
using Autopilot.Core.Prompts;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// The decisions of the test-first red-test step that need no agent: when it is skipped, which paths it may write and
/// which changed files break that limit. Pure, so they are tested without a run.
/// </summary>
public static class RedTestPlan
{
    /// <summary>The id of the red-test step in a run.</summary>
    public const string StepId = "red-test";

    /// <summary>
    /// Why the red-test step has nothing to do for this task, or null when it runs. Checked in order: no test command,
    /// no test path, a task that changes no code or test path, no acceptance criterion, a slice plan, a retry that continues
    /// an earlier attempt (its tests exist already).
    /// </summary>
    public static string? SkipReason(AutopilotConfig config, TriageResult triage, bool continuesEarlierAttempt = false)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(triage);
        if (string.IsNullOrWhiteSpace(config.Commands?.Test))
        {
            return "the project has no test command";
        }

        if (TestPaths(config).Count == 0)
        {
            return "the project has no test path";
        }

        if (triage.WritePaths is { Count: > 0 } expected && !TouchesCodeOrTests(expected, config))
        {
            return "the task changes no code or test path";
        }

        if (triage.AcceptanceCriteria.Count(c => !string.IsNullOrWhiteSpace(c)) == 0
            && (triage.AcceptanceTests ?? []).Count(c => !string.IsNullOrWhiteSpace(c)) == 0)
        {
            return "nothing testable: triage gave no acceptance criterion";
        }

        if (triage.Slices is { Count: >= OutputParser.MinSlices })
        {
            return "the task runs as a slice plan, and every slice must build and pass its tests, so a failing test cannot come first";
        }

        if (continuesEarlierAttempt)
        {
            return "this retry continues an earlier attempt that already has its tests";
        }

        return null;
    }

    /// <summary>The globs the red-test step may write: the project's test paths, without blanks.</summary>
    public static IReadOnlyList<string> TestPaths(AutopilotConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return [.. (config.Gate?.TestPaths ?? []).Where(p => !string.IsNullOrWhiteSpace(p))];
    }

    /// <summary>The changed files (project-relative) that no test path matches: what the step may not write.</summary>
    public static IReadOnlyList<string> OutsideTestPaths(IEnumerable<string> changedFiles, IReadOnlyList<string> testPaths)
    {
        ArgumentNullException.ThrowIfNull(changedFiles);
        ArgumentNullException.ThrowIfNull(testPaths);
        return [.. changedFiles.Where(f => !GlobMatcher.IsMatch(f.Replace('\\', '/'), testPaths))];
    }

    // The expected write paths of triage touch code or tests when one of them can overlap a writable or a test path.
    // Compared by the fixed part before the first wildcard, so "docs/**" does not and "src/Foo/**" or "**/*.cs" does.
    private static bool TouchesCodeOrTests(IReadOnlyList<string> expected, AutopilotConfig config)
    {
        var known = config.WritablePaths.Concat(TestPaths(config)).Select(Prefix).ToList();
        return expected.Any(path =>
        {
            var prefix = Prefix(path);
            return known.Any(k => k.StartsWith(prefix, StringComparison.Ordinal) || prefix.StartsWith(k, StringComparison.Ordinal));
        });
    }

    private static string Prefix(string pattern)
    {
        var normal = pattern.Trim().Replace('\\', '/');
        var wildcard = normal.IndexOfAny(['*', '?', '[', '{']);
        return wildcard < 0 ? normal : normal[..wildcard];
    }
}
