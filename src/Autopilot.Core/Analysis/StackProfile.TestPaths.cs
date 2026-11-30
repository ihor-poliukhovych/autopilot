using Autopilot.Core.Config;
using Autopilot.Core.Paths;

namespace Autopilot.Core.Analysis;

public sealed partial class StackFacts
{
    /// <summary>How many files in the folder match any of the patterns.</summary>
    public int CountMatching(IReadOnlyList<string> patterns) => _index.Files.Count(f => GlobMatcher.IsMatch(f.Path, patterns));
}

public static partial class StackProfile
{
    /// <summary>Glob patterns that mark a test file, each with how many files in the folder match it today.</summary>
    internal static IReadOnlyList<Detected> TestPaths(FolderIndex index, IReadOnlyList<DetectedStack> stacks, List<string> warnings)
    {
        var kinds = stacks.Select(s => s.Kind).Distinct(StringComparer.Ordinal).ToList();
        if (kinds.Count == 0 || kinds.All(k => k == "dotnet"))
        {
            // The old defaults, unchanged for .NET.
            return [.. new GateConfig().TestPaths.Select(p => Counted(index, p, "The .NET convention: test projects end in Tests"))];
        }

        var candidates = new List<(string Pattern, string Why)>();
        foreach (var kind in kinds)
        {
            candidates.AddRange(kind switch
            {
                "dotnet" => new GateConfig().TestPaths.Select(p => (p, "The .NET convention: test projects end in Tests")),
                "node" =>
                [
                    ("**/*.test.*", "Specs next to the code (*.test.ts, *.test.tsx, *.test.js)"),
                    ("**/*.spec.*", "Specs next to the code (*.spec.ts, *.spec.js)"),
                    ("**/__tests__/**", "Jest test folders"),
                    ("**/__snapshots__/**", "Snapshot files"),
                    ("**/__mocks__/**", "Jest mock folders"),
                    ("**/e2e/**", "End-to-end test folders"),
                    ("**/cypress/**", "Cypress tests"),
                    ("**/test/**", "Test folders"),
                    ("**/tests/**", "Test folders"),
                ],
                "python" => [("**/tests/**", "Python test folders"), ("**/test_*.py", "pytest files"), ("**/*_test.py", "pytest files")],
                "go" => [("**/*_test.go", "Go test files")],
                "rust" => [("**/tests/**", "Rust integration tests")],
                "maven" or "gradle" => [("**/src/test/**", "The Maven and Gradle test folder"), ("**/*Test.java", "JUnit test classes"), ("**/*Test.kt", "JUnit test classes")],
                _ => [],
            });
        }

        var all = candidates.DistinctBy(c => c.Pattern, StringComparer.Ordinal).Select(c => Counted(index, c.Pattern, c.Why)).ToList();
        var matched = all.Where(d => d.Confidence == Confidence.High).ToList();
        if (matched.Count > 0)
        {
            return matched;
        }

        warnings.Add("No existing file looks like a test, so the rule \"a source change must come with a test change\" cannot be met yet. Check the test file patterns, or turn the rule off.");
        return [.. all.Where(d => !d.Value.StartsWith("**/__", StringComparison.Ordinal))];
    }

    private static Detected Counted(FolderIndex index, string pattern, string why)
    {
        var count = index.Files.Count(f => GlobMatcher.IsMatch(f.Path, [pattern]));
        return count > 0
            ? new Detected(pattern, $"{why}; {count} file(s) match today", Confidence.High)
            : new Detected(pattern, $"{why}; no file matches yet", Confidence.Low);
    }
}
