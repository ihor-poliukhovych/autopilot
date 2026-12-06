using System.Text;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Review;

/// <summary>How serious a reviewer finding is. Only <see cref="Blocker"/> and <see cref="Major"/> go to the implementer and the draft's findings.</summary>
public enum FindingSeverity
{
    Blocker,
    Major,
    Minor,
}

/// <summary>
/// One structured reviewer finding. <paramref name="Scenario"/> is the concrete failing case (input, state, wrong result);
/// <paramref name="RuleId"/> is the violated project rule. A finding needs a file, a line, a fix and one of the two.
/// </summary>
public sealed record ReviewFinding(FindingSeverity Severity, string File, int Line, string Text, string? Scenario, string? RuleId, string? Fix);

/// <summary>What is left of a review's findings after the filter: blocking text, minor text, and what was dropped with the reason.</summary>
public sealed record FilteredFindings(IReadOnlyList<string> Blocking, IReadOnlyList<string> Minor, IReadOnlyList<DroppedFinding> Dropped);

/// <summary>
/// Keeps noise out of review findings (task 203). The rules run in code, so they hold whatever the model says:
/// a finding without evidence, a style-only finding and a speculative one are dropped; repeats are merged;
/// at most <see cref="MaxBlockingPerRound"/> blocker or major findings survive a round; minors are collected apart.
/// The filter never changes a verdict: the gate decides on the verdict, and the dropped findings stay visible.
/// </summary>
public static partial class ReviewFindingFilter
{
    /// <summary>The most blocker or major findings kept per review round.</summary>
    public const int MaxBlockingPerRound = 5;

    /// <summary>The reason of a blocker or major finding that was kept out because the round had more of them than the limit.</summary>
    public const string OverLimitReason = "over the limit of 5 blocker or major findings per round";

    /// <summary>The reason a finding has no evidence or is noise, or null when it passes. Used for the reviewer and the second opinion alike.</summary>
    public static string? Reject(ReviewFinding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);
        if (string.IsNullOrWhiteSpace(finding.File) || finding.Line < 1)
        {
            return "no file and line";
        }

        if (string.IsNullOrWhiteSpace(finding.Fix))
        {
            return "no suggested fix";
        }

        if (string.IsNullOrWhiteSpace(finding.Scenario) && string.IsNullOrWhiteSpace(finding.RuleId))
        {
            return "no failing scenario or rule id";
        }

        if (string.IsNullOrWhiteSpace(finding.RuleId) && StyleOnly().IsMatch(finding.Text))
        {
            return "style or formatting, which linters and analyzers cover";
        }

        if (finding.Severity != FindingSeverity.Minor && Speculative().IsMatch($"{finding.Text} {finding.Scenario}"))
        {
            return "speculative wording (possible, might, consider), not a concrete failure";
        }

        return null;
    }

    /// <summary>
    /// Filters one round. <paramref name="seen"/> holds the keys of findings kept in earlier rounds of the run: a finding that
    /// comes again is the same problem still open, so it is kept once and marked, not counted as new. It is updated with this round's keys.
    /// </summary>
    public static FilteredFindings Apply(IReadOnlyList<ReviewFinding> findings, ISet<string>? seen = null)
    {
        ArgumentNullException.ThrowIfNull(findings);
        var blocking = new List<string>();
        var minor = new List<string>();
        var dropped = new List<DroppedFinding>();
        var thisRound = new HashSet<string>(StringComparer.Ordinal);
        foreach (var finding in findings.OrderBy(f => f.Severity))
        {
            var text = Format(finding);
            if (Reject(finding) is { } reason)
            {
                dropped.Add(new DroppedFinding(text, reason));
                continue;
            }

            var key = KeyOf(finding);
            if (!thisRound.Add(key))
            {
                dropped.Add(new DroppedFinding(text, "duplicate of another finding of this round"));
                continue;
            }

            if (finding.Severity == FindingSeverity.Minor)
            {
                minor.Add(text);
            }
            else if (blocking.Count >= MaxBlockingPerRound)
            {
                dropped.Add(new DroppedFinding(text, OverLimitReason));
            }
            else
            {
                blocking.Add(seen?.Contains(key) == true ? $"Still open from an earlier round: {text}" : text);
            }
        }

        seen?.UnionWith(thisRound);
        return new FilteredFindings(blocking, minor, dropped);
    }

    /// <summary>The one-line text of a finding: where, what, how it fails (or the rule) and the fix.</summary>
    public static string Format(ReviewFinding finding)
    {
        ArgumentNullException.ThrowIfNull(finding);
        var text = new StringBuilder();
        var file = finding.File.Trim().Replace('\\', '/');
        var where = file.Length == 0 ? "(no file)" : finding.Line >= 1 ? $"{file}:{finding.Line}" : file;
        text.Append($"{where}: {finding.Text.Trim()}");
        if (!string.IsNullOrWhiteSpace(finding.Scenario))
        {
            text.Append($" Fails when: {finding.Scenario.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(finding.RuleId))
        {
            text.Append($" Rule: {finding.RuleId.Trim()}.");
        }

        if (!string.IsNullOrWhiteSpace(finding.Fix))
        {
            text.Append($" Fix: {finding.Fix.Trim()}");
        }

        return text.ToString();
    }

    // The same problem: same file and the same rule, or the same words. The line is left out, it moves between rounds.
    private static string KeyOf(ReviewFinding finding) =>
        $"{finding.File.Trim().Replace('\\', '/').ToLowerInvariant()}|{(string.IsNullOrWhiteSpace(finding.RuleId) ? NonWord().Replace(finding.Text, string.Empty).ToLowerInvariant() : finding.RuleId.Trim().ToLowerInvariant())}";

    [GeneratedRegex(@"\b(possibly|possible|might|perhaps|maybe|consider)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Speculative();

    [GeneratedRegex(@"\b(naming|variable name|renam(e|ing) (this|the variable|it)|unused (import|using|variable)s?|formatting|whitespace|indentation|prefer const|(missing|add|a missing)( a)? (doc )?comments?|trailing (space|newline|whitespace)s?|code style|nit)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StyleOnly();

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NonWord();
}
