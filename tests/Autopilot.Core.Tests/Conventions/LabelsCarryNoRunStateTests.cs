using System.Text.RegularExpressions;

namespace Autopilot.Core.Tests.Conventions;

/// <summary>
/// #603, ADR 0202: a task label never says where a run is. In the code that decides run state (the pool, the run model and
/// the run-state code of the web pages) a line that reads labels may name only the labels that choose the kind of work or are
/// a person's input: <c>depends-on:*</c>, research, consolidation, <c>on-hold</c>, <c>blocked</c>, <c>from-pool</c> (a mark the pool writes on the subtasks it makes, never read), <c>release:*</c> and
/// <c>verified:dev|prod</c> (the Verify step after the merge). Reading the person-task label goes through <c>PersonTasks.HasLabel</c>.
/// </summary>
[Trait("Category", "Convention")]
public sealed partial class LabelsCarryNoRunStateTests
{
    private static readonly string[] AllowedPrefixes = ["depends-on", "release:", "verified:"];
    private static readonly string[] AllowedNames = ["research", "consolidation", "on-hold", "blocked", "from-pool", "pool master"];

    [GeneratedRegex(@"\b\w*[Ll]abels\b|\bTags\b|HasLabel\(")]
    private static partial Regex LabelRead();

    [GeneratedRegex("\"([^\"\\\\]*)\"")]
    private static partial Regex Literal();

    /// <summary>The lines of <paramref name="source"/> that read labels and name a label that is not allowed, as "line: text".</summary>
    internal static IReadOnlyList<string> Offenders(string source)
    {
        var found = new List<string>();
        var lines = source.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.StartsWith("//", StringComparison.Ordinal) || !LabelRead().IsMatch(line))
            {
                continue;
            }

            foreach (Match literal in Literal().Matches(line))
            {
                var name = literal.Groups[1].Value.Trim().ToLowerInvariant();
                if (name.Length > 0 && name != "labels" && !AllowedNames.Contains(name) && !AllowedPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal)))
                {
                    found.Add($"{i + 1}: {line}");
                    break;
                }
            }
        }

        return found;
    }

    [Fact]
    public void No_run_state_code_reads_a_label_that_says_where_a_run_is()
    {
        var root = RepositoryRoot();
        var files = Directory.EnumerateFiles(Path.Combine(root, "src", "Autopilot.Core", "Pool"), "*.cs", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "src", "Autopilot.Core", "Runs"), "*.cs", SearchOption.AllDirectories))
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "src", "Autopilot.Web"), "*.cs")
                .Where(f => Path.GetFileName(f).StartsWith("PipelineSteps", StringComparison.Ordinal)
                    || Path.GetFileName(f).StartsWith("PipelineLiveSteps", StringComparison.Ordinal)
                    || Path.GetFileName(f).StartsWith("PoolOperations", StringComparison.Ordinal)))
            .Where(f => !Path.GetRelativePath(root, f).Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj"))
            .ToList();
        Assert.NotEmpty(files);

        var offenders = files.SelectMany(f => Offenders(File.ReadAllText(f)).Select(o => Path.GetRelativePath(root, f).Replace('\\', '/') + ":" + o)).ToList();

        Assert.True(offenders.Count == 0,
            "These lines read a label to decide run state; read the run model (PipelineRunStore, TaskRunContext) or TriageStore instead:\n" + string.Join('\n', offenders));
    }

    [Theory]
    [InlineData("if (labels.Contains(\"needs-human\")) { }", true)]
    [InlineData("var x = task.Labels.Any(l => l == \"in-progress\");", true)]
    [InlineData("var x = PersonTasks.HasLabel(task.Labels) || labels.Contains(\"blocked\");", false)]
    [InlineData("var x = labels.Any(l => l.StartsWith(\"verified:\", StringComparison.Ordinal));", false)]
    [InlineData("// labels.Contains(\"needs-human\")", false)]
    [InlineData("var x = name == \"needs-human\";", false)]
    public void The_scanner_flags_a_run_state_label_read(string line, bool flagged) =>
        Assert.Equal(flagged, Offenders(line).Count > 0);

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
