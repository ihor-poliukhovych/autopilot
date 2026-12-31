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

    private const int DeepestNesting = 50;

    private readonly string _text;
    private readonly char[] _mask;
    private readonly string _code;
    private readonly int[] _close;
    private readonly bool _script;
    private readonly bool _java;
    private readonly TestFlow _flow = new([], [], [], []);
    // Each "if" that an earlier "if ... else" was read with.
    private readonly HashSet<int> _chained = [];

    private TestFlowReader(string text, char[] mask, string path)
    {
        (_text, _mask, _script, _java) = (text, mask, AssertionStatements.IsScript(path), path.EndsWith(".java", StringComparison.OrdinalIgnoreCase));
        if (path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
        {
            DirectiveReader.Take(_text, _mask, _flow.Regions);
        }

        _code = new string(_mask);
        _close = AssertionStatements.Closings(_mask);
    }

    [GeneratedRegex(@"(?<![\w$.@#])(?<word>if|try|return|throw)(?![\w$])", RegexOptions.CultureInvariant)]
    private static partial Regex FlowWord();

    // The calls of the test frameworks that end a test without a failure. Of the last group the argument decides.
    [GeneratedRegex(@"(?<![\w$.])(?:\w+\s*\.\s*){0,5}?(?:(?<call>Assert\s*\.\s*(?:Pass|Ignore|Inconclusive|Skip))|(?<call>(?:Assert\s*\.\s*Skip(?:When|Unless)|(?:Assume|Assumptions)\s*\.\s*\w+)))\s*(?=\()", RegexOptions.CultureInvariant)]
    private static partial Regex EndingCall();

    [GeneratedRegex(@"(?<![\w$.])(?<call>(?:this|ctx|context|t)\s*\.\s*skip)\s*(?=\()", RegexOptions.CultureInvariant)]
    private static partial Regex ScriptEndingCall();

    [GeneratedRegex(@"\G[A-Za-z_]\w*", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

    [GeneratedRegex(@"(?:=>|->|\bdelegate)\s*(?=\{)", RegexOptions.CultureInvariant)]
    private static partial Regex LambdaBody();

    // JUnit's calls are usually imported without their class.
    [GeneratedRegex(@"(?<![\w$.])(?<call>assume(?:True|False|That|NotNull|NoException)|abort)\s*(?=\()", RegexOptions.CultureInvariant)]
    private static partial Regex JavaEndingCall();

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

        // From the end, so the brace after a header of any length is known: a constraint or a return type may stand before it.
        var stop = _mask.Length;
        var stops = new int[_mask.Length + 1];
        stops[^1] = stop;
        for (var at = _mask.Length - 1; at >= 0; at--)
        {
            stop = _mask[at] is '{' or ';' or '=' ? at : stop;
            stops[at] = stop;
            if (_mask[at] == '(' && _close[at] > at && !Control.Contains(WordBefore(at)))
            {
                var next = Next(_close[at] + 1);
                if (CharAt(next) == '{' || (_script ? CharAt(next) == ':' : WordAt(next) is "where" or "throws"))
                {
                    AddFunction(stops[next]);
                }
            }
        }

        foreach (Match word in FlowWord().Matches(_code))
        {
            var after = word.Index + word.Length;
            switch (word.Value)
            {
                case "if" when !_chained.Contains(word.Index):
                    ReadIf(word.Index);
                    break;
                case "try":
                    ReadTry(word.Index, after);
                    break;
                case "return" when WordBefore(word.Index) != "yield" && CharAt(Next(after)) != ':':
                    AddJump(word.Index, after, "return");
                    break;
                case "throw" when IsStatement(word.Index):
                    AddJump(word.Index, after, "throw");
                    break;
            }
        }

        IEnumerable<Match> calls = (_script ? ScriptEndingCall() : EndingCall()).Matches(_code);
        foreach (var call in _java ? calls.Concat(JavaEndingCall().Matches(_code)) : calls)
        {
            var name = Item(call.Groups["call"].Index, call.Index + call.Length).Key;
            AddJump(call.Index, call.Index + call.Length, name.Contains("Assum", StringComparison.OrdinalIgnoreCase) || name.EndsWith("When", StringComparison.Ordinal) || name.EndsWith("Unless", StringComparison.Ordinal) ? null : name);
        }

        return _flow;
    }

    // One "if" with its whole "else" chain. The branches are read side by side, however long the chain is.
    private void ReadIf(int at)
    {
        FlowItem? chain = null;
        var branch = at;
        while (true)
        {
            var open = Next(branch + 2);
            if (CharAt(open) != '(' || _close[open] < 0)
            {
                return;
            }

            var header = Item(branch, _close[open] + 1);
            var end = StatementEnd(_close[open] + 1);
            var item = chain is { } earlier ? earlier.Then(new FlowItem(header.Key, "else " + header.Shown), " \u2026 ") : header;
            _flow.Regions.Add(new FlowRegion(_close[open], end, at, item));
            chain = item;
            var other = Next(end);
            if (WordAt(other) != "else")
            {
                return;
            }

            branch = Next(other + 4);
            if (WordAt(branch) != "if")
            {
                _flow.Regions.Add(new FlowRegion(other, StatementEnd(branch), at, item.Then(new FlowItem("else", "else"), " \u2026 ")));
                return;
            }

            _chained.Add(branch);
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

        var next = Next(_close[open] + 1);
        while (WordAt(next) == "catch")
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

            // Only a clause for every exception, with no filter, surely takes what is thrown.
            var takesAll = type is "" or "Exception" or "System.Exception" or "Throwable" or "final Exception" or "final Throwable";
            var filter = Next(end);
            if (WordAt(filter) == "when" && CharAt(Next(filter + 4)) == '(' && _close[Next(filter + 4)] is var filterEnd && filterEnd > 0)
            {
                type += " " + Item(filter, filterEnd + 1).Key;
                end = filterEnd + 1;
                takesAll = false;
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
                _flow.Regions.Add(new FlowRegion(open, _close[open], at, new FlowItem("try catch " + type, "try \u2026 " + shown), Guarded: true, TakesAll: takesAll));
            }

            next = Next(_close[body] + 1);
        }

        var last = Next(next + 7);
        if (WordAt(next) == "finally" && CharAt(last) == '{' && _close[last] > 0)
        {
            _flow.Finals.Add((new FlowRegion(open, next, at, new FlowItem("try finally", "try \u2026 finally")), new FlowRegion(last, _close[last], at, default)));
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
        if (CharAt(open) == '{' && _close[open] > open)
        {
            _flow.Functions.Add((open, _close[open]));
        }
    }

    /// <param name="key">What two spellings of the jump share; null when all of its text counts.</param>
    private void AddJump(int at, int after, string? key)
    {
        // A script ends a "return" at the end of its line.
        var line = after;
        while (line < _mask.Length && _mask[line] is ' ' or '\t')
        {
            line++;
        }

        var end = _script && key == "return" && CharAt(line) == '\n' ? after : PlainEnd(after);
        var item = Item(at, end);
        _flow.Jumps.Add(new FlowJump(at, end, item with { Key = key ?? item.Key }, key == "throw"));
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
            || (_script && _code.IndexOf('\n', before, at - before) >= 0 && !AssertionStatements.Continues(_code[Math.Max(0, before - 2)..(before + 1)], python: false));
    }

    // The position after the statement that starts at or after the position. Past the deepest nesting that a test file has, the
    // rest of the file counts as one statement: an odd file must not use up the stack.
    private int StatementEnd(int from, int depth = 0)
    {
        if (depth > DeepestNesting)
        {
            return _mask.Length;
        }

        var at = Next(from);
        if (CharAt(at) == '{')
        {
            return _close[at] < 0 ? _mask.Length : _close[at] + 1;
        }

        var word = WordAt(at);
        var next = Next(at + word.Length);
        if (word == "await" && WordAt(next) is "foreach" or "using")
        {
            return StatementEnd(next, depth + 1);
        }

        if (word == "for" && WordAt(next) == "await")
        {
            next = Next(next + 5);
        }

        if (word is "if" or "for" or "foreach" or "while" or "switch" or "using" or "lock" or "fixed" or "synchronized" && CharAt(next) == '(' && _close[next] > 0)
        {
            var end = StatementEnd(_close[next] + 1, depth + 1);
            while (word == "if" && WordAt(Next(end)) == "else")
            {
                var branch = Next(Next(end) + 4);
                var open = Next(branch + 2);
                if (WordAt(branch) != "if" || CharAt(open) != '(' || _close[open] < 0)
                {
                    return StatementEnd(branch, depth + 1);
                }

                end = StatementEnd(_close[open] + 1, depth + 1);
            }

            return end;
        }

        if (word == "do")
        {
            return PlainEnd(StatementEnd(next, depth + 1));
        }

        if (word == "try")
        {
            var end = StatementEnd(CharAt(next) == '(' && _close[next] > 0 ? _close[next] + 1 : next, depth + 1);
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
        // The last character of the statement so far, for a script whose statements end with their line.
        var last = -1;
        for (var i = from; i < _mask.Length; i++)
        {
            if (!char.IsWhiteSpace(_mask[i]))
            {
                last = i;
            }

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

                    last = i = _close[i];
                    break;
                case '\n' when _script && last >= 0 && !AssertionStatements.Continues(_code[Math.Max(from, last - 2)..(last + 1)], python: false)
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
