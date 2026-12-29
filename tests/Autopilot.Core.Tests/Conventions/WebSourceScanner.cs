using System.Text;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Tests.Conventions;

/// <summary>
/// Reads one .cs, .js or .css source and reports the comments that cite a bare task number and the empty <c>catch</c>
/// blocks that give no reason. Strings, template and regular expression literals are code, never comments.
/// </summary>
internal static partial class WebSourceScanner
{
    /// <summary>A run of comment text: one block comment, or line comments on following lines.</summary>
    private sealed record Comment(int Line, int LastLine, string Text);

    public static IReadOnlyList<SourceFinding> Scan(string source, string extension)
    {
        source = source.Replace("\r\n", "\n");
        var (code, comments) = new Lexer(source, extension).Read();
        var findings = new List<SourceFinding>();
        int LineOf(int index) => source.AsSpan(0, index).Count('\n') + 1;
        bool HasComment(int from, int to) => comments.Any(c => c.LastLine >= from && c.Line <= to && c.Text.Any(char.IsLetter));

        foreach (var comment in comments)
        {
            findings.AddRange(TaskNumber().Matches(comment.Text).Select(m => new SourceFinding(
                comment.Line + comment.Text.AsSpan(0, m.Index).Count('\n'), $"bare task number '{m.Value.Trim()}' in a comment")));
        }

        foreach (Match empty in EmptyCatch().Matches(code))
        {
            // The reason stands inside the braces or beside them.
            if (!HasComment(LineOf(empty.Index), LineOf(empty.Index + empty.Length - 1)))
            {
                findings.Add(new(LineOf(empty.Index), "empty catch without a comment that says why"));
            }
        }

        foreach (Match empty in EmptyPromiseCatch().Matches(code))
        {
            // A promise chain has its reason inside the braces, or on the line above the statement or the catch.
            var statement = code.LastIndexOf('\n', empty.Index) + 1;
            while (statement > 1 && code[statement..empty.Index].TrimStart().StartsWith('}'))
            {
                statement = code.LastIndexOf('\n', Opening(code, code.IndexOf('}', statement))) + 1;
            }

            if (!HasComment(LineOf(statement) - 1, LineOf(empty.Index + empty.Length - 1)))
            {
                findings.Add(new(LineOf(empty.Index), "empty .catch() without a comment that says why"));
            }
        }

        return findings.OrderBy(f => f.Line).ToList();
    }

    private static int Opening(string code, int close)
    {
        var depth = 0;
        for (var i = close; i > 0; i--)
        {
            if (code[i] == '}')
            {
                depth++;
            }
            else if (code[i] == '{' && --depth == 0)
            {
                return i;
            }
        }

        return 0;
    }

    // "task 12", "tasks 12, 13", "(#12", "before #12" and a comment line that starts "#12:". A colour such as #123,
    // an address such as page#12 and a file name such as task-12.html are none of these.
    [GeneratedRegex(@"\btasks?\s+#?\d+|\(\s*#\d+\b|\bbefore\s+#\d+|(?m:^\s*#\d+:)", RegexOptions.IgnoreCase)]
    private static partial Regex TaskNumber();

    [GeneratedRegex(@"(?<![.\w])catch\s*(\((?>[^()]|\((?<d>)|\)(?<-d>))*\)\s*)?(when\s*\((?>[^()]|\((?<w>)|\)(?<-w>))*\)\s*)?\{\s*\}")]
    private static partial Regex EmptyCatch();

    [GeneratedRegex(@"\.\s*catch\s*\(\s*(async\s+)?(\([^()]*\)|\w+)\s*=>\s*\{\s*\}\s*\)")]
    private static partial Regex EmptyPromiseCatch();

    private sealed class Lexer(string source, string extension)
    {
        private readonly char[] _code = source.ToCharArray();
        private readonly List<Comment> _comments = [];
        private readonly bool _cs = extension == ".cs";
        private readonly bool _js = extension == ".js";

        public (string Code, List<Comment> Comments) Read()
        {
            Code(0, inHole: false);
            return (new string(_code), _comments);
        }

        private char At(int i) => i < source.Length ? source[i] : '\0';

        private void Blank(int from, int to)
        {
            for (var i = from; i < Math.Min(to, _code.Length); i++)
            {
                if (_code[i] != '\n')
                {
                    _code[i] = ' ';
                }
            }
        }

