using System.Text.RegularExpressions;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// Reads the <see cref="TestFlow"/> of a C#, Java or script file from its mask, where comments are blank and strings are quotes.
/// Like the reading of the assertions, this reads brackets and words; it is not a parser.
/// </summary>
internal sealed partial class TestFlowReader
{
    private static readonly HashSet<string> Control = new(StringComparer.Ordinal)
    {
        "if", "for", "foreach", "while", "switch", "using", "lock", "fixed", "catch", "when", "synchronized", "with", "await", "try",
    };

    private readonly string _text;
    private readonly char[] _mask;
    private readonly string _code;
    private readonly int[] _close;
    private readonly bool _script;
    private readonly TestFlow _flow = new([], [], []);

    private TestFlowReader(string text, char[] mask, string path)
    {
        (_text, _mask, _script) = (text, mask, AssertionStatements.IsScript(path));
        if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            ReadDirectives();
        }

        _code = new string(_mask);
        _close = AssertionStatements.Closings(_mask);
    }

    [GeneratedRegex(@"(?<![\w$.@#])(?<word>if|try|return|throw)(?![\w$])", RegexOptions.CultureInvariant)]
    private static partial Regex FlowWord();

    [GeneratedRegex(@"\G[A-Za-z_]\w*", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    [GeneratedRegex(@"(?:=>|->|\bdelegate)\s*(?=\{)", RegexOptions.CultureInvariant)]
    private static partial Regex LambdaBody();

    // The brace of a body after a parameter list: a constraint or a return type may stand between them.
    [GeneratedRegex(@"\G\s*(?:(?:where|throws)\b[^{;=]*)?(?=\{)", RegexOptions.CultureInvariant)]
    private static partial Regex MethodBody();

    [GeneratedRegex(@"\G\s*(?::[^{;=]*)?(?=\{)", RegexOptions.CultureInvariant)]
    private static partial Regex ScriptMethodBody();

    [GeneratedRegex(@"^#\s*(?<word>if|elif|else|endif)\b", RegexOptions.CultureInvariant)]
    private static partial Regex Directive();

    public static TestFlow Read(string content, string path, AssertionStatements.Reading reading)
    {
        var (text, mask) = AssertionStatements.Masked(content, path, reading);
        return path.EndsWith(".py", StringComparison.OrdinalIgnoreCase)
            ? new PythonFlowReader(text, mask).Read()
            : new TestFlowReader(text, mask, path).Read();
    }

    private TestFlow Read()
    {
        foreach (Match body in LambdaBody().Matches(_code))
        {
            AddFunction(body.Index + body.Length);
        }

        for (var open = 0; open < _mask.Length; open++)
        {
            if (_mask[open] == '(' && _close[open] > open && !Control.Contains(WordBefore(open))
                && (_script ? ScriptMethodBody() : MethodBody()).Match(_code, _close[open] + 1) is { Success: true } body)
            {
                AddFunction(body.Index + body.Length);
            }
        }

        foreach (Match word in FlowWord().Matches(_code))
        {
            var after = word.Index + word.Length;
            switch (word.Value)
            {
                case "if":
                    ReadIf(word.Index, after);
                    break;
                case "try":
                    ReadTry(word.Index, after);
                    break;
                case "return" when WordBefore(word.Index) != "yield" && CharAt(Next(after)) != ':':
                    AddJump(word.Index, after, throws: false);
                    break;
                case "throw" when IsStatement(word.Index):
                    AddJump(word.Index, after, throws: true);
                    break;
            }
        }

        return _flow;
    }

    // The "#if" regions. Their lines are blank for the rest of the reading: "#if (X)" is no "if (X)".
    private void ReadDirectives()
    {
        var open = new Stack<(int From, FlowItem First, FlowItem Item, int Group)>();
        void Close(int to)
        {
            var (from, _, item, group) = open.Pop();
            _flow.Regions.Add(new FlowRegion(from, to, group, item));
        }

        for (var start = 0; start < _text.Length;)
        {
            var end = _text.IndexOf('\n', start);
            end = end < 0 ? _text.Length : end;
            var at = start;
            while (at < end && char.IsWhiteSpace(_mask[at]))
            {
                at++;
            }

            if (at < end && _mask[at] == '#')
            {
                var (key, shown) = AssertionStatements.Compact(_text, _mask, at, end);
                var word = Directive().Match(shown).Groups["word"].Value;
                if (word == "if")
                {
                    open.Push((end, new FlowItem(key, shown), new FlowItem(key, shown), -1 - at));
                }
                else if (word.Length > 0 && open.Count > 0)
                {
                    var (_, first, _, group) = open.Peek();
                    Close(at);
                    if (word != "endif")
                    {
                        open.Push((end, first, new FlowItem($"{first.Key} {key}", $"{first.Shown} \u2026 {shown}"), group));
                    }
                }

                Array.Fill(_mask, ' ', start, end - start);
            }

            start = end + 1;
        }

        while (open.Count > 0)
        {
            Close(_text.Length + 1);
        }
    }

    private void ReadIf(int at, int after)
    {
        var open = Next(after);
        if (CharAt(open) != '(' || _close[open] < 0)
        {
            return;
        }

        var header = Item(at, _close[open] + 1);
        var end = StatementEnd(_close[open] + 1);
        _flow.Regions.Add(new FlowRegion(_close[open], end, at, header));
        var other = Next(end);
        if (WordAt(other) == "else")
        {
            _flow.Regions.Add(new FlowRegion(other, StatementEnd(other + 4), at, new FlowItem("else " + header.Key, header.Shown + " \u2026 else")));
        }
    }

    private void ReadTry(int at, int after)
    {
        var open = Next(after);
        // Java: the resources of the try.
        open = CharAt(open) == '(' && _close[open] > 0 ? Next(_close[open] + 1) : open;
        if (CharAt(open) != '{' || _close[open] < 0)
        {
            return;
        }

        for (var next = Next(_close[open] + 1); WordAt(next) == "catch";)
        {
            var (type, caught, end) = ("", "", next + 5);
            var bracket = Next(end);
            if (CharAt(bracket) == '(' && _close[bracket] > 0)
            {
                end = _close[bracket] + 1;
                var declared = AssertionStatements.Compact(_text, _mask, bracket + 1, end - 1).Shown;
                var space = declared.LastIndexOf(' ');
                caught = declared[(space + 1)..];
                type = _script ? "" : space > 0 ? declared[..space] : declared;
            }

            var filter = Next(end);
            if (WordAt(filter) == "when" && CharAt(Next(filter + 4)) == '(' && _close[Next(filter + 4)] is var filterEnd && filterEnd > 0)
            {
                type += " " + Item(filter, filterEnd + 1).Key;
                end = filterEnd + 1;
            }

            var body = Next(end);
            if (CharAt(body) != '{' || _close[body] < 0)
            {
                return;
            }

            var shown = Item(next, end).Shown;
            _flow.Regions.Add(new FlowRegion(body, _close[body], at, new FlowItem("catch " + type, shown)));
            if (!Rethrows(body, caught))
            {
                _flow.Regions.Add(new FlowRegion(open, _close[open], at, new FlowItem("try catch " + type, "try \u2026 " + shown), Guarded: true));
            }

            next = Next(_close[body] + 1);
        }
    }

    // A clause that always ends with throwing the same exception again hides no failure.
    private bool Rethrows(int body, string caught)
    {
        var code = _code[(body + 1).._close[body]].TrimEnd().TrimEnd(';').TrimEnd();
        var last = code[(code.LastIndexOfAny([';', '\n', '{', '}']) + 1)..].Trim();
        return !FlowWord().Matches(code).Any(m => m.Value != "throw")
            && (last == "throw" || (caught.Length > 0 && last == "throw " + caught));
    }

    private void AddFunction(int open)
    {
        if (_close[open] > open)
        {
            _flow.Functions.Add((open, _close[open]));
        }
    }

    private void AddJump(int at, int after, bool throws)
    {
        // A script ends a "return" at the end of its line.
        var line = after;
        while (line < _mask.Length && _mask[line] is ' ' or '\t')
        {
            line++;
        }

        var end = _script && !throws && CharAt(line) == '\n' ? after : PlainEnd(after);
        _flow.Jumps.Add(new FlowJump(at, end, new FlowItem(throws ? "throw" : "return", Item(at, end).Shown), throws));
    }

    // "x ?? throw ..." and "_ => throw ..." are values, not statements.
    private bool IsStatement(int at)
    {
        var before = at - 1;
        while (before >= 0 && char.IsWhiteSpace(_mask[before]))
        {
            before--;
        }

        return before < 0 || _mask[before] is ';' or '{' or '}' or ')' || WordBefore(at) is "else" or "do"
            || (_script && _code.IndexOf('\n', before, at - before) >= 0 && !AssertionStatements.Continues(_code[..(before + 1)], python: false));
    }

    // The position after the statement that starts at or after the position.
    private int StatementEnd(int from)
    {
        var at = Next(from);
        if (CharAt(at) == '{')
        {
            return _close[at] < 0 ? _mask.Length : _close[at] + 1;
        }

        var word = WordAt(at);
        var next = Next(at + word.Length);
        if (word == "await" && WordAt(next) is "foreach" or "using")
        {
            return StatementEnd(next);
        }

        if (word == "for" && WordAt(next) == "await")
        {
            next = Next(next + 5);
        }

        if (word is "if" or "for" or "foreach" or "while" or "switch" or "using" or "lock" or "fixed" or "synchronized" && CharAt(next) == '(' && _close[next] > 0)
        {
            var end = StatementEnd(_close[next] + 1);
            return word == "if" && WordAt(Next(end)) == "else" ? StatementEnd(Next(end) + 4) : end;
        }

        if (word == "do")
        {
            return PlainEnd(StatementEnd(next));
        }

        if (word == "try")
        {
            var end = StatementEnd(CharAt(next) == '(' && _close[next] > 0 ? _close[next] + 1 : next);
            while (WordAt(Next(end)) is "catch" or "finally")
            {
                var body = _code.IndexOf('{', Next(end));
                end = body < 0 || _close[body] < 0 ? _mask.Length : _close[body] + 1;
            }

            return end;
        }

        return PlainEnd(at);
    }

    // The position after the ";", before the bracket that closes the block, or in a script the end of the last line.
    private int PlainEnd(int from)
    {
        for (var i = from; i < _mask.Length; i++)
        {
            switch (_mask[i])
            {
                case ';':
                    return i + 1;
                case ')' or ']' or '}':
                    return i;
                case '(' or '[' or '{':
                    if (_close[i] < 0)
                    {
                        return _mask.Length;
                    }

                    i = _close[i];
                    break;
                case '\n' when _script && _code[from..i].Trim() is { Length: > 0 } line && !AssertionStatements.Continues(line, python: false)
                    && Next(i) is var next && !AssertionStatements.Continuation(_code.Substring(next, Math.Min(2, _mask.Length - next))):
                    return i;
            }
        }

        return _mask.Length;
    }

    private FlowItem Item(int from, int to)
    {
        var (key, shown) = AssertionStatements.Compact(_text, _mask, from, to);
        return new FlowItem(key, shown);
    }

    private char CharAt(int at) => at < _mask.Length ? _mask[at] : '\0';

    private string WordAt(int at) => at < _mask.Length ? Word().Match(_code, at).Value : string.Empty;

    private int Next(int at)
    {
        while (at < _mask.Length && char.IsWhiteSpace(_mask[at]))
        {
            at++;
        }

        return at;
    }

    private string WordBefore(int at)
    {
        var end = at;
        while (end > 0 && char.IsWhiteSpace(_mask[end - 1]))
        {
            end--;
        }

        var from = end;
        while (from > 0 && (char.IsLetterOrDigit(_mask[from - 1]) || _mask[from - 1] == '_'))
        {
            from--;
        }

        return _code[from..end];
    }
}
