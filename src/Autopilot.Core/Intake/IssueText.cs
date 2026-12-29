using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Intake;

/// <summary>
/// Makes the text of a GitHub issue safe to keep as task text. The text is written by anyone, so it is data: comments
/// and hidden elements are removed, invisible characters are dropped, the length is capped, and the whole text is
/// quoted so no line of it can act as a task field (for example a "Paths:" line).
/// </summary>
public static partial class IssueText
{
    public const int MaxTitleLength = 200;
    public const int MaxBodyLength = 8000;

    public static string Title(string? title)
    {
        var clean = Visible(StripHidden(title ?? string.Empty));
        clean = WhitespaceRun().Replace(clean, " ").Trim();
        if (clean.Length == 0)
        {
            clean = "(untitled issue)";
        }

        return Cap(clean, MaxTitleLength);
    }

    /// <summary>The issue text as a quoted block, capped. Empty text gives an empty string.</summary>
    public static string Body(string? body)
    {
        var clean = Visible(StripHidden(body ?? string.Empty)).Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (clean.Length == 0)
        {
            return string.Empty;
        }

        var capped = clean.Length > MaxBodyLength;
        clean = Cap(clean, MaxBodyLength);
        var quoted = string.Join('\n', clean.Split('\n').Select(line => line.Length == 0 ? ">" : "> " + line));
        return capped ? quoted + "\n>\n> (The issue text was cut here.)" : quoted;
    }

    /// <summary>The start of the issue text as plain text for a card: cleaned as in <see cref="Body"/>, not quoted, cut with a marker.</summary>
    public static string Excerpt(string? body)
    {
        var clean = Visible(StripHidden(body ?? string.Empty)).Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        return clean.Length <= MaxExcerptLength ? clean : Cap(clean, MaxExcerptLength) + CutMarker;
    }

    public const int MaxExcerptLength = 600;
    public const string CutMarker = " … (cut)";

    /// <summary>Removes HTML comments, link-reference comments and elements that a reader of the page cannot see.</summary>
    public static string StripHidden(string text)
    {
        var result = text;
        // Run until stable: removing one piece may join the halves of another.
        for (var i = 0; i < 5; i++)
        {
            var before = result;
            result = HtmlComment().Replace(result, string.Empty);
            result = UnterminatedComment().Replace(result, string.Empty);
            result = HiddenElement().Replace(result, string.Empty);
            result = ReferenceComment().Replace(result, string.Empty);
            if (result == before)
            {
                break;
            }
        }

        return result;
    }

    /// <summary>Drops control characters (except line breaks and tabs) and invisible format characters such as zero-width and bidirectional marks.</summary>
    public static string Visible(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (ch is '\n' or '\r' or '\t')
            {
                builder.Append(ch);
                continue;
            }

            var category = char.GetUnicodeCategory(ch);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned || IsInvisible(ch))
            {
                continue;
            }

            builder.Append(ch);
        }

        return builder.ToString();
    }

    /// <summary>Zero-width, bidirectional and joiner characters, by code point (some are not "format" characters in every Unicode table).</summary>
    private static bool IsInvisible(char ch) =>
        ch is >= (char)0x200B and <= (char)0x200F or >= (char)0x202A and <= (char)0x202E or >= (char)0x2060 and <= (char)0x206F
        or (char)0xFEFF or (char)0x00AD or (char)0x180E or (char)0x034F;

    private static string Cap(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        var end = max;
        if (char.IsHighSurrogate(text[end - 1]))
        {
            end--;
        }

        return text[..end].TrimEnd();
    }

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex HtmlComment();

    [GeneratedRegex(@"<!--.*\z", RegexOptions.Singleline)]
    private static partial Regex UnterminatedComment();

    [GeneratedRegex(@"<(?<tag>[a-zA-Z][a-zA-Z0-9]*)\b[^>]*(?:\bhidden\b|display\s*:\s*none|visibility\s*:\s*hidden|font-size\s*:\s*0|opacity\s*:\s*0)[^>]*>.*?</\k<tag>\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex HiddenElement();

    [GeneratedRegex(@"^\s*\[(?://|comment)\]\s*:\s*[#<].*$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex ReferenceComment();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRun();
}
