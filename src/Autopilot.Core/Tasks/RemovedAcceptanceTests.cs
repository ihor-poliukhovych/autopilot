using System.Text.RegularExpressions;

namespace Autopilot.Core.Tasks;

/// <summary>
/// Acceptance tests that a recorded answer removed from a task (ADR 0246). The task text keeps one line per removed test, so
/// the pool master can be told not to ask for it and a retry note that asks for it is dropped.
/// </summary>
public static class RemovedAcceptanceTests
{
    public const string Prefix = "Removed by a recorded answer, do not ask for it: ";

    private static readonly Regex Sentences = new(@"(?<=[.!?])\s+|\r?\n", RegexOptions.CultureInvariant);

    public static string Line(string test) => Prefix + test.ReplaceLineEndings(" ").Trim();

    /// <summary>
    /// The text of a task after the tests with these numbers are removed from its list (through <see cref="AcceptanceTestsChange"/>),
    /// with one <see cref="Line"/> per removed test added to the story. Also the removed tests and a short description.
    /// </summary>
    public static (string Body, IReadOnlyList<string> Removed, string What) Apply(string? body, IReadOnlyList<int> numbers)
    {
        var (story, items) = AcceptanceTestsSection.Parse(body);
        var (list, what) = new AcceptanceTestsChange { Remove = numbers }.Apply(items);
        var removed = numbers.Distinct().OrderBy(n => n).Select(n => items[n - 1]).ToList();
        var lines = string.Join("\n", removed.Select(Line));
        var newStory = string.IsNullOrWhiteSpace(story) ? lines : story.TrimEnd() + "\n\n" + lines;
        return (AcceptanceTestsSection.Compose(newStory, list), removed, what);
    }

    /// <summary>The removed tests the text names.</summary>
    public static IReadOnlyList<string> Parse(string? body) =>
        string.IsNullOrEmpty(body)
            ? []
            : [.. body.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')
                .Where(l => l.StartsWith(Prefix, StringComparison.Ordinal))
                .Select(l => l[Prefix.Length..].Trim())
                .Where(t => t.Length > 0)];

    /// <summary>The note without the sentences that name a removed test; empty when nothing is left.</summary>
    public static string Filter(string note, IReadOnlyList<string> removed)
    {
        if (removed.Count == 0 || string.IsNullOrWhiteSpace(note))
        {
            return note;
        }

        var normalized = removed.Select(Normalize).Where(t => t.Length > 0).ToList();
        var kept = Sentences.Split(note.Trim()).Where(s => s.Trim().Length > 0 && !normalized.Any(t => Normalize(s).Contains(t, StringComparison.Ordinal)));
        return string.Join(' ', kept).Trim();
    }

    private static string Normalize(string text) =>
        string.Join(' ', text.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim('.', ' ', '`', '"');
}
