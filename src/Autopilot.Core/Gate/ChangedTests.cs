using System.Text;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Gate;

/// <summary>
/// A changed test file and the test classes declared in it. <see cref="ClassNames"/> are the simple names,
/// <see cref="QualifiedClassNames"/> the namespace-qualified ones (the same classes, same order, one per distinct name).
/// </summary>
public sealed record ChangedTestFile(string Path, IReadOnlyList<string> ClassNames, IReadOnlyList<string> QualifiedClassNames);

/// <summary>
/// Finds the test files a branch added or modified, from the change list the gate gets from git, with the
/// test classes declared in each (for a <c>dotnet test --filter FullyQualifiedName~Ns.X.</c> expression).
/// A test class is a top-level type that holds at least one test method itself; helper types and nested types are left out.
/// </summary>
public static partial class ChangedTests
{
    [GeneratedRegex(@"\b(?:class|record\s+class|record\s+struct|record|struct)\s+([A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex TypeRegex();

    [GeneratedRegex(@"\bnamespace\s+([A-Za-z_][A-Za-z0-9_.]*)\s*([;{])")]
    private static partial Regex NamespaceRegex();

    [GeneratedRegex(@"[\[,]\s*(?:[A-Za-z_][A-Za-z0-9_]*\.)*(?:Fact|Theory|Test|TestCase|TestCaseSource|TestMethod|DataTestMethod|SkippableFact|SkippableTheory)(?:Attribute)?\b(?!\w)")]
    private static partial Regex TestAttributeRegex();

    /// <summary>
    /// Returns Added, Modified and Renamed (under the new path) test files, in the order of
    /// <paramref name="changes"/>. Deleted files are never returned. A test file that declares no test class
    /// (or whose content cannot be read, <paramref name="readContent"/> returning null) is left out.
    /// Class names are unique per file, in order of appearance.
    /// </summary>
    public static IReadOnlyList<ChangedTestFile> Find(IReadOnlyList<FileChange> changes, Func<string, string?> readContent)
    {
        var result = new List<ChangedTestFile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in changes)
        {
            if (change.Kind == FileChangeKind.Deleted || !IsTestFile(change.Path)) continue;
            if (!seen.Add(change.Path.Replace('\\', '/'))) continue;
            var content = readContent(change.Path);
            if (content is null) continue;
            var classes = TestClasses(content);
            if (classes.Count == 0) continue;
            result.Add(new ChangedTestFile(
                change.Path,
                classes.Select(c => c.Name).Distinct(StringComparer.Ordinal).ToList(),
                classes.Select(c => c.Qualified).Distinct(StringComparer.Ordinal).ToList()));
        }
        return result;
    }

    /// <summary>The test classes declared in one source text: simple and namespace-qualified name (ADR 0236).</summary>
    public static IReadOnlyList<(string Name, string Qualified)> ClassesIn(string source) => TestClasses(source);

    /// <summary>A .cs file with a path segment ending in ".Tests", or under a "tests" folder.</summary>
    public static bool IsTestFile(string path)
    {
        if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return false;
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            if (segments[i].EndsWith(".Tests", StringComparison.OrdinalIgnoreCase)
                || segments[i].Equals("tests", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>The types of one source that are not nested in another, each with the text from its keyword to its closing brace (ADR 0267).</summary>
    internal static IReadOnlyList<(string Name, string Text)> TopTypes(string source)
    {
        var text = Blank(source);
        var found = new List<(string, string)>();
        var end = 0;
        foreach (Match m in TypeRegex().Matches(text))
        {
            if (m.Index < end) continue;
            var open = BodyOpen(text, m.Index + m.Length);
            if (open < 0) continue;
            var depth = 0;
            for (end = open; end < text.Length; end++)
            {
                if (text[end] == '{') depth++;
                else if (text[end] == '}' && --depth == 0) break;
            }

            found.Add((m.Groups[1].Value, source[m.Index..Math.Min(end + 1, source.Length)]));
        }

        return found;
    }

    private sealed record TypeScope(string Name, int BodyStart, int BodyEnd);

    private sealed record NamespaceScope(string Name, int BodyStart, int BodyEnd);

    private static List<(string Name, string Qualified)> TestClasses(string source)
    {
        var text = Blank(source);
        var match = new int[text.Length + 1];
        var stack = new Stack<int>();
        Array.Fill(match, -1);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '{') stack.Push(i);
            else if (text[i] == '}' && stack.Count > 0) match[stack.Pop()] = i;
        }

        var fileScoped = "";
        var blocks = new List<NamespaceScope>();
        foreach (Match m in NamespaceRegex().Matches(text))
        {
            if (m.Groups[2].Value == ";") fileScoped = m.Groups[1].Value;
            else
            {
                var open = m.Groups[2].Index;
                blocks.Add(new NamespaceScope(m.Groups[1].Value, open, match[open] < 0 ? text.Length : match[open]));
            }
        }

        var types = new List<TypeScope>();
        foreach (Match m in TypeRegex().Matches(text))
        {
            var open = BodyOpen(text, m.Index + m.Length);
            if (open < 0) continue;
            types.Add(new TypeScope(m.Groups[1].Value, open, match[open] < 0 ? text.Length : match[open]));
        }

        var found = new List<(string, string)>();
        foreach (var type in types)
        {
            // Nested in another type: not a test class of its own.
            if (types.Any(o => o != type && o.BodyStart < type.BodyStart && type.BodyStart < o.BodyEnd)) continue;
            if (!HasOwnTestMethod(text, type, types)) continue;
            var parts = new List<string>();
            if (fileScoped.Length > 0) parts.Add(fileScoped);
            parts.AddRange(blocks.Where(b => b.BodyStart < type.BodyStart && type.BodyStart < b.BodyEnd)
                .OrderBy(b => b.BodyStart).Select(b => b.Name));
            parts.Add(type.Name);
            found.Add((type.Name, string.Join('.', parts)));
        }
        return found;
    }

    /// <summary>Index of the '{' that opens the type body, skipping a record's parameter list; -1 for a body-less record.</summary>
    private static int BodyOpen(string text, int from)
    {
        var parens = 0;
        for (var i = from; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '(') parens++;
            else if (c == ')') parens--;
            else if (parens == 0 && c == '{') return i;
            else if (parens == 0 && c == ';') return -1;
        }
        return -1;
    }

    private static bool HasOwnTestMethod(string text, TypeScope type, List<TypeScope> all)
    {
        foreach (Match m in TestAttributeRegex().Matches(text, type.BodyStart))
        {
            if (m.Index >= type.BodyEnd) return false;
            if (all.Any(o => o != type && o.BodyStart > type.BodyStart && o.BodyStart < m.Index && m.Index < o.BodyEnd)) continue;
            return true;
        }
        return false;
    }

    /// <summary>Replaces comments, string literals and char literals with spaces so braces and keywords in them are ignored.</summary>
    private static string Blank(string s)
    {
        var sb = new StringBuilder(s.Length);
        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            var next = i + 1 < s.Length ? s[i + 1] : '\0';
            if (c == '/' && next == '/')
            {
                while (i < s.Length && s[i] != '\n') { sb.Append(' '); i++; }
            }
            else if (c == '/' && next == '*')
            {
                var end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                var stop = end < 0 ? s.Length : end + 2;
                for (; i < stop; i++) sb.Append(' ');
            }
            else if (c == '"' && s.AsSpan(i).StartsWith("\"\"\""))
            {
                var quotes = 0;
                while (i + quotes < s.Length && s[i + quotes] == '"') quotes++;
                var end = s.IndexOf(new string('"', quotes), i + quotes, StringComparison.Ordinal);
                var stop = end < 0 ? s.Length : end + quotes;
                for (; i < stop; i++) sb.Append(' ');
            }
            else if (c == '"')
            {
                var verbatim = i > 0 && (s[i - 1] == '@' || (i > 1 && s[i - 1] == '$' && s[i - 2] == '@') || (i > 1 && s[i - 1] == '@' && s[i - 2] == '$'));
                sb.Append(' ');
                i++;
                while (i < s.Length)
                {
                    if (verbatim && s[i] == '"' && i + 1 < s.Length && s[i + 1] == '"') { sb.Append("  "); i += 2; continue; }
                    if (!verbatim && s[i] == '\\' && i + 1 < s.Length) { sb.Append("  "); i += 2; continue; }
                    if (s[i] == '"') { sb.Append(' '); i++; break; }
                    sb.Append(s[i] == '\n' ? '\n' : ' ');
                    i++;
                }
            }
            else if (c == '\'' && i + 2 < s.Length)
            {
                // A char literal: 'x' or '\x'. Anything else is left alone.
                var len = s[i + 1] == '\\' ? s.IndexOf('\'', i + 3) - i + 1 : (s[i + 2] == '\'' ? 3 : 0);
                if (len > 0 && len <= 10) { sb.Append(' ', len); i += len; }
                else { sb.Append(c); i++; }
            }
            else { sb.Append(c); i++; }
        }
        return sb.ToString();
    }
}
