using System.Globalization;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Paths;

namespace Autopilot.Core.Gate;

/// <summary>The size of one merged change the way the gate counts it: files and lines outside the test paths.</summary>
public sealed record ChangeSize(int SourceFiles, int SourceLines);

/// <summary>
/// One gate limit that the repository's history does not fit: <paramref name="Percentile90"/> of the last
/// <paramref name="Changes"/> merged changes is above <paramref name="Limit"/>; <paramref name="Suggested"/> fits them.
/// </summary>
public sealed record GateLimitHint(string Field, string What, int Percentile90, int Limit, int Suggested, int Changes)
{
    /// <summary>Where the limit comes from, as <see cref="GateLimitResolver"/> names it.</summary>
    public string Source { get; init; } = GateLimitResolver.DefaultSource;
}

/// <summary>
/// Reads the recent merged changes of the base branch (first-parent commits) and compares their size with the gate
/// limits. Only advice for the settings page; the gate itself does not use it.
/// </summary>
public static class GateHistory
{
    /// <summary>How many first-parent commits are read.</summary>
    public const int DefaultCount = 50;

    /// <summary>With fewer changes than this the history is too short to judge, and no hint is given.</summary>
    public const int MinimumChanges = 5;

    private const char CommitMark = '\u0001';

    /// <summary>
    /// The size of each of the last <paramref name="count"/> first-parent commits of <paramref name="revision"/>.
    /// A merge commit counts as the whole change it brought in. Empty when git fails or there is no history. Never throws.
    /// </summary>
    public static async Task<IReadOnlyList<ChangeSize>> ReadAsync(string repositoryFolder, string revision, IReadOnlyList<string> testPaths, int count = DefaultCount, CancellationToken ct = default)
    {
        try
        {
            var result = await GitClient.RunAsync(repositoryFolder,
            [
                "-c", "core.quotepath=false", "log", "--first-parent", "-m", "--no-renames", "--numstat",
                "--format=" + CommitMark + "%H", "-n", count.ToString(CultureInfo.InvariantCulture), revision, "--",
            ], ct).ConfigureAwait(false);
            return result.Succeeded ? Parse(result.StandardOutput, testPaths) : [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    /// <summary>Parses <c>git log --numstat</c> output whose commits start with U+0001. Commits that change no file are left out.</summary>
    public static IReadOnlyList<ChangeSize> Parse(string log, IReadOnlyList<string> testPaths)
    {
        var sizes = new List<ChangeSize>();
        foreach (var commit in log.Split(CommitMark, StringSplitOptions.RemoveEmptyEntries))
        {
            int files = 0, lines = 0, any = 0;
            foreach (var line in commit.Split('\n').Skip(1))
            {
                var parts = line.TrimEnd('\r').Split('\t', 3);
                if (parts.Length < 3 || parts[2].Length == 0)
                {
                    continue;
                }

                any++;
                if (GlobMatcher.IsMatch(parts[2], testPaths))
                {
                    continue;
                }

                files++;
                lines += (int.TryParse(parts[0], out var added) ? added : 0) + (int.TryParse(parts[1], out var removed) ? removed : 0);
            }

            if (any > 0)
            {
                sizes.Add(new ChangeSize(files, lines));
            }
        }

        return sizes;
    }

    /// <summary>The 90th percentile by the nearest-rank method. 0 for no values.</summary>
    public static int Percentile90(IEnumerable<int> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count == 0 ? 0 : sorted[(int)Math.Ceiling(0.9 * sorted.Count) - 1];
    }

    /// <summary>
    /// A hint for each limit whose 90th percentile over <paramref name="changes"/> is above the limit. None when the
    /// history is within the limits or shorter than <paramref name="minimum"/> changes.
    /// </summary>
    public static IReadOnlyList<GateLimitHint> Hints(IReadOnlyList<ChangeSize> changes, GateConfig gate, int minimum = MinimumChanges)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(gate);
        if (changes.Count < minimum)
        {
            return [];
        }

        var limits = GateLimitResolver.Resolve(null, gate);
        var hints = new List<GateLimitHint>();
        var files = Percentile90(changes.Select(c => c.SourceFiles));
        if (files > limits.MaxFilesChanged)
        {
            hints.Add(new GateLimitHint("gate.maxFilesChanged", "files changed", files, limits.MaxFilesChanged, Math.Clamp(files, 1, 200), changes.Count) { Source = limits.FilesSource });
        }

        var lines = Percentile90(changes.Select(c => c.SourceLines));
        if (lines > limits.MaxSourceLinesChanged)
        {
            hints.Add(new GateLimitHint("gate.maxSourceLinesChanged", "source lines changed", lines, limits.MaxSourceLinesChanged, Math.Clamp(RoundUp(lines), 10, 5000), changes.Count) { Source = limits.SourceLinesSource });
        }

        return hints;
    }

    private static int RoundUp(int value) => value <= 10 ? value : (int)Math.Ceiling(value / 10.0) * 10;
}
