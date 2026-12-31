using System.Text.RegularExpressions;

namespace Autopilot.Core.Pipeline;

/// <summary>Reads the <see cref="TestFlow"/> of a Python file: blocks by indentation, a statement up to the end of its brackets.</summary>
internal sealed partial class PythonFlowReader(string text, char[] mask)
{
    private sealed record Statement(int Indent, int From, int To);

    private sealed record Chain(string Word, int Group, FlowItem Item, int From, int To);

    private readonly string _code = new(mask);
    private readonly TestFlow _flow = new([], [], [], []);

    [GeneratedRegex(@"\G(?:async\s+)?(?<word>if|elif|else|try|except|finally|def)\b", RegexOptions.CultureInvariant)]
    private static partial Regex Header();

    [GeneratedRegex(@"\G(?:(?<word>return|raise)\b|(?:pytest\.(?:skip|xfail)|self\.skipTest)\s*\()", RegexOptions.CultureInvariant)]
    private static partial Regex Jump();

    [GeneratedRegex(@"\s+as\s+\w+$", RegexOptions.CultureInvariant)]
    private static partial Regex Alias();

    public TestFlow Read()
    {
        var statements = Statements();
        // The last "if" or "try" of each indentation: what an "else" or "except" there belongs to.
        var chains = new Dictionary<int, Chain>();
        for (var k = 0; k < statements.Count; k++)
        {
            var (indent, from, to) = statements[k];
            var word = Header().Match(_code, from).Groups["word"].Value;
            var chain = word is "elif" or "else" or "except" or "finally" ? chains.GetValueOrDefault(indent) : null;
            foreach (var deeper in chains.Keys.Where(i => i > indent || (i == indent && chain is null)).ToList())
            {
                chains.Remove(deeper);
            }

            if (word.Length == 0)
            {
                AddJump(from, to);
                continue;
            }

            // A body stands on the lines below, or behind the colon.
            var colon = Colon(from, to);
            var inline = colon + 1 < to && _code[(colon + 1)..to].Trim().Length > 0;
            var last = k + 1;
            while (!inline && last < statements.Count && statements[last].Indent > indent)
            {
                last++;
            }

            var end = inline ? to : last < statements.Count ? statements[last].From : mask.Length + 1;
            var (key, shown) = AssertionStatements.Compact(text, mask, from, colon);
            var item = new FlowItem(key, shown);
            switch (word)
            {
                case "def":
                    _flow.Functions.Add((from, end));
                    break;
                case "if" or "try":
                    chains[indent] = new Chain(word, from, item, colon, end);
                    if (word == "if")
                    {
                        _flow.Regions.Add(new FlowRegion(colon, end, from, item));
                    }

                    break;
                case "elif" or "else" when chain?.Word == "if":
                    chains[indent] = chain with { Item = chain.Item.Then(item, " \u2026 ") };
                    _flow.Regions.Add(new FlowRegion(colon, end, chain.Group, chains[indent].Item));
                    break;
                case "except" when chain?.Word == "try":
                    var type = Alias().Replace(shown, string.Empty);
                    _flow.Regions.Add(new FlowRegion(colon, end, chain.Group, new FlowItem(type, shown)));
                    if (inline || !Rethrows(statements[(k + 1)..last]))
                    {
                        _flow.Regions.Add(new FlowRegion(chain.From, chain.To, chain.Group, new FlowItem("try " + type, "try \u2026 " + shown), Guarded: true,
                            TakesAll: type is "except" or "except Exception" or "except BaseException"));
                    }

                    break;
                case "finally" when chain?.Word == "try":
                    _flow.Finals.Add((new FlowRegion(chain.From, from, chain.Group, new FlowItem("try finally", "try \u2026 finally")), new FlowRegion(colon, end, chain.Group, default)));
                    break;
            }

            if (inline)
            {
                AddJump(colon + 1 + _code[(colon + 1)..to].TakeWhile(char.IsWhiteSpace).Count(), to);
            }
        }

        return _flow;
    }

    private void AddJump(int from, int to)
    {
        if (Jump().Match(_code, from) is { Success: true } jump)
        {
            var word = jump.Groups["word"].Value;
            _flow.Jumps.Add(new FlowJump(from, to, new FlowItem(word.Length > 0 ? word : "skip", AssertionStatements.Compact(text, mask, from, to).Shown), word == "raise"));
        }
    }

    // A clause that always ends with raising the same exception again hides no failure.
    private bool Rethrows(List<Statement> body) =>
        body.Count > 0 && body[^1].Indent == body[0].Indent && _code[body[^1].From..body[^1].To].Trim() == "raise"
        && !body.Exists(s => Header().IsMatch(_code, s.From) || _code.AsSpan(s.From).StartsWith("return"));

    private int Colon(int from, int to)
    {
        var depth = 0;
        for (var i = from; i < to; i++)
        {
            depth += mask[i] is '(' or '[' or '{' ? 1 : mask[i] is ')' or ']' or '}' ? -1 : 0;
            if (mask[i] == ':' && depth == 0 && (i + 1 >= to || mask[i + 1] != '='))
            {
                return i;
            }
        }

        return to;
    }

    // One entry per statement: a line, with the lines its brackets, strings or a backslash take in.
    private List<Statement> Statements()
    {
        var result = new List<Statement>();
        for (var start = 0; start < mask.Length;)
        {
            var from = start;
            while (from < mask.Length && mask[from] is ' ' or '\t')
            {
                from++;
            }

            var depth = 0;
            var end = from;
            for (; end < mask.Length && (mask[end] != '\n' || depth > 0 || (end > from && mask[end - 1] == '\\')); end++)
            {
                depth += mask[end] is '(' or '[' or '{' ? 1 : mask[end] is ')' or ']' or '}' ? -1 : 0;
            }

            if (_code[from..end].Trim().Length > 0)
            {
                result.Add(new Statement(from - start, from, end));
            }

            start = end + 1;
        }

        return result;
    }
}
