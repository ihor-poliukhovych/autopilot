using System.Globalization;
using System.Text;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Local;

/// <summary>One file the reviewer should open early, and why. Chosen by code, never by a model.</summary>
public sealed record ReviewFile(string Path, int Added, int Removed, string Reason);

/// <summary>
/// The "Review guide" of a draft pull request: where to look first (files from the diff, gate findings with high risk
/// first, then the implementer's doubts), the doubts and the tests that prove the change. Plain code; the output is
/// bounded so it survives the pull request description cut.
/// </summary>
public static class ReviewGuide
{
    public const string Heading = "Review guide";
    public const int MaxFiles = 5;
    public const int MaxDoubts = 5;
    public const int MaxTests = 5;
    private const int MaxLine = 160;

    /// <summary>Picks up to <see cref="MaxFiles"/> files: high-risk findings, other findings, doubts, then the biggest source changes; tests last.</summary>
    public static IReadOnlyList<ReviewFile> SelectFiles(string diff, GateDecision decision, IReadOnlyList<string>? doubts)
    {
        var files = ParseDiff(diff);
        var scored = new List<(ReviewFile File, int Score)>();
        foreach (var (path, added, removed) in files)
        {
            var score = 0;
            var reason = "changed";
            var high = decision.Findings.FirstOrDefault(f => f.HighRisk && Mentions(f.Message, path));
            if (high is not null)
            {
                score = 400;
                reason = $"high-risk finding [{high.RuleId}]";
            }
            else if (decision.Findings.Concat(decision.Warnings).FirstOrDefault(f => Mentions(f.Message, path)) is { } finding)
            {
                score = 300;
                reason = $"gate finding [{finding.RuleId}]";
            }
            else if (doubts?.Any(d => Mentions(d, path)) == true)
            {
                score = 200;
                reason = "named in a doubt";
            }
            else if (!IsTest(path))
            {
                score = 100;
                reason = "largest source change";
            }

            scored.Add((new ReviewFile(path, added, removed, reason), score));
        }

        return scored
            .OrderByDescending(s => s.Score)
            .ThenByDescending(s => s.File.Added + s.File.Removed)
            .ThenBy(s => s.File.Path, StringComparer.Ordinal)
            .Take(MaxFiles)
            .Select(s => s.File)
            .ToList();
    }

    public const int MaxWordingChars = 600;

    /// <summary>The prompt of the wording step: only the facts code selected (files, doubts, tests). The model cannot see the diff.</summary>
    public static string FactsPrompt(string diff, GateDecision decision, SelfReview? selfReview)
    {
        var text = new StringBuilder();
        text.AppendLine("Write the opening of the review guide from these facts. Do not add other files or facts.");
        text.AppendLine();
        text.AppendLine("## Files to look at, in order");
        text.AppendLine();
        var files = SelectFiles(diff, decision, selfReview?.Doubts);
        if (files.Count == 0)
        {
            text.AppendLine("- (no changed files found)");
        }

        foreach (var file in files)
        {
            text.AppendLine($"- {file.Path} (+{file.Added.ToString(CultureInfo.InvariantCulture)}/-{file.Removed.ToString(CultureInfo.InvariantCulture)}): {file.Reason}");
        }

        text.AppendLine();
        AppendSection(text, "## Doubts of the implementer", selfReview?.Doubts, MaxDoubts);
        AppendSection(text, "## Tests that prove it", selfReview?.TestsThatProveIt, MaxTests);
        return text.ToString();
    }

    /// <summary>The prose of a wording answer: one paragraph, no headings or list marks, cut to <see cref="MaxWordingChars"/>. Null when there is none.</summary>
    public static string? CleanWording(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var lines = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#') && !l.StartsWith("```", StringComparison.Ordinal));
        var line = string.Join(' ', lines).Trim();
        if (line.Length == 0)
        {
            return null;
        }

        return line.Length > MaxWordingChars ? line[..MaxWordingChars].TrimEnd() + "..." : line;
    }

    /// <param name="wording">Prose a model wrote from <see cref="FactsPrompt"/>. Null or empty: the wording made by code (the line below).</param>
    public static string Render(string diff, GateDecision decision, SelfReview? selfReview, string? wording = null)
    {
        var text = new StringBuilder();
        text.AppendLine($"## {Heading}");
        text.AppendLine();
        if (CleanWording(wording) is { } prose)
        {
            text.AppendLine(prose);
            text.AppendLine();
        }

        text.AppendLine("Where to look first (picked by code from the diff and the gate findings):");
        text.AppendLine();
        var files = SelectFiles(diff, decision, selfReview?.Doubts);
        if (files.Count == 0)
        {
            text.AppendLine("- (no changed files found)");
        }

        foreach (var file in files)
        {
            text.AppendLine($"- `{file.Path}` (+{file.Added.ToString(CultureInfo.InvariantCulture)}/-{file.Removed.ToString(CultureInfo.InvariantCulture)}): {file.Reason}");
        }

        text.AppendLine();
        AppendSection(text, "Decisions and doubts:", selfReview?.Doubts, MaxDoubts);
        AppendSection(text, "Tests that prove it:", selfReview?.TestsThatProveIt, MaxTests);
        return text.ToString();
    }

    private static void AppendSection(StringBuilder text, string title, IReadOnlyList<string>? items, int max)
    {
        text.AppendLine(title);
        text.AppendLine();
        if (items is null || items.Count == 0)
        {
            text.AppendLine("- (none)");
        }
        else
        {
            foreach (var item in items.Take(max))
            {
                var line = string.Join(' ', item.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)).Trim();
                text.AppendLine($"- {(line.Length > MaxLine ? line[..MaxLine] + "..." : line)}");
            }

            if (items.Count > max)
            {
                text.AppendLine($"- (and {(items.Count - max).ToString(CultureInfo.InvariantCulture)} more below)");
            }
        }

        text.AppendLine();
    }

    private static bool Mentions(string text, string path) =>
        text.Contains(path, StringComparison.OrdinalIgnoreCase) ||
        text.Contains(path.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);

    private static bool IsTest(string path) =>
        path.Split('/').Any(p => p.Equals("tests", StringComparison.OrdinalIgnoreCase) || p.Equals("test", StringComparison.OrdinalIgnoreCase) || p.EndsWith("Tests", StringComparison.Ordinal))
        || path.EndsWith("Tests.cs", StringComparison.Ordinal) || path.EndsWith("Test.cs", StringComparison.Ordinal)
        || path.Contains(".test.", StringComparison.Ordinal) || path.Contains(".spec.", StringComparison.Ordinal);

    private static List<(string Path, int Added, int Removed)> ParseDiff(string diff)
    {
        var result = new List<(string Path, int Added, int Removed)>();
        string? path = null;
        int added = 0, removed = 0;
        var inHunk = false;
        void Flush()
        {
            if (path is not null)
            {
                result.Add((path, added, removed));
            }
        }

        foreach (var raw in (diff ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (raw.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                Flush();
                added = removed = 0;
                inHunk = false;
                var idx = raw.LastIndexOf(" b/", StringComparison.Ordinal);
                path = idx >= 0 ? raw[(idx + 3)..].Trim('"') : null;
            }
            else if (raw.StartsWith("@@", StringComparison.Ordinal))
            {
                inHunk = true;
            }
            else if (inHunk && raw.StartsWith('+'))
            {
                added++;
            }
            else if (inHunk && raw.StartsWith('-'))
            {
                removed++;
            }
        }

        Flush();
        return result;
    }
}
