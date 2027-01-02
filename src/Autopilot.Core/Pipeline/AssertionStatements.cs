using System.Text;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// The assertions of a test file as <see cref="RedTestGuard"/> compares them (issue 989): a line that matches the assertion
/// pattern, or calls a method that asserts (of the same file, or one <see cref="ProjectHelpers"/> follows), together with the
/// rest of its statement. This is a reading of brackets, strings and comments, not a parser; where it is unsure it takes more
/// text, so a change is held, not missed.
/// </summary>
internal static partial class AssertionStatements
{
    /// <summary>One assertion as it is compared and shown.</summary>
    /// <param name="Line">The matched line as written, when it matches the assertion pattern; else empty. So a change that a line by
    /// line comparison sees is never lost in the joined statement.</param>
    /// <param name="Text">The whole statement on one line.</param>
    public readonly record struct Assertion(string Line, string Text);

    /// <param name="Raw">The line as written.</param>
    /// <param name="Code">The line without comments and with every string literal emptied: what brackets and names are read from.</param>
    /// <param name="Inside">The line starts inside a string or a comment that began on an earlier line.</param>
    /// <param name="Open">A string or a comment is still open at the end of the line.</param>
    private sealed record SourceLine(string Raw, string Code, bool Inside, bool Open);

    private static readonly HashSet<string> NotNames = new(StringComparer.Ordinal)
    {
        "if", "for", "foreach", "while", "switch", "using", "lock", "catch", "fixed", "return", "await", "new", "typeof",
        "nameof", "function", "it", "test", "describe", "else", "throw", "yield", "var", "expect",
    };

    [GeneratedRegex(@"^\s*(?:\[[^\]]*\]\s*)*(?:(?:public|private|protected|internal|static|async|virtual|override|sealed|new|unsafe|final|synchronized)\s+)*(?<type>\([^()]*\)|[\w.]+(?:<.*>)?)(?:\[[\],]*\])?\??\s+(?<name>[A-Za-z_]\w*)\s*(?:<[^()]*>)?\s*(?=\()", RegexOptions.CultureInvariant)]
    private static partial Regex TypedDeclaration();

    [GeneratedRegex(@"^\s*(?:export\s+)?(?:(?:public|private|protected|static|async)\s+)*(?<name>[A-Za-z_$][\w$]*)\s*(?=\()", RegexOptions.CultureInvariant)]
    private static partial Regex MethodDeclaration();

    [GeneratedRegex(@"\bfunction\s+(?<name>[A-Za-z_$][\w$]*)\s*(?:<[^()]*>)?\s*(?=\()", RegexOptions.CultureInvariant)]
    private static partial Regex FunctionDeclaration();

    [GeneratedRegex(@"\b(?<name>[A-Za-z_$][\w$]*)\s*=\s*(?:async\s+)?(?:function\s*)?(?=\(|[A-Za-z_]\w*\s*=>)", RegexOptions.CultureInvariant)]
    private static partial Regex AssignedDeclaration();

