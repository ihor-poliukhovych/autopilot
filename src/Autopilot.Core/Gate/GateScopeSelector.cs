using System.Xml.Linq;
using Autopilot.Core.Config;

namespace Autopilot.Core.Gate;

/// <summary>
/// What the gate runs after the one solution build: every test (<see cref="IsAffected"/> false) or only
/// <see cref="TestProjects"/>. <see cref="Description"/> is the line the gate log shows.
/// </summary>
public sealed record TestPlan(bool IsAffected, IReadOnlyList<string> TestProjects, string Description, bool BuildOnly = false)
{
    /// <summary>The changed projects (not test projects) the selection found; empty when the plan fell back before it knew them.</summary>
    public IReadOnlyList<string> ChangedProjects { get; init; } = [];

    /// <summary>Changed projects that no test project covers, by reference or by the Foo to Foo.Tests naming rule (ADR 0108).</summary>
    public IReadOnlyList<string> UncoveredProjects { get; init; } = [];

    /// <summary>The test projects the affected selection leaves out (ADR 0162); empty for a full or build-only plan.</summary>
    public IReadOnlyList<string> SkippedTestProjects { get; init; } = [];

    /// <summary>
    /// Test projects whose end-to-end classes run too, because a changed file of the project carries the E2E trait (ADR 0165).
    /// The other picked projects run with the filter that leaves those classes out.
    /// </summary>
    public IReadOnlyList<string> UnfilteredTestProjects { get; init; } = [];

    /// <summary>Changed projects the configured build command does not build: the checks build each of them too (ADR 0108).</summary>
    public IReadOnlyList<string> ExtraBuilds { get; init; } = [];

    /// <summary>
    /// With gate.scope "ci" (ADR 0236): test project to the <c>dotnet test --filter</c> expression of the test classes that cover the
    /// change. Empty for every other plan. A project not listed here runs unfiltered.
    /// </summary>
    public IReadOnlyDictionary<string, string> TestFilters { get; init; } = new Dictionary<string, string>();

    /// <summary>The honest note for the run log when some changed project has no test, or null.</summary>
    public string? NoTestNote => UncoveredProjects.Count == 0 ? null : $"no test covers {string.Join(", ", UncoveredProjects)}";

    /// <summary>Only docs changed: the build runs, no test does (ADR 0071).</summary>
    public static TestPlan DocsOnly { get; } = new(true, [], "gate scope: affected (tests skipped: only documentation changed, the build still runs)", BuildOnly: true);

    public static TestPlan Full { get; } = new(false, [], "gate scope: full (all tests of the solution)");

    public static TestPlan FullByFallback(string reason) => new(false, [], $"gate scope: full by fallback ({reason})");
}

/// <summary>One C# source of a test project: its path relative to the checkout root ('/') and its text (ADR 0236).</summary>
public sealed record TestSource(string Path, string Content);

/// <summary>The project files of a checkout and what they reference. Paths use '/' and are relative to the root.</summary>
public sealed class ProjectGraph
{
    public ProjectGraph(IReadOnlyDictionary<string, IReadOnlyList<string>> references, IReadOnlySet<string> testProjects)
    {
        References = references;
        TestProjects = testProjects;
    }

    /// <summary>Project path to the project paths it references directly.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> References { get; }

    public IReadOnlySet<string> TestProjects { get; }

