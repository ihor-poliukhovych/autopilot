using System.Text.RegularExpressions;

namespace Autopilot.Core.Gate;

/// <summary>A changed test file and the classes declared in it.</summary>
public sealed record ChangedTestFile(string Path, IReadOnlyList<string> ClassNames);

/// <summary>
/// Finds the test files a branch added or modified, from the change list the gate gets from git, with the
/// class names declared in each (for a <c>dotnet test --filter FullyQualifiedName~X</c> expression).
/// </summary>
public static partial class ChangedTests
{
    [GeneratedRegex(@"\bclass\s+([A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex ClassRegex();

    /// <summary>
    /// Returns Added, Modified and Renamed (under the new path) test files, in the order of
    /// <paramref name="changes"/>. Deleted files are never returned. A test file that declares no class
    /// (or whose content cannot be read, <paramref name="readContent"/> returning null) is left out.
    /// Class names are unique per file, in order of appearance.
    /// </summary>
    public static IReadOnlyList<ChangedTestFile> Find(IReadOnlyList<FileChange> changes, Func<string, string?> readContent)
    {
        var result = new List<ChangedTestFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in changes)
        {
            if (change.Kind == FileChangeKind.Deleted || !IsTestFile(change.Path)) continue;
            if (!seen.Add(change.Path.Replace('\\', '/'))) continue;
            var content = readContent(change.Path);
            if (content is null) continue;
            var names = ClassRegex().Matches(content).Select(m => m.Groups[1].Value).Distinct().ToList();
            if (names.Count == 0) continue;
            result.Add(new ChangedTestFile(change.Path, names));
        }
        return result;
    }

    /// <summary>A .cs file with a path segment ending in ".Tests", or under a "tests" folder.</summary>
    public static bool IsTestFile(string path)
    {
        if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return false;
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i].EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)
                || segments[i].Equals("tests", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
