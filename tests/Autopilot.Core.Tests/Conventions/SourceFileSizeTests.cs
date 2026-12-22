namespace Autopilot.Core.Tests.Conventions;

/// <summary>
/// A source file under src/ stays within <see cref="Limit"/> lines, so it can be reviewed and does not draw merge
/// conflicts between parallel tasks. The files in <see cref="Exceptions"/> are over the limit today; remove each
/// from the list in the pull request that splits it.
/// </summary>
[Trait("Category", "Convention")]
public sealed class SourceFileSizeTests
{
    private const int Limit = 1500;

    private static readonly string[] Exceptions =
    [];

    [Fact]
    public void No_source_file_is_over_the_line_limit_except_the_listed_ones()
    {
        var root = RepositoryRoot();
        var over = SourceFiles(root)
            .Select(f => (Path: Path.GetRelativePath(root, f).Replace('\\', '/'), Lines: File.ReadLines(f).Count()))
            .Where(f => f.Lines > Limit && !Exceptions.Contains(f.Path, StringComparer.Ordinal))
            .Select(f => $"{f.Path}: {f.Lines} lines")
            .ToList();

        Assert.True(over.Count == 0,
            $"These files are over {Limit} lines; split them into partial classes or types along their seams:\n" + string.Join('\n', over));
    }

    [Fact]
    public void Every_listed_exception_still_exists_and_is_still_over_the_limit()
    {
        var root = RepositoryRoot();
        var stale = Exceptions
            .Where(e => !File.Exists(Path.Combine(root, e)) || File.ReadLines(Path.Combine(root, e)).Count() <= Limit)
            .ToList();

        Assert.True(stale.Count == 0, "Remove these from the exception list, they are within the limit now:\n" + string.Join('\n', stale));
    }

    [Fact]
    public void The_pipeline_steps_file_stays_at_least_200_lines_under_the_limit()
    {
        var lines = File.ReadLines(Path.Combine(RepositoryRoot(), "src", "Autopilot.Core", "Pipeline", "AutopilotPipeline.Steps.cs")).Count();

        Assert.True(lines <= Limit - 200, $"AutopilotPipeline.Steps.cs has {lines} lines; keep it at most {Limit - 200}, split new code into another partial file.");
    }

    private static IEnumerable<string> SourceFiles(string root) =>
        Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(root, f).Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj"));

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
