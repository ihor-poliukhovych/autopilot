using System.Text.RegularExpressions;

namespace Autopilot.Core.Pipeline;

/// <summary>Which test method each assertion stands in, so that a removed line is listed under the test that lost it (ADR 0285).</summary>
internal static partial class AssertionStatements
{
    /// <param name="Id">The names of the enclosing classes or suites and of the method: the same test has it in both versions of a file.</param>
    /// <param name="Signature">The first line of the method, attributes aside.</param>
    /// <param name="Container">The signature of the enclosing class or suite, or empty.</param>
    public sealed record Owner(string Id, string Signature, string Container);

    private sealed record Scope(int From, int To, string Name, bool IsContainer);

    [GeneratedRegex(@"^\s*(?:[\w\[\]]+\s+)*?(?:class|record|struct)\s+(?<name>\w+)", RegexOptions.CultureInvariant)]
    private static partial Regex ContainerDeclaration();

    [GeneratedRegex(@"^\s*(?<call>describe|it|test)(?:\.\w+)*\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex SuiteCall();

    [GeneratedRegex(@"\(\s*(?<quote>['""`])(?<title>.*?)(?<!\\)\k<quote>", RegexOptions.CultureInvariant)]
    private static partial Regex Title();

    /// <summary>Every method of the file that stands in no other method, in order.</summary>
    public static List<Owner> Methods(string content, string path) => [.. Scopes(Read(content, path), path).Select(m => m.Owner)];

    /// <summary>Each assertion of <see cref="Of"/> with the method it stands in; null outside every method.</summary>
    public static List<(Owner? Owner, Assertion Assertion)> Owned(string content, string path, Regex assertion, IReadOnlySet<string> helpers)
    {
        var methods = Scopes(Read(content, path), path);
        return [.. Of(content, path, assertion, helpers)
            .Select(a => (methods.FirstOrDefault(m => m.From <= a.At && a.At <= m.To).Owner, a.Assertion))];
    }

    private static List<(int From, int To, Owner Owner)> Scopes(List<SourceLine> lines, string path)
    {
        var python = IsPython(path);
        var scopes = new List<Scope>();
        foreach (var (line, name, _) in Declarations(lines, path))
        {
            scopes.Add(new Scope(line, ScopeEnd(lines, line, python, call: false), name, false));
        }

        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Inside)
            {
                continue;
            }

            if (IsScript(path) && SuiteCall().Match(lines[i].Code) is { Success: true } call)
            {
                var title = Title().Match(lines[i].Raw);
                scopes.Add(new Scope(i, ScopeEnd(lines, i, python, call: true), title.Success ? title.Groups["title"].Value : Squash(lines[i].Raw), call.Groups["call"].Value == "describe"));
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

            var id = string.Join(" > ", around.Select(c => c.Name).Append(scope.Name));
            var container = around.Count > 0 ? Squash(lines[around[^1].From].Raw) : string.Empty;
            methods.Add((scope.From, scope.To, new Owner(id, Squash(lines[scope.From].Raw), container)));
        }

        return methods;
    }

    // The last line of what starts at the line: by indentation, by the closing parenthesis of a call, or by the braces of a body.
    private static int ScopeEnd(List<SourceLine> lines, int at, bool python, bool call)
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
        for (var i = at; i < lines.Count; i++)
        {
            foreach (var c in lines[i].Code)
            {
                // The brace of the body: one inside the parentheses of the parameters is not it.
                braced |= c == '{' && depth == 0;
                depth += c is '(' or '[' or '{' ? 1 : c is ')' or ']' or '}' ? -1 : 0;
            }

            if (depth <= 0 && !lines[i].Open && (call || braced || lines[i].Code.TrimEnd().EndsWith(';')))
            {
                return i;
            }
        }

        return lines.Count - 1;
    }
}
