using System.Text.RegularExpressions;

namespace Autopilot.Core.Pipeline;

/// <summary>Which test method each assertion stands in, so that a removed line is listed under the test that lost it (ADR 0285).</summary>
internal static partial class AssertionStatements
{
    /// <param name="Id">The names of the enclosing classes or suites, the name of the method and its parameters: the same test
    /// has it in both versions of a file, and two overloads do not share it.</param>
    /// <param name="Bare">The Id without the parameters.</param>
    /// <param name="Signature">The first line of the method, attributes aside.</param>
    /// <param name="Label">The method as a person reads it; null when nothing tells it from another, as with a title that is not found.</param>
    /// <param name="Container">The signature of the enclosing class or suite, or empty.</param>
    public sealed record Owner(string Id, string Bare, string Signature, string? Label, string Container);

    private sealed record Scope(int From, int To, string Name, bool IsContainer, string Parameters = "", string? Label = null);

    [GeneratedRegex(@"^\s*(?:[\w\[\]]+\s+)*?(?:class|record|struct)\s+(?<name>\w+)", RegexOptions.CultureInvariant)]
    private static partial Regex ContainerDeclaration();

    [GeneratedRegex(@"^\s*(?<call>describe|it|test)(?:\.\w+)*\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex SuiteCall();

    /// <summary>The line starts a test of a script, also a table test.</summary>
    public static bool IsTestCall(string line) => SuiteCall().Match(line) is { Success: true } call && call.Groups["call"].Value != "describe";

    // The same, also with a type argument after "each": "test.each<[number, number]>(". Only the rows of a table are read with
    // it, so that the tests an assertion is listed under stay as they were.
    [GeneratedRegex(@"^\s*(?<call>describe|it|test)(?:\.\w+)*(?:(?<=\.each)\s*(?<types><.*>))?\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex TypedSuiteCall();

    [GeneratedRegex(@"\(\s*(?<quote>['""`])(?<title>.*?)(?<!\\)\k<quote>", RegexOptions.CultureInvariant)]
    private static partial Regex Title();

    /// <summary>Every method of the file that stands in no other method, in order.</summary>
    /// <param name="typed">A table with a type argument is a test too.</param>
    public static List<Owner> Methods(string content, string path, bool extended = false, bool holes = false, bool typed = false) =>
        [.. Scopes(Read(content, path, extended, holes), path, typed).Select(m => m.Owner)];

    /// <summary>Each assertion of <see cref="Of"/> with the method it stands in; null outside every method.</summary>
    public static List<(Owner? Owner, Assertion Assertion, List<int> Lines)> Owned(string content, string path, Reading reading, IReadOnlySet<string> helpers, Regex? followed = null)
    {
        var methods = Scopes(Read(content, path, reading.Extended, reading.Holes), path);
        return [.. Of(content, path, reading, helpers, followed)
            .Select(a => ((Owner?)methods.FirstOrDefault(m => m.From <= a.At && a.At <= m.To).Owner, a.Assertion, a.Lines))];
    }

    /// <summary>Each assertion of <see cref="Of"/> that stands in a method, with the first line of that method and its own line; and the methods.</summary>
    public static (List<(Owner Owner, int From, int At, Assertion Assertion)> Assertions, List<Owner> Methods) Located(string content, string path, Reading reading, IReadOnlySet<string> helpers, Regex? followed)
    {
        var methods = Scopes(Read(content, path, reading.Extended, reading.Holes), path);
        return ([.. from a in Of(content, path, reading, helpers, followed)
            from m in methods
            where m.From <= a.At && a.At <= m.To
            select (m.Owner, m.From, a.At, a.Assertion)], [.. methods.Select(m => m.Owner)]);
    }

    /// <summary>The content with LF line ends, and its mask as <see cref="Read"/> fills it.</summary>
    public static (string Text, char[] Mask) Masked(string content, string path, Reading reading)
    {
        var text = content.Replace("\r\n", "\n", StringComparison.Ordinal);
        var mask = text.ToCharArray();
        Read(content, path, reading.Extended, reading.Holes, mask);
        return (text, mask);
    }

    private static List<(int From, int To, Owner Owner)> Scopes(List<SourceLine> lines, string path, bool typed = false)
    {
        var python = IsPython(path);
        var scopes = new List<Scope>();
        var ends = LineEnds(lines, path);
        foreach (var (line, name, _) in Declarations(lines, path))
        {
            var signature = Squash(lines[line].Raw);
            var (parameters, onOneLine) = python || IsScript(path) ? (string.Empty, true) : Parameters(lines, line, name);
            var label = onOneLine ? signature : $"{signature[..(signature.LastIndexOf('(') + 1)]}{parameters})";
            scopes.Add(new Scope(line, ScopeEnd(lines, line, python, call: false, ends), name, false, parameters, label));
        }

        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Inside)
            {
                continue;
            }

            if (IsScript(path) && (typed ? TypedSuiteCall() : SuiteCall()).Match(lines[i].Code) is { Success: true } call)
            {
                var signature = Squash(lines[i].Raw);
                var end = ScopeEnd(lines, i, python, call: true);
                var types = call.Groups["types"];
                var (title, at) = SuiteTitle(lines, i, end, call.Value.Contains(".each", StringComparison.Ordinal), types.Index + types.Length);
                var label = title is null ? null : at == i ? signature : $"{signature} \u2026 {Squash(lines[at].Raw)}";
                scopes.Add(new Scope(i, end, title ?? signature, call.Groups["call"].Value == "describe", Label: label));
            }
            else if (ContainerDeclaration().Match(lines[i].Code) is { Success: true } container)
            {
                scopes.Add(new Scope(i, ScopeEnd(lines, i, python, call: false), container.Groups["name"].Value, true));
            }
        }

        var methods = new List<(int From, int To, Owner Owner)>();
        var around = new List<Scope>();
        foreach (var scope in scopes.OrderBy(s => s.From))
        {
            // A function inside a method belongs to that method.
            if (methods.Count > 0 && scope.From <= methods[^1].To)
            {
                continue;
            }

            around.RemoveAll(c => c.To < scope.From);
            if (scope.IsContainer)
            {
                around.Add(scope);
                continue;
            }

            var bare = string.Join(" > ", around.Select(c => c.Name).Append(scope.Name));
            var container = around.Count > 0 ? Squash(lines[around[^1].From].Raw) : string.Empty;
            methods.Add((scope.From, scope.To, new Owner($"{bare}({scope.Parameters})", bare, Squash(lines[scope.From].Raw), scope.Label, container)));
        }

        return methods;
    }

    // What stands between the parentheses after the name of a method, on one line or on several.
    private static (string Text, bool OnOneLine) Parameters(List<SourceLine> lines, int at, string name)
    {
        var text = new System.Text.StringBuilder();
        var depth = 0;
        var from = Math.Max(0, lines[at].Code.IndexOf(name, StringComparison.Ordinal));
        for (var i = at; i < lines.Count; i++, from = 0)
        {
            var code = lines[i].Code;
            for (var c = from; c < code.Length; c++)
            {
                if (code[c] == ')' && --depth == 0)
                {
                    return (Squash(text.ToString()), i == at);
                }

                if (depth > 0)
                {
                    text.Append(code[c]);
                }

                depth += code[c] == '(' ? 1 : 0;
            }

            text.Append(' ');
        }

        return (string.Empty, true);
    }

    // The title of a suite or test call and the line it stands on. A table test has it in the parentheses after its table.
    private static (string? Title, int At) SuiteTitle(List<SourceLine> lines, int at, int end, bool table, int skip)
    {
        var depth = 0;
        var opened = false;
        for (var i = at; i <= end; i++)
        {
            var from = 0;
            var code = lines[i].Code;
            // The parentheses of a type argument are not those of the table.
            for (var c = i == at ? skip : 0; table && c < code.Length; c++)
            {
                opened |= code[c] == '(';
                depth += code[c] == '(' ? 1 : code[c] == ')' ? -1 : 0;
                if (opened && depth == 0)
                {
                    (table, from) = (false, c + 1);
                }
            }

            if (table)
            {
                continue;
            }

            var raw = lines[i].Raw;
            var title = Title().Match(raw, Math.Min(from, raw.Length));
            return title.Success ? (title.Groups["title"].Value, i) : (null, i);
        }

        return (null, at);
    }

    // The last line of what starts at the line: by indentation, by the closing parenthesis of a call, or by the braces of a body.
    // An arrow function with neither braces nor a semicolon ends where "ends" says so; else it would take in the tests below it.
    private static int ScopeEnd(List<SourceLine> lines, int at, bool python, bool call, ScriptLineEnds? ends = null)
    {
        if (python)
        {
            var indent = lines[at].Code.Length - lines[at].Code.TrimStart().Length;
            var last = End(lines, at, python: true);
            for (var i = last + 1; i < lines.Count; i++)
            {
                var code = lines[i].Code;
                if (lines[i].Inside || code.Trim().Length == 0)
                {
                    continue;
                }

                if (code.Length - code.TrimStart().Length <= indent)
                {
                    break;
                }

                last = i;
            }

            return last;
        }

        var depth = 0;
        var braced = false;
        var arrow = false;
        var angle = false;
        for (var i = at; i < lines.Count; i++)
        {
            var before = '\0';
            foreach (var c in lines[i].Code)
            {
                arrow |= depth == 0 && before == '=' && c == '>';
                angle |= arrow && depth == 0 && c == '<';
                before = c;
                // The brace of the body: one inside the parentheses of the parameters is not it.
                braced |= c == '{' && depth == 0;
                depth += c is '(' or '[' or '{' ? 1 : c is ')' or ']' or '}' ? -1 : 0;
            }

            if (depth <= 0 && !lines[i].Open && (call || braced || lines[i].Code.TrimEnd().EndsWith(';')
                || (arrow && ends?.EndsBody(i, angle) == true)))
            {
                return i;
            }
        }

        return lines.Count - 1;
    }
}