        // Reads code from i. In an interpolation hole it returns at the brace that closes the hole.
        private int Code(int i, bool inHole)
        {
            var braces = 0;
            while (i < source.Length)
            {
                var c = source[i];
                if (c == '/' && At(i + 1) == '/' && (_cs || _js))
                {
                    i = LineComment(i);
                }
                else if (c == '/' && At(i + 1) == '*')
                {
                    i = BlockComment(i);
                }
                else if (c == '/' && _js && StartsRegex(i))
                {
                    i = RegexLiteral(i);
                }
                else if (c is '"' or '\'')
                {
                    i = _cs && c == '"' ? CsString(i) : Quoted(i);
                }
                else if (c == '`' && _js)
                {
                    i = Template(i);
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

        private int LineComment(int i)
        {
            var end = source.IndexOf('\n', i);
            end = end < 0 ? source.Length : end;
            var line = source.AsSpan(0, i).Count('\n') + 1;
            var text = source[i..end].TrimStart('/').Trim();
            var alone = source.AsSpan(source.LastIndexOf('\n', i) + 1, i - source.LastIndexOf('\n', i) - 1).IsWhiteSpace();
            if (alone && _comments.Count > 0 && _comments[^1] is var last && last.LastLine == line - 1)
            {
                _comments[^1] = last with { LastLine = line, Text = last.Text + "\n" + text };
            }
            else
            {
                _comments.Add(new(line, line, text));
            }

            Blank(i, end);
            return end;
        }

        private int BlockComment(int i)
        {
            var end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
            var stop = end < 0 ? source.Length : end;
            var line = source.AsSpan(0, i).Count('\n') + 1;
            var text = new StringBuilder().AppendJoin('\n', source[(i + 2)..stop].Split('\n').Select(l => l.Trim().TrimStart('*').Trim()));
            _comments.Add(new(line, line + source.AsSpan(i, stop - i).Count('\n'), text.ToString()));
            end = end < 0 ? source.Length : end + 2;
            Blank(i, end);
            return end;
        }

        private int Quoted(int i)
        {
            var quote = source[i];
            var end = i + 1;
            while (end < source.Length && source[end] != quote && source[end] != '\n')
            {
                end += source[end] == '\\' ? 2 : 1;
            }

            Blank(i + 1, end);
            return end + 1;
        }

        private int CsString(int i)
        {
            var quotes = 1;
            while (At(i + quotes) == '"')
            {
                quotes++;
            }

            if (quotes >= 3)
            {
                var close = source.IndexOf(new string('"', quotes), i + quotes, StringComparison.Ordinal);
                close = close < 0 ? source.Length : close;
                Blank(i + quotes, close);
                return close + quotes;
            }

            var prefix = source[Math.Max(0, i - 2)..i];
            var verbatim = prefix.Contains('@');
            var interpolated = prefix.Contains('$');
            i++;
            while (i < source.Length)
            {
                var c = source[i];
                var doubled = At(i + 1) == c;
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

        private int Template(int i)
        {
            i++;
            while (i < source.Length && source[i] != '`')
            {
                if (source[i] == '$' && At(i + 1) == '{')
                {
                    i = Code(i + 2, inHole: true) + 1;
                    continue;
                }

                var step = source[i] == '\\' ? 2 : 1;
                Blank(i, i + step);
                i += step;
            }

            return i + 1;
        }

        // A slash starts a regular expression where a value may start, and divides after a value.
        private bool StartsRegex(int i)
        {
            var end = i - 1;
            while (end >= 0 && char.IsWhiteSpace(_code[end]))
            {
                end--;
            }

            if (end < 0 || "(,=:[!&|?{};+-*%<>~^".Contains(_code[end]))
            {
                return true;
            }

            var start = end;
            while (start >= 0 && char.IsAsciiLetter(_code[start]))
            {
                start--;
            }

            return new string(_code, start + 1, end - start) is "return" or "typeof" or "case" or "of" or "in" or "delete" or "void" or "throw" or "else" or "do" or "yield" or "await";
        }

        private int RegexLiteral(int i)
        {
            var end = i + 1;
            var inClass = false;
            while (end < source.Length && source[end] != '\n' && (inClass || source[end] != '/'))
            {
                inClass = source[end] == '[' || (inClass && source[end] != ']');
                end += source[end] == '\\' ? 2 : 1;
            }

            Blank(i + 1, end);
            return end + 1;
        }
    }
}
