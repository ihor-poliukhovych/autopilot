using System.Text.RegularExpressions;

namespace Autopilot.Core.Gate;

/// <summary>ADR 0267: with gate.scope "ci", which test classes cover a changed static web file or script harness.</summary>
public static partial class GateScopeSelector
{
    /// <summary>
    /// The longest class filter, whatever kind of file changed. cmd.exe takes 8191 characters for the whole command line, with the
    /// project path and the logger arguments beside the filter. A longer filter runs the project without one (issue 973).
    /// </summary>
    internal const int MaxFilterLength = 7000;

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// A changed script or style: <paramref name="Direct"/> are the names that stand for the file itself (its name and the test
    /// harnesses that load it), <paramref name="Reach"/> adds every script that imports one of them. <paramref name="Owners"/> run
    /// whole when no test class of theirs names a direct one; <paramref name="Searched"/> are the test projects that can see it.
    /// </summary>
    private sealed record WebTarget(string Path, bool Site, HashSet<string> Direct, HashSet<string> Reach, IReadOnlyList<string> Owners, HashSet<string> Searched);

    /// <summary>Null when the file is not one this rule knows, or its scripts cannot be read: it then counts as any other file.</summary>
    private static WebTarget? WebTargetOf(string path, string project, TestPlan plan, ProjectGraph graph, Func<string, IReadOnlyList<TestSource>?> scriptSources)
    {
        var isTest = graph.TestProjects.Contains(project);
        var site = !isTest && path.StartsWith(Folder(project) + "wwwroot/", StringComparison.OrdinalIgnoreCase);
        string[] extensions = site ? [".js", ".mjs", ".css", ".html"] : isTest ? [".js", ".mjs"] : [];
        if (!extensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        List<string> owners = isTest ? [project] : [.. ConventionTests(project, graph).Where(plan.TestProjects.Contains)];
        if (owners.Count == 0)
        {
            return null;
        }

        var dependents = Dependents([project], graph);
        var searched = plan.TestProjects.Where(t => dependents.Contains(t) || owners.Contains(t)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var siteScripts = new List<TestSource>();
        var harnesses = new List<TestSource>();
        foreach (var folder in searched.Append(project).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (scriptSources(folder) is not { } scripts)
            {
                return null;
            }

            (graph.TestProjects.Contains(folder) ? harnesses : siteScripts).AddRange(scripts);
        }

        var direct = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { FileName(path) };
        Grow(direct, harnesses);
        var reach = new HashSet<string>(direct, StringComparer.OrdinalIgnoreCase);
        Grow(reach, [.. siteScripts, .. harnesses]);
        return new WebTarget(path, site, direct, reach, owners, searched);
    }

    /// <summary>Adds every script that names (imports, loads) a script of the set, until no more do.</summary>
    private static void Grow(HashSet<string> names, List<TestSource> scripts)
    {
        var grew = true;
        while (grew)
        {
            grew = false;
            foreach (var script in scripts)
            {
                var name = FileName(script.Path);
                if (!names.Contains(name) && names.Any(n => Refers(script.Content, n)))
                {
                    names.Add(name);
                    grew = true;
                }
            }
        }
    }

    /// <summary>A script names another in a quoted string or at the end of a path: <c>'./dom.js'</c>, <c>`${dir}/pool.js`</c>.</summary>
    private static bool Refers(string content, string name) =>
        content.Contains(name, StringComparison.OrdinalIgnoreCase)
        && Matches(content, @"(?:['""`(]|/)" + Regex.Escape(name) + @"(?=['""`)?#])");

    /// <summary>
    /// One top-level type of a test project as the web rule reads it: its text without comment lines, and itself when it is a test
    /// class. A file name counts for the type that holds it, not for the other types of the file.
    /// </summary>
    private sealed record WebType(string Name, string Code, string? TestClass);

    private static IEnumerable<WebType> ReadWebTypes(TestSource source)
    {
        var tests = ChangedTests.ClassesIn(source.Content);
        return ChangedTests.TopTypes(source.Content).Select(t => new WebType(
            t.Name,
            // A file name in a comment is an example, not a use.
            string.Join('\n', t.Text.Split('\n').Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal))),
            tests.FirstOrDefault(c => c.Name == t.Name).Qualified));
    }

    /// <summary>
    /// The test classes of one project that cover the target, and whether one of them names the file itself. Covering: a file
    /// that names the file, a harness that loads it or a script that imports it, a class named after it, a class that reads the
    /// whole site folder, and every class that uses a type of such a file (a shared helper).
    /// </summary>
    private static (IReadOnlyList<string> Classes, bool Named) CoveringClasses(WebTarget target, IReadOnlyList<WebType> types)
    {
        var direct = WithUsers(types.Where(t => target.Direct.Any(n => NamedIn(t.Code, n))), types);
        var stem = Path.GetFileNameWithoutExtension(FileName(target.Path)).Replace("-", string.Empty, StringComparison.Ordinal);
        var covering = WithUsers(types.Where(t => target.Reach.Any(n => NamedIn(t.Code, n))
            || Matches(t.Name, "^" + Regex.Escape(stem) + "(Js|Ui|Page|Web)?Tests?$")
            || (target.Site && ReadsTheSiteFolder(t.Code))), types);
        covering.UnionWith(direct);
        return ([.. covering.Where(t => t.TestClass is not null).Select(t => t.TestClass!)], direct.Any(t => t.TestClass is not null));
    }

    private static HashSet<WebType> WithUsers(IEnumerable<WebType> seed, IReadOnlyList<WebType> all)
    {
        var found = new HashSet<WebType>(seed, ReferenceEqualityComparer.Instance);
        var queue = new Queue<WebType>(found);
        while (queue.TryDequeue(out var type))
        {
            foreach (var user in all)
            {
                if (!found.Contains(user) && user.Code.Contains(type.Name, StringComparison.Ordinal) && Mentions(user.Code, type.Name))
                {
                    found.Add(user);
                    queue.Enqueue(user);
                }
            }
        }

        return found;
    }

    private static bool NamedIn(string code, string name)
    {
        // A harness is also named without its extension; a page of the site never is, "pool" or "app" would match too much.
        var needle = name.EndsWith("-harness.mjs", StringComparison.OrdinalIgnoreCase) ? name[..^".mjs".Length] : name;
        if (name.Equals("index.html", StringComparison.OrdinalIgnoreCase) && code.Contains("Async(\"/\")", StringComparison.Ordinal))
        {
            return true;
        }

        return code.Contains(needle, StringComparison.OrdinalIgnoreCase) && Matches(code, @"(?<![\w.-])" + Regex.Escape(needle) + @"(?![\w-])");
    }

    /// <summary>A test that lists the site folder reads every file in it without naming one.</summary>
    private static bool ReadsTheSiteFolder(string code) =>
        code.Contains("wwwroot", StringComparison.OrdinalIgnoreCase)
        && Matches(code, @"\b(EnumerateFiles|GetFiles|EnumerateFileSystemEntries|GetFileSystemEntries|EnumerateFileSystemInfos|GetFileSystemInfos)\b");

    private static bool Matches(string content, string pattern)
    {
        try
        {
            return Regex.IsMatch(content, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    private static string FileName(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static string Folder(string project) => project[..(project.LastIndexOf('/') + 1)];
}
