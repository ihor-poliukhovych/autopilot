using System.Text.RegularExpressions;

namespace Autopilot.Core.Git;

/// <summary>Removes agent trailers from a commit message: <c>Co-Authored-By:</c> lines and "Generated with ..." lines.</summary>
public static partial class AgentTrailers
{
    [GeneratedRegex(@"^\s*(co-authored-by\s*:.*|(🤖\s*)?generated\s+(with|by)\b.*)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailerLine();

    /// <summary>The message without those lines and without the blank lines they leave at the end.</summary>
    public static string Strip(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return message ?? string.Empty;
        }

        var lines = message.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        var kept = lines.Where((l, i) => i == 0 || !TrailerLine().IsMatch(l)).ToList();
        if (kept.Count == lines.Count)
        {
            return message;
        }

        while (kept.Count > 1 && string.IsNullOrWhiteSpace(kept[^1]))
        {
            kept.RemoveAt(kept.Count - 1);
        }

        return string.Join('\n', kept);
    }
}
