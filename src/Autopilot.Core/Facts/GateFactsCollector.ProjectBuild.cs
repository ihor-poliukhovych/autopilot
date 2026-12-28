using System.Text;
using System.Text.RegularExpressions;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Facts;

// The base and the new tests on the base build only the test projects they run (ADR 0294, issue 995).
public sealed partial class GateFactsCollector
{
    /// <summary>
    /// True for one plain <c>dotnet build</c> of a solution (or of the folder's solution): no chained or piped part and no project
    /// file as the target. Only then can the base build be limited to some test projects without changing what the command means.
    /// </summary>
    public static bool IsPlainSolutionBuild(string? buildCommand)
    {
        if (string.IsNullOrWhiteSpace(buildCommand))
        {
            return false;
        }

        var command = buildCommand.Trim();
        if (command.IndexOfAny([';', '|', '&', '<', '>', '`', '\n', '\r']) >= 0 || command.Contains("$(", StringComparison.Ordinal))
        {
            return false;
        }

        var tokens = Regex.Matches(command, "\"[^\"]*\"|\\S+", RegexOptions.None, TimeSpan.FromSeconds(1)).Select(m => m.Value.Trim('"')).ToList();
        if (tokens.Count < 2
            || !string.Equals(tokens[0], "dotnet", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(tokens[1], "build", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var targets = tokens.Skip(2).Where(t => !t.StartsWith('-') && (t.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
            || t.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) || t.EndsWith(".slnf", StringComparison.OrdinalIgnoreCase)
            || t.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))).ToList();
        return targets.Count <= 1 && targets.All(t => !t.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Whether the base runs may build single test projects: the build is a plain solution build and the tests are plain <c>dotnet test</c>.</summary>
    private bool ProjectOnlyBaseBuilds => IsPlainSolutionBuild(config.Commands.Build) && IsDotnetTest(config.Commands.Test) && UsesHarnessTrx();

    /// <summary>
    /// The test projects of an affected plan that exist in the checkout at <paramref name="path"/>, or null when the whole configured
    /// build runs instead (not a plan with test projects, a build or test command of another kind, or no listed project exists).
    /// </summary>
    private IReadOnlyList<string>? BaseBuildProjects(string path, TestPlan? plan)
    {
        if (plan is not { IsAffected: true, BuildOnly: false } || plan.TestProjects.Count == 0 || !ProjectOnlyBaseBuilds)
        {
            return null;
        }

        var existing = plan.TestProjects.Where(p => File.Exists(Path.Combine(path, p))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return existing.Count == 0 ? null : existing;
    }

    /// <summary>
    /// Builds the projects one after the other (never at the same time: they share the <c>obj</c> folders of what they reference).
    /// Stops at the first failure and returns it; returns the last build when all succeed.
    /// </summary>
    private async Task<Autopilot.Core.Process.ProcessResult> BuildProjectsAsync(string label, IReadOnlyList<string> projects, string path, StringBuilder log, CancellationToken ct)
    {
        Autopilot.Core.Process.ProcessResult? last = null;
        foreach (var project in projects)
        {
            var command = BuildCoverage.BuildCommandFor(config.Commands.Build, project);
            log.AppendLine($"== {label}: {command}");
            last = await Tracked(label, "build", command, () => Shell(command, path, ct), Outcome).ConfigureAwait(false);
            AppendLog(log, last);
            if (!last.Succeeded)
            {
                break;
            }
        }

        return last!;
    }

    /// <summary>
    /// The new test files grouped by the project of the base checkout they belong to, in file order. Null when one file has no single
    /// project there (a new project, no project file): the whole configured build runs then, as before.
    /// </summary>
    private static List<(string Project, List<ChangedTestFile> Files)>? GroupByProject(string root, IReadOnlyList<ChangedTestFile> files)
    {
        var groups = new List<(string Project, List<ChangedTestFile> Files)>();
        foreach (var file in files)
        {
            if (ProjectOfFile(root, file.Path) is not { } project)
            {
                return null;
            }

            var group = groups.FindIndex(g => string.Equals(g.Project, project, StringComparison.OrdinalIgnoreCase));
            if (group < 0)
            {
                groups.Add((project, [file]));
            }
            else
            {
                groups[group].Files.Add(file);
            }
        }

        return groups.Count == 0 ? null : groups;
    }

    /// <summary>
    /// Builds each test project of the new tests by itself, one after the other, then runs the classes of the projects that built.
    /// A project that does not build marks only its own classes DoesNotBuildOnBase; the others are run and judged (issue 995).
    /// Null when the run was not possible (a timeout, a run without a usable result), as for the solution build.
    /// </summary>
    private async Task<IReadOnlyList<BaseTestResult>?> RunNewTestsPerProjectAsync(List<(string Project, List<ChangedTestFile> Files)> groups,
        IReadOnlyList<(string File, string Class)> classes, string path, string results, StringBuilder log, CancellationToken ct)
    {
        DeleteFolder(results);
        Directory.CreateDirectory(results);
        var outcomes = new Dictionary<(string File, string Class), BaseTestOutcome>();
        log.AppendLine($"== gate-basetests: only the test projects of the new tests are built, one after the other, not the solution: {string.Join(", ", groups.Select(g => g.Project))}");
        var index = 0;
        foreach (var (project, files) in groups)
        {
            var build = await BuildProjectsAsync("gate-basetests", [project], path, log, ct).ConfigureAwait(false);
            if (build.TimedOut)
            {
                log.AppendLine("== gate-basetests: the build timed out on the base, so the run was not possible");
                return null;
            }

            if (!build.Succeeded)
            {
                foreach (var c in files.SelectMany(f => f.ClassNames.Select(n => (File: f.Path, Class: n))))
                {
                    outcomes[c] = BaseTestOutcome.DoesNotBuildOnBase;
                }

                continue;
            }

            var folder = Path.Combine(results, $"p{index++}");
            var started = Clock.GetUtcNow().UtcDateTime.AddSeconds(-2);
            var qualified = files.SelectMany(f => f.QualifiedClassNames).Distinct(StringComparer.Ordinal).ToList();
            var (passed, ran) = await RunClassesOnBaseAsync(qualified, path, folder, log, ct, project).ConfigureAwait(false);
            if (passed is not { } succeeded)
            {
                return null;
            }

            var counts = ReadCounts(ran, started, log);
            var failed = TrxTestCounts.FailedTests(ran, started);
            if (failed.Count == 0 && (!counts.Found || !succeeded))
            {
                log.AppendLine("== gate-basetests: the base run gave no usable result, so the run was not possible");
                return null;
            }

            foreach (var c in files.SelectMany(f => f.ClassNames.Select(n => (File: f.Path, Class: n))))
            {
                outcomes[c] = failed.Any(n => n.StartsWith(c.Class + ".", StringComparison.Ordinal) || n.Contains("." + c.Class + ".", StringComparison.Ordinal))
                    ? BaseTestOutcome.FailsOnBase
                    : BaseTestOutcome.PassesOnBase;
            }
        }

        return [.. classes.Select(c => new BaseTestResult(c.Class, c.File, outcomes[c]))];
    }

    /// <summary>The project file (relative, with '/') that holds <paramref name="file"/>: the nearest folder up with exactly one <c>.csproj</c>. Null when there is none.</summary>
    private static string? ProjectOfFile(string root, string file)
    {
        var folder = Path.GetDirectoryName(file.Replace('\\', '/'))?.Replace('\\', '/');
        while (folder is not null)
        {
            var full = Path.Combine(root, folder);
            if (Directory.Exists(full))
            {
                var projects = Directory.GetFiles(full, "*.csproj");
                if (projects.Length > 0)
                {
                    return projects.Length == 1 ? (folder.Length == 0 ? string.Empty : folder + "/") + Path.GetFileName(projects[0]) : null;
                }
            }

            if (folder.Length == 0)
            {
                break;
            }

            folder = Path.GetDirectoryName(folder)?.Replace('\\', '/');
        }

        return null;
    }
}