    /// <summary>Reads every <c>*.csproj</c> under <paramref name="root"/> (bin and obj folders skipped).</summary>
    public static ProjectGraph Load(string root)
    {
        var full = Path.GetFullPath(root);
        var references = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var tests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(full, "*.csproj", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(full, file).Replace('\\', '/');
            if (relative.Split('/').Any(p => p is "bin" or "obj" or "node_modules" or ".git"))
            {
                continue;
            }

            var refs = new List<string>();
            try
            {
                var doc = XDocument.Load(file);
                foreach (var element in doc.Descendants())
                {
                    var name = element.Name.LocalName;
                    if (name == "ProjectReference" && element.Attribute("Include")?.Value is { } include)
                    {
                        var target = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, include.Replace('\\', '/')));
                        refs.Add(Path.GetRelativePath(full, target).Replace('\\', '/'));
                    }
                    else if (name == "IsTestProject" && string.Equals(element.Value.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                    {
                        tests.Add(relative);
                    }
                    else if (name == "PackageReference" && string.Equals(element.Attribute("Include")?.Value, "Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase))
                    {
                        tests.Add(relative);
                    }
                }
            }
            catch (Exception ex) when (ex is System.Xml.XmlException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                // An unreadable project file is found again by the selector as an unknown change.
            }

            references[relative] = refs;
        }

        return new ProjectGraph(references, tests);
    }
}

/// <summary>
/// Picks the test projects the gate runs for a task. Anything it cannot map to a project falls back to the
/// full suite, and so does every case where the selection would be empty.
/// </summary>
public static partial class GateScopeSelector
{
    private static readonly string[] SharedFileNames =
    [
        "global.json", "nuget.config", "nuget.config", "packages.lock.json", "NuGet.Config",
    ];

    /// <param name="scope">The value of <c>gate.scope</c>.</param>
    /// <param name="changes">The changed files.</param>
    /// <param name="graph">The project files of the checkout.</param>
    /// <param name="carriesSlowTrait">Whether a changed test source (path relative to the root) carries the E2E trait; null means none does.</param>
    /// <param name="testSources">With scope "ci": the C# sources of one test project (path relative to the root), to find the test classes that cover the change; null runs the affected test projects unfiltered.</param>
    /// <param name="scriptSources">With scope "ci": the .js, .mjs and .css sources of one project, null when they cannot be read (ADR 0267).
    /// Without it a changed script or style leaves the test projects unfiltered, like any other file that is not C#.</param>
    public static TestPlan Select(string? scope, IReadOnlyList<FileChange> changes, ProjectGraph graph, Func<string, bool>? carriesSlowTrait = null,
        Func<string, IReadOnlyList<TestSource>>? testSources = null, Func<string, IReadOnlyList<TestSource>?>? scriptSources = null)
    {
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(graph);
        var ci = string.Equals(scope, GateScopes.Ci, StringComparison.Ordinal);
        if (!ci && !string.Equals(scope, GateScopes.Affected, StringComparison.Ordinal))
        {
            return TestPlan.Full;
        }

        if (changes.Count == 0)
        {
            return TestPlan.FullByFallback("no changed files");
        }

        if (changes.All(c => IsDoc(c.Path) && (c.OldPath is null || IsDoc(c.OldPath))))
        {
            return ci
                ? TestPlan.DocsOnly with { Description = "gate scope: ci (tests skipped: only documentation changed, the build still runs; CI runs the full suite)" }
                : TestPlan.DocsOnly;
        }

        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unfiltered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var change in changes)
        {
            foreach (var path in new[] { change.Path, change.OldPath })
            {
                if (path is null)
                {
                    continue;
                }

                var normalized = path.Replace('\\', '/');
                if (IsDoc(normalized))
                {
                    continue;
                }

                if (IsShared(normalized))
                {
                    return TestPlan.FullByFallback($"{normalized} is a shared file that can affect every project");
                }

                var project = OwningProject(normalized, graph);
                if (project is null)
                {
                    return TestPlan.FullByFallback($"{normalized} belongs to no project");
                }

                if (change.Kind is FileChangeKind.Deleted or FileChangeKind.Renamed
                    && normalized.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    return TestPlan.FullByFallback($"project file {normalized} was deleted or renamed");
                }

                changed.Add(project);
                if (graph.TestProjects.Contains(project) && normalized.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    && carriesSlowTrait?.Invoke(normalized) == true)
                {
                    unfiltered.Add(project);
                }
            }
        }

        var changedProjects = changed.Where(p => !graph.TestProjects.Contains(p)).OrderBy(p => p, StringComparer.Ordinal).ToList();

        // Dependents, transitively: a project is affected when it references an affected project.
        var affected = Dependents(changed, graph);
        var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in changedProjects)
        {
            named.UnionWith(ConventionTests(project, graph));
        }

        var picked = new HashSet<string>(affected, StringComparer.OrdinalIgnoreCase);
        picked.UnionWith(named);
        var tests = graph.TestProjects.Where(picked.Contains).OrderBy(p => p, StringComparer.Ordinal).ToList();
        var uncovered = changedProjects.Where(p =>
            !Dependents([p], graph).Any(graph.TestProjects.Contains) && ConventionTests(p, graph).Count == 0).ToList();

        if (graph.TestProjects.Count == 0)
        {
            return TestPlan.FullByFallback("the solution has no test project") with { ChangedProjects = changedProjects, UncoveredProjects = changedProjects };
        }

        if (tests.Count == 0)
        {
            return TestPlan.FullByFallback("no test project references the changed projects") with { ChangedProjects = changedProjects, UncoveredProjects = uncovered };
        }

        var skipped = graph.TestProjects.Where(t => !picked.Contains(t)).OrderBy(t => t, StringComparer.Ordinal).ToList();
        var plan = new TestPlan(true, tests,
            $"gate scope: {(ci ? "ci" : "affected")} ({tests.Count} of {graph.TestProjects.Count} test projects: {string.Join(", ", tests)})"
            + SkippedText(skipped, changedProjects) + SlowText(unfiltered, tests))
        {
            UnfilteredTestProjects = [.. tests.Where(unfiltered.Contains)],
            ChangedProjects = changedProjects,
            UncoveredProjects = uncovered,
            SkippedTestProjects = skipped,
        };
        return ci ? NarrowToClasses(plan, changes, graph, testSources, scriptSources) : plan;
    }

