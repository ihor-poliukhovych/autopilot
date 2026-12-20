using System.Text.RegularExpressions;
using Autopilot.Core.Paths;

namespace Autopilot.Core.Review;

/// <summary>
/// Harness backstop for reviewer findings the fix round cannot act on: a finding about a file outside the writable and
/// task paths (for example a README) is turned into a note for a person, so it cannot reject the run. A security finding
/// and a finding on a protected path stay blocking wherever they are.
/// </summary>
public static partial class OutOfScopeFindings
{
    /// <summary>The words in front of a finding that was turned into a note.</summary>
    public const string NotePrefix = "Outside the writable paths, for a person (the fix round cannot write there): ";

    private const string StillOpenPrefix = "Still open from an earlier round: ";

    /// <summary>
    /// The review with every finding outside <paramref name="writablePaths"/> and <paramref name="taskPaths"/> moved to its
    /// notes, unless it is a security finding or on a <paramref name="protectedPaths"/> path. When this leaves no finding,
    /// the verdict becomes approve. The same review comes back when nothing moved.
    /// </summary>
    public static ReviewResult Apply(ReviewResult review, IReadOnlyList<string> writablePaths, IReadOnlyList<string>? taskPaths, IReadOnlyList<string> protectedPaths)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(writablePaths);
        ArgumentNullException.ThrowIfNull(protectedPaths);
        var scope = writablePaths.Concat(taskPaths ?? []).ToList();
        var kept = new List<string>();
        var moved = new List<string>();
        foreach (var finding in review.Findings)
        {
            if (IsOutOfScope(finding, scope, protectedPaths))
            {
                moved.Add(NotePrefix + finding);
            }
            else
            {
                kept.Add(finding);
            }
        }

        if (moved.Count == 0)
        {
            return review;
        }

        return review with
        {
            Verdict = kept.Count == 0 ? ReviewVerdict.Approve : review.Verdict,
            Findings = kept,
            Notes = [.. moved, .. review.Notes ?? []],
        };
    }

    /// <summary>The words in front of a finding that can only be fixed on a path the tool policy blocks (ADR 0208).</summary>
    public const string BlockedNotePrefix = "On a path only a person can change (the tool policy blocks it): ";

    /// <summary>
    /// The review with every non-security finding whose file matches <paramref name="blockedPaths"/> (the risk paths and the
    /// protected paths the tool policy blocks) moved to its notes: the fix round cannot write there. A security finding stays.
    /// When no finding is left the verdict becomes approve; <see cref="ForPerson"/> then lists what a person must do.
    /// </summary>
    public static ReviewResult ApplyBlocked(ReviewResult review, IReadOnlyList<string> blockedPaths)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(blockedPaths);
        var kept = new List<string>();
        var moved = new List<string>();
        foreach (var finding in review.Findings)
        {
            if (FileOf(finding) is { } file && !IsSecurity(finding) && GlobMatcher.IsMatch(file, blockedPaths))
            {
                moved.Add(BlockedNotePrefix + finding);
            }
            else
            {
                kept.Add(finding);
            }
        }

        if (moved.Count == 0)
        {
            return review;
        }

        return review with
        {
            Verdict = kept.Count == 0 ? ReviewVerdict.Approve : review.Verdict,
            Findings = kept,
            Notes = [.. moved, .. review.Notes ?? []],
        };
    }

    /// <summary>
    /// The findings a person must handle because they are on a blocked path, when they are all that is open (no finding is left
    /// for a fix round). Empty otherwise.
    /// </summary>
    public static IReadOnlyList<string> ForPerson(ReviewResult? review) =>
        review is { Findings.Count: 0, Notes: { } notes }
            ? [.. notes.Where(n => n.StartsWith(BlockedNotePrefix, StringComparison.Ordinal)).Select(n => n[BlockedNotePrefix.Length..])]
            : [];

    /// <summary>True when the finding names a file outside <paramref name="scope"/>, not on a protected path, and is not about security.</summary>
    public static bool IsOutOfScope(string finding, IReadOnlyList<string> scope, IReadOnlyList<string> protectedPaths)
    {
        ArgumentNullException.ThrowIfNull(finding);
        if (FileOf(finding) is not { } file || IsSecurity(finding))
        {
            return false;
        }

        return !GlobMatcher.IsMatch(file, scope) && !GlobMatcher.IsMatch(file, protectedPaths);
    }

    /// <summary>The file a formatted finding ("path:line: text ...") is about, or null when it names none.</summary>
    public static string? FileOf(string finding)
    {
        ArgumentNullException.ThrowIfNull(finding);
        var text = finding.StartsWith(StillOpenPrefix, StringComparison.Ordinal) ? finding[StillOpenPrefix.Length..] : finding;
        var match = Location().Match(text);
        if (!match.Success)
        {
            return null;
        }

        var file = match.Groups["file"].Value.Trim();
        return file.Length == 0 || file == "(no file)" ? null : file;
    }

    /// <summary>True when the finding is about security: a secret, a credential, authentication or a disabled check.</summary>
    public static bool IsSecurity(string finding) => Security().IsMatch(finding);

    [GeneratedRegex(@"^(?<file>[^\s:][^:]*?)(:\d+)?: ", RegexOptions.CultureInvariant)]
    private static partial Regex Location();

    [GeneratedRegex(@"\b(security|secure|secrets?|credentials?|passwords?|tokens?|api[ -]?keys?|auth\w*|permissions?|injection|xss|csrf|vulnerab\w*|disabled? (check|validation|verification)s?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Security();
}
