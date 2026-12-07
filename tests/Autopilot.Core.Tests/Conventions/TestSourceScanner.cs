using System.Text.RegularExpressions;

namespace Autopilot.Core.Tests.Conventions;

internal sealed record SourceFinding(int Line, string Problem);

/// <summary>
/// Reads one C# test source as text and reports what docs/TESTING.md does not allow. Comments and the contents of
/// string literals are blanked first, so code that is only quoted in a sample is not reported.
/// </summary>
internal static partial class TestSourceScanner
{
    public static IReadOnlyList<SourceFinding> Scan(string source)
    {
        var (code, marked) = Mask(source);
        var findings = new List<SourceFinding>();
        int LineOf(int index) => source.AsSpan(0, index).Count('\n') + 1;
        bool Allowed(int line) => marked.Contains(line) || marked.Contains(line - 1);

        foreach (Match pause in Pause().Matches(code))
        {
            var open = pause.Index + pause.Length - 1;
            var line = LineOf(pause.Index);
            if (!InfiniteDelay().IsMatch(code[open..AfterClosing(code, open)]) && !Allowed(line))
            {
                findings.Add(new(line, "sleep or delay without '// pause-allowed: <reason>'"));
            }
        }

        var spans = new List<(int From, int To)>();
        foreach (Match assert in AssertCall().Matches(code))
        {
            spans.Add((assert.Index, AfterClosing(code, assert.Index + assert.Length - 1)));
        }

        foreach (Match should in ShouldCall().Matches(code))
        {
            var end = code.IndexOf(';', should.Index);
            spans.Add((code.LastIndexOfAny([';', '{', '}'], should.Index) + 1, end < 0 ? code.Length : end));
        }

        var timeLines = spans
            .SelectMany(s => WallClock().Matches(code[s.From..s.To]).Select(m => LineOf(s.From + m.Index)))
            .Distinct()
            .Where(line => !Allowed(line));
        findings.AddRange(timeLines.Select(line => new SourceFinding(line, "assert on elapsed or wall-clock time")));

        foreach (Match skip in SkipText().Matches(code))
        {
            var open = code.IndexOf('"', skip.Index);
            var quotes = Run(code, open, '"');
            var width = quotes >= 3 ? quotes : 1;
            var close = code.IndexOf(new string('"', width), open + width, StringComparison.Ordinal);
            var text = source[(open + width)..(close < 0 ? source.Length : close)];
            if (!IssueReference().IsMatch(text))
            {
                findings.Add(new(LineOf(skip.Index), "Skip text without an issue reference (#<number>)"));
            }
        }

        return findings.OrderBy(f => f.Line).ToList();
    }

    [GeneratedRegex(@"\b(Thread\s*\.\s*Sleep|Task\s*\.\s*Delay)\s*\(")]
    private static partial Regex Pause();

    [GeneratedRegex(@"\bTimeout\s*\.\s*Infinite(TimeSpan)?\b")]
    private static partial Regex InfiniteDelay();

    [GeneratedRegex(@"\bAssert\s*\.\s*\w+\s*(<[^()]*>)?\s*\(")]
    private static partial Regex AssertCall();

    [GeneratedRegex(@"\.\s*Should\w*\s*(<[^()]*>)?\s*\(")]
    private static partial Regex ShouldCall();

    [GeneratedRegex(@"\.\s*Elapsed(Milliseconds|Ticks)?\b|\bGetElapsedTime\s*\(|\bDateTime(Offset)?\s*\.\s*(Utc)?Now\s*(-|\.\s*Subtract\b)|(-|\.\s*Subtract\s*\()\s*(System\s*\.\s*)?DateTime(Offset)?\s*\.\s*(Utc)?Now\b")]
    private static partial Regex WallClock();

    [GeneratedRegex(@"\bSkip\s*=\s*[$@]*""")]
    private static partial Regex SkipText();

    [GeneratedRegex(@"#\d+")]
    private static partial Regex IssueReference();

    [GeneratedRegex(@"^//\s*pause-allowed:\s*\S")]
    private static partial Regex Marker();

    private static int AfterClosing(string code, int open)
    {
        var depth = 0;
        for (var i = open; i < code.Length; i++)
        {
            if (code[i] == '(')
            {
                depth++;
            }
            else if (code[i] == ')' && --depth == 0)
            {
                return i + 1;
            }
        }

        return code.Length;
    }

    private static int Run(string text, int from, char c)
    {
        var i = from;
        while (i < text.Length && text[i] == c)
        {
            i++;
        }

        return i - from;
    }

    /// <summary>The source with comments and literal contents replaced by spaces, and the lines that have a marker.</summary>
    private static (string Code, HashSet<int> Marked) Mask(string source)
    {
        var code = source.ToCharArray();
        var marked = new HashSet<int>();
        Code(0, inHole: false);
        return (new string(code), marked);

        void Blank(int from, int to)
        {
            for (var i = from; i < Math.Min(to, code.Length); i++)
            {
                if (code[i] is not ('\n' or '\r'))
                {
                    code[i] = ' ';
                }
            }
        }

        // Reads code from i. In an interpolation hole it returns at the brace that closes the hole.
        int Code(int i, bool inHole)
        {
            var braces = 0;
            while (i < source.Length)
            {
                var c = source[i];
                var next = i + 1 < source.Length ? source[i + 1] : '\0';
                if (c == '/' && next == '/')
                {
                    var end = source.IndexOf('\n', i);
                    end = end < 0 ? source.Length : end;
                    if (Marker().IsMatch(source[i..end]))
                    {
                        marked.Add(source.AsSpan(0, i).Count('\n') + 1);
                    }

                    Blank(i, end);
                    i = end;
                }
                else if (c == '/' && next == '*')
                {
                    var end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    end = end < 0 ? source.Length : end + 2;
                    Blank(i, end);
                    i = end;
                }
                else if (c == '\'')
                {
                    var end = i + 1;
                    while (end < source.Length && source[end] is not ('\'' or '\n'))
                    {
                        end += source[end] == '\\' ? 2 : 1;
                    }

                    Blank(i + 1, end);
                    i = end + 1;
                }
                else if (c is '"' or '$' or '@')
                {
                    i = Literal(i);
                }
                else if (inHole && c == '}' && braces == 0)
                {
                    return i;
                }
                else
                {
                    braces += c == '{' ? 1 : c == '}' ? -1 : 0;
                    i++;
                }
            }

            return i;
        }

        int Literal(int i)
        {
            var interpolated = false;
            var verbatim = false;
            while (i < source.Length && source[i] is '$' or '@')
            {
                interpolated |= source[i] == '$';
                verbatim |= source[i] == '@';
                i++;
            }

            if (i >= source.Length || source[i] != '"')
            {
                return i;
            }

            var quotes = Run(source, i, '"');
            if (quotes >= 3)
            {
                var close = source.IndexOf(new string('"', quotes), i + quotes, StringComparison.Ordinal);
                close = close < 0 ? source.Length : close;
                Blank(i + quotes, close);
                return close + quotes;
            }

            i++;
            while (i < source.Length)
            {
                var c = source[i];
                var doubled = i + 1 < source.Length && source[i + 1] == c;
                if ((!verbatim && c == '\\') || (verbatim && c == '"' && doubled) || (interpolated && c is '{' or '}' && doubled))
                {
                    Blank(i, i + 2);
                    i += 2;
                }
                else if (c == '"')
                {
                    return i + 1;
                }
                else if (interpolated && c == '{')
                {
                    i = Code(i + 1, inHole: true) + 1;
                }
                else
                {
                    Blank(i, i + 1);
                    i++;
                }
            }

            return i;
        }
    }
}
