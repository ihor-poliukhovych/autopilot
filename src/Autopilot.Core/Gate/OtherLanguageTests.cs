using Autopilot.Core.Facts;
using Autopilot.Core.Impact;
using Autopilot.Core.Paths;

namespace Autopilot.Core.Gate;

/// <summary>
/// Test files that a <c>dotnet test</c> command cannot run: web code (ADR 0264) and Python (ADR 0336). The facts and the gate
/// both ask here, so they cannot disagree about which change was not judged on the base.
/// </summary>
public static class OtherLanguageTests
{
    private static readonly string[] Python = [".py"];

    /// <summary>The files under <paramref name="testPaths"/> that gained a line.</summary>
    public static IReadOnlyList<string> Added(IReadOnlyList<FileChange> changes, IReadOnlyList<string> testPaths) =>
        [.. changes.Where(c => c.Kind != FileChangeKind.Deleted && c.AddedLines > 0 && GlobMatcher.IsMatch(c.Path, testPaths)).Select(c => c.Path)];

    /// <summary>True for a file in a language the .NET test run does not judge. A data file, a project file or a .NET source is not one.</summary>
    public static bool IsOther(string path) => HasExtension(path, ReferenceGraph.Extensions) || HasExtension(path, Python);

    /// <summary>
    /// What the base run is when no changed test file declares a test class: an empty list for a .NET stack when an added test
    /// file is one the gate judges (it rejects the change), and null (unknown) for another stack, when no test file gained a
    /// line, or when all that did are in another language.
    /// </summary>
    public static IReadOnlyList<BaseTestResult>? WithoutTestClass(IReadOnlyList<FileChange> changes, IReadOnlyList<string> testPaths, string testCommand) =>
        TrxTestCounts.IsPlainDotnetTest(testCommand) && Added(changes, testPaths).Any(p => !IsOther(p)) ? [] : null;

    /// <summary>
    /// The Python test files that hold a change for a person: the test command is .NET, every added test file is in another
    /// language and at least one is Python, so nothing ran them. Empty when the change is not held for this.
    /// </summary>
    public static IReadOnlyList<string> HeldForPerson(IReadOnlyList<FileChange> changes, IReadOnlyList<string> testPaths, string testCommand)
    {
        if (!TrxTestCounts.IsPlainDotnetTest(testCommand))
        {
            return [];
        }

        var added = Added(changes, testPaths);
        return added.All(IsOther) ? [.. added.Where(p => HasExtension(p, Python))] : [];
    }

    private static bool HasExtension(string path, string[] extensions) => extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
}
