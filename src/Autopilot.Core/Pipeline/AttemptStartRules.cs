using System.Text.RegularExpressions;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// The marker the pool leaves in the run folder when the pool master rewrote a task as a simpler one and gave it a fresh
/// budget (ADR 0059). The next attempt then starts from the base branch, not from the kept <c>-attempt-N</c> branch of the
/// old text; that branch stays unchanged as a reference. The marker is used once.
/// </summary>
public static class FreshStart
{
    /// <summary>File in the run folder.</summary>
    public const string FileName = "fresh-start.txt";

    /// <summary>Writes the marker. A run folder that cannot be written is not a failure: the attempt then continues as before.</summary>
    public static void Mark(string runFolder, string reason)
    {
        try
        {
            Directory.CreateDirectory(runFolder);
            File.WriteAllText(Path.Combine(runFolder, FileName), reason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only an optimisation of the next attempt.
        }
    }

    /// <summary>Whether the marker is there.</summary>
    public static bool IsMarked(string runFolder) => File.Exists(Path.Combine(runFolder, FileName));

    /// <summary>Removes the marker.</summary>
    public static void Clear(string runFolder)
    {
        try
        {
            File.Delete(Path.Combine(runFolder, FileName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A marker that stays is read again, and ignored when the checkpoint has the same text hash.
        }
    }
}

/// <summary>
/// Failed tests in the output of a test run, and whether one of them is in a file the task touched (ADR 0059). The
/// mapping from a test name to a file is by name: a test belongs to a touched file when its name contains the file's name
/// without the extension. It is a heuristic; a test that matches no touched file counts as untouched.
/// </summary>
public static partial class FailedTestNames
{
    [GeneratedRegex(@"^\s*(?:Failed|FAIL)\s+(\S+)", RegexOptions.Multiline)]
    private static partial Regex FailedLine();

    /// <summary>The names of the failed tests in a <c>dotnet test</c> or a JavaScript runner's output.</summary>
    public static IReadOnlyList<string> Parse(string output) =>
        [.. FailedLine().Matches(output ?? string.Empty).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal)];

    private static string Normalize(string text) => new([.. text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);

    /// <summary>Whether the test is in one of the touched files.</summary>
    public static bool InTouchedFile(string testName, IEnumerable<string> touchedFiles)
    {
        var name = Normalize(testName);
        return touchedFiles
            .Select(f => Normalize(Path.GetFileNameWithoutExtension(f)))
            .Any(stem => stem.Length >= 3 && name.Contains(stem, StringComparison.Ordinal));
    }
}
