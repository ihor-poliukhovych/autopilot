using System.Text;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// The rows of the table tests of a file, each with the test method it belongs to: <c>[InlineData]</c>, <c>[TestCase]</c> and
/// <c>[DataRow]</c> attributes, and the rows of the array given to <c>test.each</c>, <c>it.each</c> (ADR 0313). The expected
/// values of such a test stand in its rows, not in an assertion. They are read from the mask of <see cref="Read"/>, where
/// comments are blank and strings are quotes, so that a bracket or a mark in them counts for nothing.
/// </summary>
internal static partial class AssertionStatements
{
    /// <param name="Key">The row without comments, trailing commas and whitespace outside its strings, its attribute without
    /// namespace and suffix: two spellings of a row are equal.</param>
    /// <param name="Text">The row as it is shown to a person.</param>
    public readonly record struct Row(string Key, string Text);

    private static readonly HashSet<string> RowAttributes = new(StringComparer.Ordinal) { "InlineData", "TestCase", "DataRow" };

    [GeneratedRegex(@"(?<![\w$.])(?:describe|it|test)(?:\.\w+)*\.each(?![\w$])", RegexOptions.CultureInvariant)]
    private static partial Regex EachCall();

    // The start of one attribute of a list, with its target and type arguments, up to the bracket of its arguments.
    [GeneratedRegex(@"\G\s*(?:\w+\s*:(?!:)\s*)?(?<name>(?:global::)?[\w.]+)\s*(?<types><[^()]*>)?\s*(?=\()", RegexOptions.CultureInvariant)]
    private static partial Regex Attribute();

    /// <summary>The rows of the file in order, each with the test method after (C#) or around (a script) it. A row of no test method is left out.</summary>
    public static List<(Owner Owner, Row Row)> Rows(string content, string path) => Table(content, path).Rows;

    /// <summary>True when the two versions are equal once the rows of their test methods are taken out, layout aside. A changed comment counts as a change.</summary>
    public static bool OnlyRowsChanged(string before, string now, string path)
    {
        var (old, current) = (Table(before, path), Table(now, path));
        // Both have to be equal: without comments a line that moved into one is seen, and with them the text that only looks like one.
        return string.Equals(old.Rest(comments: false), current.Rest(comments: false), StringComparison.Ordinal)
            && string.Equals(old.Rest(comments: true), current.Rest(comments: true), StringComparison.Ordinal);
    }

    private sealed record TableFile(string Text, char[] Mask, bool[] Taken, List<(Owner Owner, Row Row)> Rows)
    {
        // What is left beside the rows. A space stays only between two characters that it can tell apart.
        public string Rest(bool comments)
        {
            var rest = new StringBuilder();
            var space = false;
            for (var i = 0; i < Text.Length; i++)
            {
                if (Taken[i])
                {
                    continue;
                }

                // What the reading took for a comment can be code after a "//" in a regular expression.
                if (char.IsWhiteSpace(Mask[i]) && (!comments || char.IsWhiteSpace(Text[i])))
                {
                    space = true;
                    continue;
                }

                if (space && rest.Length > 0 && !"()[]{},;".Contains(rest[^1], StringComparison.Ordinal) && !"()[]{},;".Contains(Text[i], StringComparison.Ordinal))
                {
                    rest.Append(' ');
                }

                space = false;
                rest.Append(Text[i]);
            }

            return rest.ToString();
        }
    }

    private static TableFile Table(string content, string path)
    {
        var text = content.Replace("\r\n", "\n", StringComparison.Ordinal);
        var script = IsScript(path);
        var file = new TableFile(text, text.ToCharArray(), new bool[text.Length], []);
        var lines = Read(content, path, extended: true, mask: file.Mask);
        var holds = script ? text.Contains(".each", StringComparison.Ordinal) : text.Contains("Data", StringComparison.Ordinal) || text.Contains("TestCase", StringComparison.Ordinal);
        if (IsPython(path) || !holds)
        {
            return file;
        }

        var starts = new int[lines.Count];
        for (var n = 1; n < lines.Count; n++)
        {
            starts[n] = starts[n - 1] + lines[n - 1].Raw.Length + 1;
        }

        var scopes = Scopes(lines, path, typed: true);
        var froms = scopes.Select(s => s.From).ToArray();
        // The test method of a row: in a script the one whose call starts on the line of the table, else the next one.
        Owner? OwnerAt(int offset)
        {
            var line = Array.BinarySearch(starts, offset);
            line = line < 0 ? ~line - 1 : line;
            var at = Array.BinarySearch(froms, line);
            at = at < 0 ? ~at : at;
            return at < froms.Length && (!script || froms[at] == line) ? scopes[at].Owner : null;
        }

        // A preprocessor line is no code: it does not stand between an attribute list and what is before it. It is blank for
        // the reading of the rows only, so that an added "#if" is still a change of the file.
        var mask = (char[])file.Mask.Clone();
        for (var n = 0; !script && n < lines.Count; n++)
        {
            if (lines[n].Code.TrimStart().StartsWith('#'))
            {
                Array.Fill(mask, ' ', starts[n], lines[n].Raw.Length);
            }
        }

        var close = Closings(mask);
        if (script)
        {
            ScriptRows(file, close, OwnerAt);
        }
        else
        {
            AttributeRows(file with { Mask = mask }, close, OwnerAt);
        }

        return file;
    }