    /// <summary>
    /// ADR 0236: inside the affected test projects, only the test classes that cover a changed class run, and the test classes the
    /// change added or changed. A test class covers a changed type <c>Foo</c> when it is named <c>FooTests</c> or <c>FooTest</c>, or its
    /// file names <c>Foo</c>. A changed script, style or page of a site, and a script of a test project, are mapped by
    /// <see cref="CoveringClasses"/> (ADR 0267). Another change that cannot be mapped to a class (not a C# file, a test helper) leaves
    /// its test projects unfiltered.
    /// A test project with no covering class is not run; with none left the plan is build only.
    /// </summary>
    private static TestPlan NarrowToClasses(TestPlan plan, IReadOnlyList<FileChange> changes, ProjectGraph graph, Func<string, IReadOnlyList<TestSource>>? testSources,
        Func<string, IReadOnlyList<TestSource>?>? scriptSources)
    {
        if (testSources is null)
        {
            return plan with { Description = plan.Description + "; the test sources could not be read, so the test projects run without a class filter" };
        }

        var types = new SortedSet<string>(StringComparer.Ordinal);
        var changedTestFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unmapped = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // test project to why it has no filter
        var webTargets = new List<WebTarget>();
        foreach (var change in changes)
        {
            foreach (var path in new[] { change.Path, change.OldPath })
            {
                var normalized = path?.Replace('\\', '/');
                if (normalized is null || IsDoc(normalized) || OwningProject(normalized, graph) is not { } project)
                {
                    continue;
                }

                var isCs = normalized.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);
                if (!isCs && scriptSources is not null && WebTargetOf(normalized, project, plan, graph, scriptSources) is { } target)
                {
                    webTargets.Add(target);
                }
                else if (!graph.TestProjects.Contains(project))
                {
                    if (isCs)
                    {
                        types.Add(Path.GetFileNameWithoutExtension(normalized));
                    }
                    else
                    {
                        foreach (var test in plan.TestProjects)
                        {
                            unmapped.TryAdd(test, $"{normalized} is not a C# source");
                        }
                    }
                }
                else if (isCs && change.Kind != FileChangeKind.Deleted)
                {
                    changedTestFiles.Add(normalized);
                }
                else
                {
                    unmapped.TryAdd(project, $"{normalized} was changed in the test project");
                }
            }
        }

