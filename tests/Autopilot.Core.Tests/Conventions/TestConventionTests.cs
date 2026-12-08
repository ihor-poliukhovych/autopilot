namespace Autopilot.Core.Tests.Conventions;

/// <summary>The time and skip rules of docs/TESTING.md, checked on the source of every test project.</summary>
public sealed class TestConventionTests
{
    [Fact]
    public void Test_sources_have_no_unmarked_pauses_time_asserts_or_skips_without_an_issue()
    {
        var root = RepositoryRoot();
        var files = Directory.EnumerateFiles(Path.Combine(root, "tests"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(root, f).Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj"))
            .Order(StringComparer.Ordinal)
            .ToList();
        Assert.NotEmpty(files);

        var findings = files
            .SelectMany(file => TestSourceScanner.Scan(File.ReadAllText(file))
                .Select(f => $"{Path.GetRelativePath(root, file).Replace('\\', '/')}:{f.Line}: {f.Problem}"))
            .ToList();

        Assert.True(findings.Count == 0, "See docs/TESTING.md.\n" + string.Join('\n', findings));
    }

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