    [GeneratedRegex(@"^\s*(?:async\s+)?def\s+(?<name>\w+)\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex PythonDeclaration();

    // What may stand between a parameter list and a body: a constraint or a return type.
    [GeneratedRegex(@"\G\s*(?:(?:where\b|throws\b|:)[^{;=]*)?(?<open>\{|=>)", RegexOptions.CultureInvariant)]
    private static partial Regex BodyStart();

    /// <summary>How a file is read.</summary>
    /// <param name="Pattern">What a line that asserts matches.</param>
    /// <param name="Extended">A hole of an interpolated string that can be read for certain may span lines (ADR 0303).</param>
    /// <param name="Foreign">Calls of assertion helpers of other files, or null.</param>
    /// <param name="Holes">A comment, a raw string and a verbatim string with a doubled quote in a C# hole are read as C# reads
    /// them. A reading of its own, beside the ones without it, so that it only adds findings (ADR 0316).</param>
    public sealed record Reading(Regex Pattern, bool Extended = false, Regex? Foreign = null, bool Holes = false);

    /// <summary>Whether <see cref="Reading.Holes"/> changes how any line of the file is read.</summary>
    public static bool HolesMatter(string content, string path) =>
        path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
        && !Read(content, path, extended: true).SequenceEqual(Read(content, path, extended: true, holes: true));

    /// <summary>The names of the methods of the file whose body asserts, directly or through another of them.</summary>
    public static HashSet<string> Helpers(string content, string path, Reading reading)
    {
        var lines = Read(content, path, reading.Extended, reading.Holes);
        var methods = Declarations(lines, path);
        var helpers = methods.Where(m => m.Body.Any(l => reading.Pattern.IsMatch(l) || reading.Foreign?.IsMatch(l) == true))
            .Select(m => m.Name).ToHashSet(StringComparer.Ordinal);

        while (helpers.Count > 0)
        {
            var calls = CallOf(helpers);
            var more = methods.Where(m => !helpers.Contains(m.Name) && m.Body.Any(calls.IsMatch)).Select(m => m.Name).ToList();
            if (more.Count == 0)
            {
                break;
            }

            helpers.UnionWith(more);
        }

        return helpers;
    }

    /// <summary>One entry per assertion, in the order of the lines, with its line and the lines its text is made of. A statement
    /// on one line is that line.</summary>
    /// <param name="followed">Further calls that assert. Unlike a call of <paramref name="helpers"/>, one that stands inside a
    /// statement is part of that statement, so that following it never splits a statement in two.</param>
    public static List<(int At, Assertion Assertion, List<int> Lines)> Of(string content, string path, Reading reading, IReadOnlySet<string> helpers, Regex? followed = null)
    {
        var assertion = reading.Pattern;
        var lines = Read(content, path, reading.Extended, reading.Holes);
        var python = IsPython(path);
        var calls = helpers.Count > 0 ? CallOf(helpers) : null;
        var declarations = calls is null && followed is null ? [] : Declarations(lines, path).Select(m => (m.Line, m.Name)).ToHashSet();
        bool Called(Regex? names, int i) => names is not null && !lines[i].Inside
            && names.Matches(lines[i].Code).Any(m => !declarations.Contains((i, m.Groups["name"].Value)));
        var spans = new SortedDictionary<int, (int From, int To)>();
        void Add(int i)
        {
            var code = lines[i].Code.Trim();
            spans[i] = lines[i].Inside || code.Length == 0 ? (i, i) : (Start(lines, i), End(lines, i, python));
        }

        for (var i = 0; i < lines.Count; i++)
        {
            if (Called(calls, i) || assertion.IsMatch(lines[i].Raw))
            {
                Add(i);
            }
        }

        for (var i = 0; i < lines.Count; i++)
        {
            if (Called(followed, i) && !spans.Values.Any(s => s.From <= i && i <= s.To))
            {
                Add(i);
            }
        }

        var result = new List<(int At, Assertion Assertion, List<int> Lines)>(spans.Count);
        foreach (var (at, (from, to)) in spans)
        {
            var text = new StringBuilder();
            var taken = new List<int>();
            for (var i = from; i <= to; i++)
            {
                // A nested assertion has its own entry: it is not repeated in the statement around it.
                if (i > at && spans.TryGetValue(i, out var nested))
                {
                    i = Math.Min(nested.To, to);
                    continue;
                }

                // Lines are taken as written, so a comment mark read wrongly loses no text. A line that is only a comment is left out.
                var part = lines[i].Raw.Trim();
                if (part.Length > 0 && (from == to || lines[i].Inside || !part.StartsWith(python ? "#" : "//", StringComparison.Ordinal)))
                {
                    text.Append(' ').Append(part);
                    taken.Add(i);
                }
            }

            var line = assertion.IsMatch(lines[at].Raw) ? Squash(lines[at].Raw) : string.Empty;
            result.Add((at, new Assertion(line, Squash(text.ToString())), taken));
        }

        return result;
    }

    private static string Squash(string text) => Spaces().Replace(text.Trim(), " ");

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    private static bool IsPython(string path) => path.EndsWith(".py", StringComparison.OrdinalIgnoreCase);

    internal static bool IsScript(string path) => Path.GetExtension(path).ToUpperInvariant() is ".JS" or ".TS" or ".JSX" or ".TSX" or ".MJS" or ".CJS";

    /// <summary>The code of the file: no comments, every string literal emptied.</summary>
    public static string CodeOf(string content, string path) => string.Join('\n', Read(content, path, extended: true).Select(l => l.Code));

    /// <summary>Every method of the file with the code of its body.</summary>
    public static List<(string Name, List<string> Body)> Bodies(string content, string path) =>
        [.. Declarations(Read(content, path, extended: true), path).Select(m => (m.Name, m.Body))];

    public static bool IsKeyword(string name) => NotNames.Contains(name);

    public static Regex CallOf(IEnumerable<string> names) =>
        new($@"(?<![\w$.])(?<!\bnew\s+)(?:this\.)?(?<name>{string.Join('|', names.Select(Regex.Escape))})\s*(?:<[^()]*>)?\s*\(", RegexOptions.CultureInvariant);

    // A statement that starts with a dot, or closes brackets of an earlier line, began further up.
    private static int Start(List<SourceLine> lines, int at)
    {
        var start = at;
        var open = 0;
        var lowest = 0;
        while (start > 0)
        {
            var code = lines[start].Code.Trim();
            var (change, low) = Brackets(lines[start].Code);
            lowest = Math.Min(low, change + lowest);
            open += change;
            var leadingDot = code.StartsWith('.') || code.StartsWith("?.", StringComparison.Ordinal);
            if (!leadingDot && (start == at || lowest >= 0))
            {
                break;
            }

            var previous = start - 1;
            while (previous > 0 && lines[previous].Code.Trim().Length == 0)
            {
                previous--;
            }

            var before = lines[previous].Code.TrimEnd();
            if (before.EndsWith(';') || (lowest >= 0 && (before.EndsWith('{') || before.EndsWith('}'))))
            {
                break;
            }

            start = previous;
        }

        return start;
    }

    // The change of depth over a line, and the lowest point it reaches.
    private static (int Change, int Lowest) Brackets(string code)
    {
        var depth = 0;
        var lowest = 0;
        foreach (var c in code)
        {
            depth += c is '(' or '[' or '{' ? 1 : c is ')' or ']' or '}' ? -1 : 0;
            lowest = Math.Min(lowest, depth);
        }

        return (depth, lowest);
    }

    private static int End(List<SourceLine> lines, int at, bool python)
    {
        var depth = 0;
        for (var i = at; i < lines.Count; i++)
        {
            var code = lines[i].Code.TrimEnd();
            for (var k = 0; k < code.Length; k++)
            {
                var c = code[k];
                // The brace of a block ("if (...) {", "function f() {") is not part of the statement.
                if (c == '{' && depth == 0 && k == code.Length - 1 && code[..k].TrimEnd().EndsWith(')'))
                {
                    return i;
                }

                if (c is '(' or '[' or '{')
                {
                    depth++;
                }
                else if (c is ')' or ']' or '}')
                {
                    depth = Math.Max(0, depth - 1);
                }
            }

            if (depth > 0 || lines[i].Open)
            {
                continue;
            }

            if (code.EndsWith(';'))
            {
                return i;
            }

            var next = i + 1;
            while (next < lines.Count && lines[next].Code.Trim().Length == 0)
            {
                next++;
            }

            if (next >= lines.Count || !(Continues(code, python) || Continuation(lines[next].Code.TrimStart())))
            {
                return i;
            }

            i = next - 1;
        }

        return lines.Count - 1;
    }

    internal static bool Continues(string code, bool python) =>
        code.Length > 0
        && !code.EndsWith("++", StringComparison.Ordinal)
        && !code.EndsWith("--", StringComparison.Ordinal)
        && (",(.+-*/&|=?\\".Contains(code[^1], StringComparison.Ordinal)
            || code.EndsWith("=>", StringComparison.Ordinal)
            || (!python && code.EndsWith(':')));

    internal static bool Continuation(string next) =>
        new[] { ".", "?", ":", "&&", "||", "+ ", "- ", "| ", "& ", "==", "!=", "=>" }.Any(t => next.StartsWith(t, StringComparison.Ordinal));

    private static List<(int Line, string Name, List<string> Body)> Declarations(List<SourceLine> lines, string path)
    {
        var result = new List<(int, string, List<string>)>();
        var python = IsPython(path);
        Regex[] shapes = python ? [PythonDeclaration()]
            : IsScript(path) ? [FunctionDeclaration(), AssignedDeclaration(), MethodDeclaration()]
            : [TypedDeclaration(), AssignedDeclaration()];
        // Joined once: a file can declare hundreds of methods.
        var code = string.Join('\n', lines.Select(l => l.Code));
        var ends = LineEnds(lines, path);
        var start = 0;
        for (var i = 0; i < lines.Count; start += lines[i].Code.Length + 1, i++)
        {
            if (lines[i].Inside)
            {
                continue;
            }

            foreach (var match in shapes.Select(s => s.Match(lines[i].Code)).Where(m => m.Success))
            {
                var name = match.Groups["name"].Value;
                if (NotNames.Contains(name) || (match.Groups["type"].Success && NotNames.Contains(match.Groups["type"].Value) && match.Groups["type"].Value != "new"))
                {
                    continue;
                }

                var body = python ? IndentedBody(lines, i) : Body(code, start + match.Index + match.Length, i, ends);
                if (body is not null)
                {
                    result.Add((i, name, body));
                    break;
                }
            }
        }

        return result;
    }

    private static ScriptLineEnds? LineEnds(List<SourceLine> lines, string path) =>
        IsScript(path) ? new ScriptLineEnds(lines.ConvertAll(l => (l.Raw, l.Code, l.Open)), path) : null;

    private static List<string> IndentedBody(List<SourceLine> lines, int at)
    {
        var indent = lines[at].Code.Length - lines[at].Code.TrimStart().Length;
        return [.. lines.Skip(End(lines, at, python: true) + 1)
            .TakeWhile(l => l.Inside || l.Code.Trim().Length == 0 || l.Code.Length - l.Code.TrimStart().Length > indent)
            .Select(l => l.Code)];
    }

    // The code after the parameter list that starts at or after the position: the braces, or the expression of an arrow. Null without a body.
    // "line" is the line of the position, "ends" says where a line break ends an expression, or is null when only a semicolon does.
    private static List<string>? Body(string text, int at, int line, ScriptLineEnds? ends)
    {
        var i = at;
        if (i < text.Length && text[i] == '(')
        {
            var depth = 0;
            for (; i < text.Length; i++)
            {
                depth += text[i] == '(' ? 1 : text[i] == ')' ? -1 : 0;
                if (depth == 0)
                {
                    i++;
                    break;
                }
            }
        }
        else
        {
            // "name = x => ...": the arrow follows the one parameter.
            while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_'))
            {
                i++;
            }
        }

        var open = BodyStart().Match(text, Math.Min(i, text.Length));
        if (!open.Success)
        {
            return null;
        }

        var from = open.Groups["open"].Index + open.Groups["open"].Length;
        var arrow = open.Groups["open"].Value == "=>";
        if (arrow && text.AsSpan(from).TrimStart().StartsWith("{"))
        {
            from = text.IndexOf('{', from) + 1;
            arrow = false;
        }

        var to = from;
        var angle = false;
        line += text.AsSpan(at, from - at).Count('\n');
        for (var depth = 0; to < text.Length; to++)
        {
            var c = text[to];
            if (c is '{' or '(' or '[')
            {
                depth++;
            }
            else if (c is '}' or ')' or ']')
            {
                if (depth == 0)
                {
                    break;
                }

                depth--;
            }
            else if (arrow && c == ';' && depth == 0)
            {
                break;
            }
            else if (arrow && c == '\n' && ends is not null)
            {
                if (depth == 0 && ends.EndsBody(line, angle))
                {
                    break;
                }

                line++;
            }

            angle |= c == '<' && depth == 0;
        }

        return [.. text[from..to].Split('\n')];
    }

    /// <param name="mask">A copy of the content with LF line ends, or null. Every character of a comment becomes a space there and
    /// every character of a string or regular expression a quote, so that brackets and names can be read from it in place.</param>
    private static List<SourceLine> Read(string content, string path, bool extended = false, bool holes = false, char[]? mask = null)
    {
        var python = IsPython(path);
        var script = IsScript(path);
        var result = new List<SourceLine>();
        // The closing mark of the string or comment that is open, or null.
        string? until = null;
        var comment = false;
        var verbatim = false;
        var interpolated = false;
        // The "$" signs of the open string, and how many braces open a hole in it: one, as the plain reading has it, or in the
        // extended reading as many as there are "$" signs.
        var signs = 1;
        var dollars = 1;
        // The braces of an interpolation hole that is still open at the end of a line.
        var hole = 0;
        var written = content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var offset = 0;
        void Mask(int from, int to, char with)
        {
            if (mask is not null && Math.Min(to, mask.Length - offset) > from)
            {
                Array.Fill(mask, with, offset + from, Math.Min(to, mask.Length - offset) - from);
            }
        }

        for (var n = 0; n < written.Length; n++)
        {
            var raw = written[n];
            var inside = until is not null;
            var code = new StringBuilder();
            var i = 0;
            while (i < raw.Length)
            {
                if (until is not null)
                {
                    if (hole > 0)
                    {
                        var past = HoleEnd(raw, i, script, python, dollars, ref hole, extended, holes);
                        Mask(i, Math.Min(past, raw.Length), '"');
                        i = past;
                        continue;
                    }

                    var end = i;
                    // Verbatim and raw strings have no escapes.
                    var escapes = !verbatim && !comment && (python || until.Length < 3);
                    while (end < raw.Length && (string.CompareOrdinal(raw, end, until, 0, until.Length) != 0 || (holes && verbatim && Doubled(raw, end))))
                    {
                        if (holes && verbatim && Doubled(raw, end))
                        {
                            end += 2;
                            continue;
                        }

                        if (!interpolated || !IsHole(raw, end, script, python, dollars))
                        {
                            end += escapes && raw[end] == '\\' ? 2 : 1;
                            continue;
                        }

                        var start = end;
                        end = HoleEnd(raw, start, script, python, dollars, ref hole, extended, holes);
                        // A raw string with several "$" signs ends at its closing quotes, whatever a brace before them looks like: a
                        // "hole" that does not end before them is text. So a literal "{" does not keep the string open (issue 1016).
                        // The reading of holes knows where a hole ends, so a quote in its comment or nested string counts for nothing.
                        if (signs > 1 && !holes && !script && !python && until.Length >= 3
                            && raw.IndexOf(until, start, StringComparison.Ordinal) is var quotesAt && quotesAt >= 0 && end > quotesAt)
                        {
                            (end, hole) = (start + 1, 0);
                            continue;
                        }

                        // A hole stays open over lines only in a plain C# string, and only when all of it can be read for certain.
                        if (hole > 0 && !(extended && !script && !python && !verbatim && until == "\"" && HoleIsCertain(written, n, start)))
                        {
                            hole = 0;
                        }
                    }

                    // In a verbatim string a doubled quote is a quote, not the end.
                    while (verbatim && end + 1 < raw.Length && raw[end] == '"' && raw[end + 1] == '"')
                    {
                        end += 2;
                        while (end < raw.Length && raw[end] != '"')
                        {
                            end++;
                        }
                    }

                    var closed = end < raw.Length;
                    var stop = closed ? end + until.Length : raw.Length;
                    Mask(i, Math.Min(stop, raw.Length), comment ? ' ' : '"');

                    if (closed)
                    {
                        if (!comment)
                        {
                            code.Append(until);
                        }

                        until = null;
                        comment = verbatim = interpolated = false;
                    }

                    i = stop;
                    continue;
                }

                var c = raw[i];
                var two = i + 1 < raw.Length ? raw.Substring(i, 2) : string.Empty;
                if ((python && c == '#') || (!python && two == "//"))
                {
                    Mask(i, raw.Length, ' ');
                    break;
                }

                if (!python && two == "/*")
                {
                    until = "*/";
                    comment = true;
                    Mask(i, i + 2, ' ');
                    i += 2;
                    continue;
                }

                if (script && c == '/' && RegexEnd(raw, i, code) is var regexEnd && regexEnd > i)
                {
                    code.Append("//");
                    Mask(i, regexEnd, '"');
                    i = regexEnd;
                    continue;
                }

                if (c is '"' or '\'' or '`')
                {
                    var quotes = 1;
                    while (i + quotes < raw.Length && raw[i + quotes] == c)
                    {
                        quotes++;
                    }

                    var mark = c == '"' && quotes >= 3 ? new string(c, quotes) : python && quotes >= 3 ? new string(c, 3) : c.ToString();
                    var prefix = Prefix(raw, i);
                    // A verbatim string that starts with a doubled quote is no raw string.
                    if (holes && !python && !script && c == '"' && prefix.Contains('@', StringComparison.Ordinal))
                    {
                        mark = "\"";
                    }

                    verbatim = !python && !script && mark == "\"" && prefix.Contains('@', StringComparison.Ordinal);
                    interpolated = script ? c == '`' : prefix.Contains('$', StringComparison.Ordinal) || (python && prefix.Contains('f', StringComparison.OrdinalIgnoreCase));
                    signs = Math.Max(1, prefix.Count(p => p == '$'));
                    dollars = extended ? signs : 1;
                    until = mark;
                    code.Append(mark);
                    Mask(i, i + mark.Length, '"');
                    i += mark.Length;
                    continue;
                }

                code.Append(c);
                i++;
            }

            // A plain string ends with its line.
            if (until is "\"" or "'" && !verbatim && hole == 0 && !raw.EndsWith('\\'))
            {
                until = null;
            }

            result.Add(new SourceLine(raw, code.ToString(), inside, until is not null));
            // A line break inside a string belongs to the string.
            if (until is not null && !comment && n + 1 < written.Length)
            {
                Mask(raw.Length, raw.Length + 1, '"');
            }

            offset += raw.Length + 1;
        }

        return result;
    }

    // What stands right before a quote: the "$", "@" or "f" of a string.
    private static string Prefix(string raw, int quote)
    {
        var from = quote;
        while (from > 0 && (raw[from - 1] is '$' or '@' || char.IsLetter(raw[from - 1])))
        {
            from--;
        }

        return raw[from..quote];
    }

    // "{{" is a brace of the text. A raw string with several "$" signs opens a hole with as many braces, so fewer are text.
    private static bool IsHole(string raw, int at, bool script, bool python, int dollars)
    {
        if (script)
        {
            return raw[at] == '$' && at + 1 < raw.Length && raw[at + 1] == '{';
        }

        var braces = python ? 1 : Math.Max(1, dollars);
        if (braces == 1)
        {
            return raw[at] == '{' && (at + 1 >= raw.Length || raw[at + 1] != '{') && (at == 0 || raw[at - 1] != '{' || python);
        }

        // The last braces of a run open the hole; the ones before it are text.
        return at + braces <= raw.Length && raw.AsSpan(at, braces).Count('{') == braces
            && (at + braces == raw.Length || raw[at + braces] != '{');
    }

    // The position after the brace that closes the hole, with the strings inside the hole skipped. The line's end when it does not
    // close: "depth" then holds the braces still open, for a hole that goes on over the next line.
    private static int HoleEnd(string raw, int at, bool script, bool python, int dollars, ref int depth, bool extended, bool holes)
    {
        // Only the reading with "holes" knows C# comments, raw strings and doubled quotes here.
        var csharp = holes && !script && !python;
        // In C#, a ":" at the top of a hole starts a format clause: text, where "//" is no comment.
        var format = false;
        var round = 0;
        for (var i = script && depth == 0 ? at + 1 : at; i < raw.Length; i++)
        {
            var c = raw[i];
            if (c == '{')
            {
                depth++;
            }
            else if (c == '}' && --depth == 0)
            {
                return i + 1;
            }
            else if (csharp && c == ':' && depth == Math.Max(1, dollars) && round == 0)
            {
                format = true;
            }
            else if (csharp && c is '(' or '[')
            {
                round++;
            }
            else if (csharp && c is ')' or ']')
            {
                round = Math.Max(0, round - 1);
            }
            // A comment in a C# hole ends where C# ends it: a quote in it opens no string.
            else if (csharp && !format && c == '/' && i + 1 < raw.Length && raw[i + 1] == '/')
            {
                return raw.Length;
            }
            else if (csharp && !format && c == '/' && i + 1 < raw.Length && raw[i + 1] == '*')
            {
                var close = raw.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (close < 0)
                {
                    return raw.Length;
                }

                i = close + 1;
            }
            // A raw string in a C# hole ends at as many quotes as it starts with.
            else if (csharp && c == '"' && RawQuotes(raw, i) is var quotes && quotes >= 3 && !Prefix(raw, i).Contains('@', StringComparison.Ordinal))
            {
                var prefix = Prefix(raw, i);
                var inner = extended ? Math.Max(1, prefix.Count(p => p == '$')) : 1;
                var nested = prefix.Contains('$', StringComparison.Ordinal);
                var mark = new string('"', quotes);
                for (i += quotes; i < raw.Length && string.CompareOrdinal(raw, i, mark, 0, quotes) != 0; i++)
                {
                    if (nested && IsHole(raw, i, script, python, inner))
                    {
                        var open = 0;
                        i = HoleEnd(raw, i, script, python, inner, ref open, extended, holes) - 1;
                    }
                }

                i = Math.Min(i + quotes - 1, raw.Length);
            }
            // A quote in a regular expression literal of a script hole opens no string.
            else if (extended && script && c == '/' && RegexEnd(raw, i, new StringBuilder(raw[..i])) is var past && past > i)
            {
                i = past - 1;
            }
            else if (c is '"' or '\'' or '`')
            {
                var prefix = Prefix(raw, i);
                var verbatim = prefix.Contains('@', StringComparison.Ordinal);
                var nested = script ? c == '`' : prefix.Contains('$', StringComparison.Ordinal) || (python && prefix.Contains('f', StringComparison.OrdinalIgnoreCase));
                var inner = extended ? Math.Max(1, prefix.Count(p => p == '$')) : 1;
                for (i++; i < raw.Length && (raw[i] != c || (csharp && verbatim && Doubled(raw, i))); i++)
                {
                    if (nested && IsHole(raw, i, script, python, inner))
                    {
                        var open = 0;
                        i = HoleEnd(raw, i, script, python, inner, ref open, extended, holes) - 1;
                    }
                    else if (csharp && verbatim && Doubled(raw, i))
                    {
                        i++;
                    }
                    else if (raw[i] == '\\' && !verbatim)
                    {
                        i++;
                    }
                }
            }
        }

        return raw.Length;
    }

    private static bool Doubled(string raw, int at) => raw[at] == '"' && at + 1 < raw.Length && raw[at + 1] == '"';

    // How many quotes in a row start at the position.
    private static int RawQuotes(string raw, int at)
    {
        var quotes = 0;
        while (at + quotes < raw.Length && raw[at + quotes] == '"')
        {
            quotes++;
        }

        return quotes;
    }

    // The end of a regular expression literal that starts at the slash, or -1: a slash after a value is a division.
    private static int RegexEnd(string raw, int at, StringBuilder before)
    {
        var last = before.ToString().TrimEnd();
        if (last.Length > 0 && !"(,=:[!&|?{};+".Contains(last[^1], StringComparison.Ordinal))
        {
            return -1;
        }

        var set = false;
        for (var i = at + 1; i < raw.Length; i++)
        {
            if (raw[i] == '\\')
            {
                i++;
            }
            else if (raw[i] is '[' or ']')
            {
                set = raw[i] == '[';
            }
            else if (raw[i] == '/' && !set)
            {
                return i + 1;
            }
        }

        return -1;
    }
}
