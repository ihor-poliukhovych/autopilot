using System.Text;

namespace Autopilot.Core.Facts;

/// <summary>One rerun of some failed tests alone: the command that ran and the names that passed in it.</summary>
public sealed record RerunRound(string Command, IReadOnlySet<string> Passed);

/// <summary>
/// What the reruns found: the tests that passed in some rerun (flaky) and the ones that did not (the failure stands
/// for them). A run counts as passed on a rerun only when nothing remains.
/// </summary>
public sealed record RerunOutcome(IReadOnlyList<string> Flaky, IReadOnlyList<string> Remaining)
{
    public static RerunOutcome None(IReadOnlyList<string> failed) => new([], failed);

    public bool Passed => Flaky.Count > 0 && Remaining.Count == 0;
}

/// <summary>
/// The gate's rule for a test that fails on timing: a test in a test file the change does not touch is run again
/// alone, up to <see cref="MaxReruns"/> times, and is flaky when any rerun passes. A test in a file the change
/// touches is never rerun: the change may be why it fails. Every rerun and its result goes to the gate log.
/// </summary>
public static class GateRerun
{
    /// <summary>How many times one failed test is run again alone at most (the branch run of the merge gate).</summary>
    public const int MaxReruns = 3;

    /// <summary>
    /// Whether the test is in a test file the change does not touch: no changed file has a name (without extension and
    /// without a ".test" or ".spec" part) that is a segment of the test's full name, such as its class.
    /// </summary>
    public static bool InUntouchedTestFile(string testName, IReadOnlyList<string> changedPaths)
    {
        ArgumentNullException.ThrowIfNull(testName);
        ArgumentNullException.ThrowIfNull(changedPaths);
        var segments = testName.Split(['.', '+', '/', '\\', ' ', ':', '`'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var path in changedPaths)
        {
            var stem = Path.GetFileNameWithoutExtension(path.Replace('\\', '/'));
            foreach (var marker in new[] { ".test", ".spec", ".tests" })
            {
                if (stem.EndsWith(marker, StringComparison.OrdinalIgnoreCase))
                {
                    stem = stem[..^marker.Length];
                }
            }

            if (stem.Length > 0 && segments.Any(s => string.Equals(s, stem, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Runs the failed tests again alone, at most <paramref name="maxReruns"/> times, only those still failing each time.
    /// <paramref name="changedPaths"/> null means no change is known (the base, an agent's folder): every failed test is
    /// rerun. <paramref name="round"/> runs the given tests alone and returns null when no rerun command can be made.
    /// </summary>
    public static async Task<RerunOutcome> RunAsync(string label, IReadOnlyList<string> failed, IReadOnlyList<string>? changedPaths,
        int maxReruns, Func<IReadOnlyList<string>, Task<RerunRound?>> round, StringBuilder log)
    {
        ArgumentNullException.ThrowIfNull(failed);
        ArgumentNullException.ThrowIfNull(round);
        ArgumentNullException.ThrowIfNull(log);
        var candidates = new List<string>();
        foreach (var test in failed)
        {
            if (changedPaths is not null && !InUntouchedTestFile(test, changedPaths))
            {
                log.AppendLine($"== {label}: {test}: not rerun, its test file is part of the change");
            }
            else
            {
                candidates.Add(test);
            }
        }

        var flaky = new List<string>();
        var pending = candidates;
        for (var attempt = 1; attempt <= maxReruns && pending.Count > 0; attempt++)
        {
            var result = await round(pending).ConfigureAwait(false);
            if (result is null)
            {
                break;
            }

            log.AppendLine($"== {label}: {pending.Count} test(s) failed; running them once more alone: {result.Command} (rerun {attempt} of {maxReruns})");
            var still = new List<string>();
            foreach (var test in pending)
            {
                var passed = result.Passed.Contains(test);
                log.AppendLine($"== {label}: rerun {attempt} of {maxReruns}: {test}: {(passed ? "passed" : "failed")}");
                (passed ? flaky : still).Add(test);
            }

            pending = still;
        }

        var remaining = failed.Where(t => !flaky.Contains(t)).ToList();
        if (flaky.Count > 0)
        {
            log.AppendLine($"== {label}: flaky, passed when run again alone: {string.Join(", ", flaky)}");
        }

        if (remaining.Count > 0)
        {
            log.AppendLine($"== {label}: {(flaky.Count > 0 ? "the other " : "the ")}failed tests failed again: the failure stands: {string.Join(", ", remaining)}.");
        }

        return new RerunOutcome(flaky, remaining);
    }
}