    // The rows of the attribute lists: "[Theory, InlineData(1, 2)]" holds one. A bracket inside an expression is no list.
    private static void AttributeRows(TableFile file, int[] close, Func<int, Owner?> ownerAt)
    {
        var (text, mask, taken, rows) = file;
        var code = new string(mask);
        var previous = '\0';
        for (var open = 0; open < mask.Length; open++)
        {
            var list = mask[open] == '[' && previous is '\0' or ']' or '{' or '}' or ';' && close[open] > open;
            if (!char.IsWhiteSpace(mask[open]))
            {
                previous = mask[open];
            }

            if (!list)
            {
                continue;
            }

            var end = close[open];
            var found = false;
            for (var item = open + 1; item < end; item++)
            {
                var attribute = Attribute().Match(code, item);
                var bracket = attribute.Index + attribute.Length;
                var name = attribute.Groups["name"].Value.Split('.', ':')[^1];
                name = name.EndsWith("Attribute", StringComparison.Ordinal) ? name[..^"Attribute".Length] : name;
                if (attribute.Success && RowAttributes.Contains(name) && close[bracket] > bracket && close[bracket] < end && ownerAt(attribute.Groups["name"].Index) is { } owner)
                {
                    var from = attribute.Groups["name"].Index;
                    var last = close[bracket];
                    var types = attribute.Groups["types"];
                    var key = name + (types.Success ? Compact(text, mask, types.Index, types.Index + types.Length).Key : string.Empty) + Compact(text, mask, bracket, last + 1).Key;
                    rows.Add((owner, new Row(key, $"[{Compact(text, mask, from, last + 1).Shown}]")));
                    Take(mask, taken, from, last);
                    found = true;
                }

                // On to the next attribute of the list.
                while (item < end && mask[item] != ',')
                {
                    item = mask[item] is '(' or '[' or '{' && close[item] > item ? close[item] + 1 : item + 1;
                }
            }

            if (found && Enumerable.Range(open + 1, end - open - 1).All(i => taken[i] || char.IsWhiteSpace(mask[i])))
            {
                taken[open] = taken[end] = true;
            }

            open = end;
            previous = ']';
        }
    }

    // A row of a list is taken out with the comma that joins it to the rest.
    private static void Take(char[] mask, bool[] taken, int from, int last)
    {
        Array.Fill(taken, true, from, last - from + 1);
        var next = last + 1;
        while (next < mask.Length && char.IsWhiteSpace(mask[next]))
        {
            next++;
        }

        if (next < mask.Length && mask[next] == ',')
        {
            taken[next] = true;
            return;
        }

        var before = from - 1;
        while (before >= 0 && (taken[before] || char.IsWhiteSpace(mask[before])))
        {
            before--;
        }

        if (before >= 0 && mask[before] == ',')
        {
            taken[before] = true;
        }
    }

    // The elements of the array that is the table of a test.each call, also one with a type argument.
    private static void ScriptRows(TableFile file, int[] close, Func<int, Owner?> ownerAt)
    {
        var (text, mask, taken, rows) = file;
        int Next(int i)
        {
            while (i < mask.Length && char.IsWhiteSpace(mask[i]))
            {
                i++;
            }

            return i;
        }

        foreach (Match call in EachCall().Matches(new string(mask)))
        {
            var i = Next(call.Index + call.Length);
            if (i < mask.Length && mask[i] == '<')
            {
                for (var depth = 0; i < mask.Length; i++)
                {
                    depth += mask[i] == '<' ? 1 : mask[i] == '>' && mask[i - 1] != '=' ? -1 : 0;
                    if (depth == 0)
                    {
                        break;
                    }
                }

                i = Next(i + 1);
            }

            var open = i < mask.Length && mask[i] == '(' ? Next(i + 1) : mask.Length;
            if (open >= mask.Length || mask[open] != '[' || close[open] < 0 || ownerAt(call.Index) is not { } owner)
            {
                continue;
            }

            var from = open + 1;
            for (var j = from; j <= close[open]; j++)
            {
                if (j < close[open] && mask[j] is '(' or '[' or '{' && close[j] > j)
                {
                    j = close[j];
                }
                else if (j == close[open] || mask[j] == ',')
                {
                    var (key, shown) = Compact(text, mask, from, j);
                    if (key.Length > 0)
                    {
                        rows.Add((owner, new Row(key, shown)));
                    }

                    from = j + 1;
                }
            }

            Array.Fill(taken, true, open + 1, close[open] - open - 1);
        }
    }

    // For each opening bracket the index of the one that closes it, or -1. One that nothing closes does not take the bracket of another.
    internal static int[] Closings(char[] mask)
    {
        var close = new int[mask.Length];
        Array.Fill(close, -1);
        var open = new Stack<int>();
        for (var i = 0; i < mask.Length; i++)
        {
            if (mask[i] is '(' or '[' or '{')
            {
                open.Push(i);
            }
            else if (mask[i] is ')' or ']' or '}')
            {
                var kind = mask[i] == ')' ? '(' : mask[i] == ']' ? '[' : '{';
                if (open.Any(o => mask[o] == kind))
                {
                    int at;
                    do
                    {
                        at = open.Pop();
                    }
                    while (mask[at] != kind);

                    close[at] = i;
                }
            }
        }

        return close;
    }

    // A part of the file without its comments: the key has no whitespace outside strings and no trailing comma, the shown text
    // one space where there was whitespace.
    internal static (string Key, string Shown) Compact(string text, char[] mask, int from, int to)
    {
        var key = new StringBuilder();
        var shown = new StringBuilder();
        var space = false;
        for (var i = from; i < to; i++)
        {
            if (char.IsWhiteSpace(mask[i]))
            {
                space = true;
                continue;
            }

            if (space && shown.Length > 0)
            {
                shown.Append(' ');
            }

            space = false;
            if (mask[i] is ')' or ']' or '}' && key.Length > 1 && key[^1] == ',' && !",([{".Contains(key[^2], StringComparison.Ordinal))
            {
                key.Length--;
            }

            key.Append(text[i]);
            shown.Append(text[i]);
        }

        return (key.ToString(), shown.ToString());
    }
}
