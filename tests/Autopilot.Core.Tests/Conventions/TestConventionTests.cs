using System.Text.RegularExpressions;

namespace Autopilot.Core.Tests.Conventions;

/// <summary>The time and skip rules of docs/TESTING.md, checked on the source of every test project.</summary>
[Trait("Category", "Convention")]
public sealed partial class TestConventionTests
{
    [Fact]
    public void Every_test_class_of_the_convention_docs_and_prompt_budget_namespaces_carries_the_convention_trait()
    {
        var prefixes = new[] { "Autopilot.Core.Tests.Conventions", "Autopilot.Core.Tests.Docs", "Autopilot.Core.Tests.PromptBudgets" };
        var missing = typeof(TestConventionTests).Assembly.GetTypes()
            .Where(t => prefixes.Any(p => t.Namespace == p || (t.Namespace?.StartsWith(p + ".", StringComparison.Ordinal) ?? false)))
            .Where(t => t.GetMethods().Any(m => m.GetCustomAttributes(typeof(FactAttribute), true).Length > 0))
            .Where(t => !HasConventionTrait(t))
            .Select(t => t.FullName)
            .ToList();

        Assert.True(missing.Count == 0, "Add [Trait(\"Category\", \"Convention\")] (the gate's fast conventions stage, ADR 0259) to: " + string.Join(", ", missing));
    }

    private static bool HasConventionTrait(Type type) =>
        type.CustomAttributes.Any(a => a.AttributeType == typeof(TraitAttribute)
            && a.ConstructorArguments.Count == 2
            && a.ConstructorArguments[0].Value as string == "Category"
            && a.ConstructorArguments[1].Value as string == "Convention");

    [Fact]
    public void Test_sources_have_no_unmarked_pauses_time_asserts_or_skips_without_an_issue()
    {
        var root = RepositoryRoot();
        var files = TestFiles(root);
        Assert.NotEmpty(files);

        var findings = files
            .SelectMany(file => TestSourceScanner.Scan(File.ReadAllText(file))
                .Select(f => $"{Path.GetRelativePath(root, file).Replace('\\', '/')}:{f.Line}: {f.Problem}"))
            .ToList();

        Assert.True(findings.Count == 0, "See docs/TESTING.md.\n" + string.Join('\n', findings));
    }

    /// <summary>Node writes UTF-8. Windows reads it in the code page of the console without this setting, and every other letter comes out broken.</summary>
    [Fact]
    public void Every_test_that_reads_the_output_of_node_reads_it_as_utf8()
    {
        var root = RepositoryRoot();
        var findings = TestFiles(root)
            .SelectMany(file => NodeStart().Matches(File.ReadAllText(file))
                .Where(m => !m.Value.Contains("StandardOutputEncoding", StringComparison.Ordinal))
                .Select(_ => Path.GetRelativePath(root, file).Replace('\\', '/')))
            .ToList();

        Assert.True(findings.Count == 0, "Set StandardOutputEncoding to UTF-8 where these files start node:\n" + string.Join('\n', findings));
    }

    [GeneratedRegex("""(?:ProcessStartInfo|ProcessStartInfo \w+ = new)\("node"[^;]*;""")]
    private static partial Regex NodeStart();

    private static List<string> TestFiles(string root) =>
        [.. Directory.EnumerateFiles(Path.Combine(root, "tests"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(root, f).Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj"))
            .Order(StringComparer.Ordinal)];

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (folder.EnumerateFiles("*.sln").Any() || folder.EnumerateFiles("*.slnx").Any())
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("No solution file above " + AppContext.BaseDirectory);
    }
}
