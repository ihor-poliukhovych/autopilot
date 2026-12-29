using System.Text;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// The rows of the table tests of a file, each with the test method it belongs to: <c>[InlineData]</c>, <c>[TestCase]</c> and
/// <c>[DataRow]</c> attributes, and the rows of the array given to <c>test.each</c>, <c>it.each</c> (ADR 0313). The expected
/// values of such a test stand in its rows, not in an assertion.
/// </summary>
internal static partial class AssertionStatements
{
    /// <param name="Key">The row without comments and without whitespace outside its strings: two layouts of a row are equal.</param>
    /// <param name="Text">The row as it is shown to a person.</param>
    public readonly record struct Row(string Key, string Text);

    private static readonly HashSet<string> RowAttributes = new(StringComparer.Ordinal) { "InlineData", "TestCase", "DataRow" };

    [GeneratedRegex(@"(?<![\w$.])(?:describe|it|test)(?:\.\w+)*\.each\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex EachCall();

    /// <summary>The rows of the file in order, each with the test method after (C#) or around (a script) it. A row of no test method is left out.</summary>
    public static List<(Owner Owner, Row Row)> Rows(string content, string path)
    {
        var text = content.Replace("\r\n", "\n", StringComparison.Ordinal);
        var script = IsScript(path);
        if (IsPython(path) || !(script ? text.Contains(".each", StringComparison.Ordinal) : text.Contains("Data", StringComparison.Ordinal) || text.Contains("TestCase", StringComparison.Ordinal)))
        {
            return [];
        }

        var lines = Read(content, path, extended: true);
        var scopes = Scopes(lines, path);
        var starts = new List<int>(lines.Count);
        var at = 0;
        foreach (var line in text.Split('\n'))
        {
            starts.Add(at);
            at += line.Length + 1;
        }

        var found = script ? ScriptRows(text, lines, starts) : AttributeRows(text);
        var result = new List<(Owner, Row)>();
        foreach (var (offset, row) in found)
        {
            var line = starts.FindLastIndex(s => s <= offset);
            var owner = scopes.Where(s => script ? s.From == line : s.From >= line).Select(s => ((Owner?)s.Owner)).FirstOrDefault();
            if (owner is not null)
            {
                result.Add((owner, row));
            }
        }

        return result;
    }

    // The rows of an attribute list: "[Theory, InlineData(1, 2)]" holds one.
    private static List<(int At, Row Row)> AttributeRows(string text)
    {
        var rows = new List<(int, Row)>();
        for (var i = 0; i < text.Length; i++)
        {
            var next = SkipTrivia(text, i, script: false);
            if (next != i)
            {
                i = next - 1;
                continue;
            }

            if (text[i] is '"' or '\'')
            {
                i = LiteralEnd(text, i, script: false) - 1;
                continue;
            }

            if (text[i] != '[')
            {
                continue;
            }

            var close = Closing(text, i, script: false);
            if (close < 0)
            {
                break;
            }

            for (var j = i + 1; j < close; j++)
            {
                var skipped = SkipTrivia(text, j, script: false);
                if (skipped != j)
                {
                    j = skipped - 1;
                    continue;
                }

                if (text[j] is '"' or '\'')
                {
                    j = LiteralEnd(text, j, script: false) - 1;
                    continue;
                }

                if (!(char.IsLetter(text[j]) || text[j] == '_') || (j > 0 && (char.IsLetterOrDigit(text[j - 1]) || text[j - 1] is '_' or '.')))
                {
                    continue;
                }

                var end = j;
                while (end < close && (char.IsLetterOrDigit(text[end]) || text[end] is '_' or '.'))
                {
                    end++;
                }

                var name = text[j..end].Split('.')[^1];
                name = name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^"Attribute".Length] : name;
                var open = end;
                while (open < close && char.IsWhiteSpace(text[open]))
                {
                    open++;
                }

                if (RowAttributes.Contains(name) && open < close && text[open] == '(' && Closing(text, open, script: false) is var last && last > open && last < close)
                {
                    var (key, shown) = Compact(text[j..(last + 1)], script: false);
                    rows.Add((j, new Row(key, $"[{shown}]")));
                    end = last + 1;
                }

                j = end - 1;
            }

            i = close;
        }

        return rows;
    }

    // The elements of the array that is the table of a test.each call.
    private static List<(int At, Row Row)> ScriptRows(string text, List<SourceLine> lines, List<int> starts)
    {
        var rows = new List<(int, Row)>();
        for (var n = 0; n < lines.Count; n++)
        {
            if (lines[n].Inside || !EachCall().IsMatch(lines[n].Code))
            {
                continue;
            }

            var call = EachCall().Match(text, starts[n]);
            if (!call.Success || call.Index > starts[n] + lines[n].Raw.Length)
            {
                continue;
            }

            var open = call.Index + call.Length;
            while (open < text.Length && char.IsWhiteSpace(text[open]))
            {
                open++;
            }

            var close = open < text.Length && text[open] == '[' ? Closing(text, open, script: true) : -1;
            if (close < 0)
            {
                continue;
            }

            var from = open + 1;
            var depth = 0;
            for (var i = open + 1; i <= close; i++)
            {
                var skipped = SkipTrivia(text, i, script: true);
                if (skipped != i)
                {
                    i = skipped - 1;
                    continue;
                }

                if (text[i] is '"' or '\'' or '`')
                {
                    i = LiteralEnd(text, i, script: true) - 1;
                    continue;
                }

                if (text[i] is '(' or '[' or '{')
                {
                    depth++;
                }
                else if (i == close || (text[i] == ',' && depth == 0))
                {
                    var (key, shown) = Compact(text[from..i], script: true);
                    if (key.Length > 0)
                    {
                        rows.Add((call.Index, new Row(key, shown)));
                    }

                    from = i + 1;
                }
                else if (text[i] is ')' or ']' or '}')
                {
                    depth--;
                }
            }
        }

        return rows;
    }

    // The index after a comment that starts at the position, or the position itself.
    private static int SkipTrivia(string text, int at, bool script)
    {
        _ = script;
        if (text[at] != '/' || at + 1 >= text.Length)
        {
            return at;
        }

        if (text[at + 1] == '/')
        {
            var end = text.IndexOf('\n', at);
            return end < 0 ? text.Length : end;
        }

        if (text[at + 1] == '*')
        {
            var end = text.IndexOf("*/", at + 2, StringComparison.Ordinal);
            return end < 0 ? text.Length : end + 2;
        }

        return at;
    }

    // The index after the string or character literal that starts at the position.
    private static int LiteralEnd(string text, int at, bool script)
    {
        var quote = text[at];
        if (!script && quote == '"' && string.CompareOrdinal(text, at, "\"\"\"", 0, 3) == 0)
        {
            var quotes = 3;
            while (at + quotes < text.Length && text[at + quotes] == '"')
            {
                quotes++;
            }

            var close = text.IndexOf(new string('"', quotes), at + quotes, StringComparison.Ordinal);
            return close < 0 ? text.Length : close + quotes;
        }

        var verbatim = !script && quote == '"' && at > 0 && (text[at - 1] == '@' || (at > 1 && text[at - 1] == '$' && text[at - 2] == '@'));
        for (var i = at + 1; i < text.Length; i++)
        {
            if (text[i] == quote)
            {
                if (verbatim && i + 1 < text.Length && text[i + 1] == '"')
                {
                    i++;
                    continue;
                }

                return i + 1;
            }

            if (text[i] == '\\' && !verbatim)
            {
                i++;
            }
            else if (text[i] == '\n' && quote != '`' && !verbatim)
            {
                return i;
            }
        }

        return text.Length;
    }

    // The index of the bracket that closes the one at the position, or -1.
    private static int Closing(string text, int open, bool script)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            var skipped = SkipTrivia(text, i, script);
            if (skipped != i)
            {
                i = skipped - 1;
                continue;
            }

            var c = text[i];
            if (c is '"' or '\'' || (script && c == '`'))
            {
                i = LiteralEnd(text, i, script) - 1;
            }
            else if (c is '(' or '[' or '{')
            {
                depth++;
            }
            else if (c is ')' or ']' or '}' && --depth == 0)
            {
                return i;
            }
        }

        return -1;
    }

    // The row without its comments: the key has no whitespace outside strings, the shown text one space where there was whitespace.
    private static (string Key, string Shown) Compact(string text, bool script)
    {
        var key = new StringBuilder();
        var shown = new StringBuilder();
        var space = false;
        for (var i = 0; i < text.Length; i++)
        {
            var skipped = SkipTrivia(text, i, script);
            if (skipped != i)
            {
                i = skipped - 1;
                space = true;
            }
            else if (text[i] is '"' or '\'' || (script && text[i] == '`'))
            {
                var end = LiteralEnd(text, i, script);
                Append(text[i..end]);
                i = end - 1;
            }
            else if (char.IsWhiteSpace(text[i]))
            {
                space = true;
            }
            else
            {
                Append(text[i].ToString());
            }
        }

        return (key.ToString(), shown.ToString());

        void Append(string part)
        {
            if (space && shown.Length > 0)
            {
                shown.Append(' ');
            }

            space = false;
            key.Append(part);
            shown.Append(part);
        }
    }
}