        var filters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var kept = new List<string>();
        var dropped = new List<string>();
        var reasons = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in plan.TestProjects)
        {
            var sources = testSources(project);
            var classes = new SortedSet<string>(StringComparer.Ordinal);
            var why = unmapped.GetValueOrDefault(project) ?? (sources.Count == 0 ? "its test sources could not be read" : null);
            foreach (var source in sources)
            {
                var declared = ChangedTests.ClassesIn(source.Content);
                var changedHere = changedTestFiles.Contains(source.Path);
                if (changedHere && declared.Count == 0)
                {
                    why ??= $"{source.Path} is a changed test helper"; // it can affect any class
                }

                var mentions = types.Any(t => Mentions(source.Content, t));
                foreach (var (name, qualified) in declared)
                {
                    if (changedHere || mentions || types.Any(t => name.Equals(t + "Tests", StringComparison.OrdinalIgnoreCase) || name.Equals(t + "Test", StringComparison.OrdinalIgnoreCase)))
                    {
                        classes.Add(qualified);
                    }
                }
            }

            var seen = webTargets.Where(t => t.Searched.Contains(project)).ToList();
            if (why is null && seen.Count > 0)
            {
                var webTypes = sources.SelectMany(ReadWebTypes).ToList();
                foreach (var target in seen)
                {
                    var (covering, named) = CoveringClasses(target, webTypes);
                    classes.UnionWith(covering);
                    if (!named && target.Owners.Contains(project))
                    {
                        why ??= $"no test class names {target.Path}";
                    }
                }
            }

            var filter = string.Join('|', classes.Select(c => "FullyQualifiedName~" + c + "."));
            if (why is null && seen.Count > 0 && filter.Length > MaxWebFilterLength)
            {
                why = $"the filter of its {classes.Count} covering test classes is too long for a command line";
            }

            if (why is not null)
            {
                reasons[project] = why;
                kept.Add(project);
            }
            else if (classes.Count == 0)
            {
                dropped.Add(project);
            }
            else
            {
                kept.Add(project);
                filters[project] = filter;
            }
        }

        if (kept.Count == 0)
        {
            return new TestPlan(true, [], $"gate scope: ci (tests skipped: no test class covers {string.Join(", ", types.DefaultIfEmpty("the change"))}; the build still runs and CI runs the full suite)", BuildOnly: true)
            {
                ChangedProjects = plan.ChangedProjects,
                UncoveredProjects = plan.ChangedProjects,
                SkippedTestProjects = plan.SkippedTestProjects,
            };
        }

        var described = string.Join("; ", kept.Select(p => filters.TryGetValue(p, out var f) ? $"{p}: {f}" : $"{p}: all tests ({reasons[p]})"));
        var skipped = plan.SkippedTestProjects.Concat(dropped).OrderBy(p => p, StringComparer.Ordinal).ToList();
        return plan with
        {
            TestProjects = kept,
            TestFilters = filters,
            SkippedTestProjects = skipped,
            UnfilteredTestProjects = [.. plan.UnfilteredTestProjects.Where(kept.Contains)],
            Description = $"gate scope: ci ({kept.Count} of {graph.TestProjects.Count} test projects, test filter: {described})"
                + SkippedText(skipped, plan.ChangedProjects) + SlowText(new HashSet<string>(plan.UnfilteredTestProjects, StringComparer.OrdinalIgnoreCase), kept),
        };
    }

    private static bool Mentions(string content, string type)
    {
        try
        {
            return System.Text.RegularExpressions.Regex.IsMatch(content, @"\b" + System.Text.RegularExpressions.Regex.Escape(type) + @"\b",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
        {
            return true;
        }
    }

    /// <summary>
    /// The sentence the gate log adds for the test projects that do not run: which they are and why (ADR 0162). Empty when none is
    /// skipped. The reason is the same for all of them: none references a changed project, directly or through another project.
    /// </summary>
    private static string SkippedText(IReadOnlyList<string> skipped, IReadOnlyList<string> changedProjects)
    {
        if (skipped.Count == 0)
        {
            return string.Empty;
        }

        var changed = changedProjects.Count == 0 ? "the change" : string.Join(", ", changedProjects.Select(p => Path.GetFileNameWithoutExtension(p)));
        return $"; skipped {skipped.Count}: {string.Join(", ", skipped)}: no project reference leads from them to {changed}";
    }

    /// <summary>The sentence for the gate log: a changed end-to-end test class makes its project run unfiltered (ADR 0165).</summary>
    private static string SlowText(HashSet<string> unfiltered, IReadOnlyList<string> tests)
    {
        var names = tests.Where(unfiltered.Contains).ToList();
        return names.Count == 0
            ? string.Empty
            : $"; end-to-end classes run too in {string.Join(", ", names)}: a changed file there carries the E2E trait";
    }

    private static HashSet<string> Dependents(IEnumerable<string> seed, ProjectGraph graph)
    {
        var affected = new HashSet<string>(seed, StringComparer.OrdinalIgnoreCase);
        var grew = true;
        while (grew)
        {
            grew = false;
            foreach (var (project, refs) in graph.References)
            {
                if (!affected.Contains(project) && refs.Any(r => affected.Contains(r)))
                {
                    affected.Add(project);
                    grew = true;
                }
            }
        }

        return affected;
    }

    private static readonly string[] TestSuffixes = [".Tests", ".Test", ".UnitTests", ".IntegrationTests"];

    /// <summary>Test projects named after the project: <c>Foo</c> to <c>Foo.Tests</c>, also without a project reference (ADR 0108).</summary>
    private static List<string> ConventionTests(string project, ProjectGraph graph)
    {
        var name = Path.GetFileNameWithoutExtension(project);
        return [.. graph.TestProjects.Where(t =>
        {
            var testName = Path.GetFileNameWithoutExtension(t);
            return TestSuffixes.Any(s => string.Equals(testName, name + s, StringComparison.OrdinalIgnoreCase));
        })];
    }

    /// <summary>A file under <c>docs/</c> or a Markdown file: it can change no test result.</summary>
    internal static bool IsDoc(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.StartsWith("docs/", StringComparison.OrdinalIgnoreCase)
            || normalized.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsShared(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        return name.EndsWith(".props", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".targets", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".rsp", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Directory.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(".editorconfig", StringComparison.OrdinalIgnoreCase)
            || SharedFileNames.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>The project whose folder is the nearest ancestor of the file, or null when none is.</summary>
    private static string? OwningProject(string path, ProjectGraph graph)
    {
        if (graph.References.ContainsKey(path))
        {
            return path;
        }

        var folder = path;
        while (true)
        {
            var slash = folder.LastIndexOf('/');
            if (slash < 0)
            {
                return null;
            }

            folder = folder[..slash];
            var prefix = folder + "/";
            var match = graph.References.Keys.Where(p => p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && p.IndexOf('/', prefix.Length) < 0).OrderBy(p => p, StringComparer.Ordinal).FirstOrDefault();
            if (match is not null)
            {
                return match;
            }
        }
    }
}
