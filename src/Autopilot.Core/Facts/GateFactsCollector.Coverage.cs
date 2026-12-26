using System.Text;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Facts;

/// <summary>Serving a plan from the base cache entry of its tree (ADR 0281).</summary>
public sealed partial class GateFactsCollector
{
    private const int EntryVersion = 5;

    /// <summary>The parts a plan needs and the results the stored runs give for those they cover.</summary>
    private sealed record Served(IReadOnlyList<CachedRun> Parts, IReadOnlyList<StoredRun> Found, CheckoutRun? Hit);

    /// <summary>The entry of a file when it is of this tree, build command, test command, tool version and format; null otherwise.</summary>
    private BaseCacheEntry? ReadValid(string file, string tree) =>
        ReadCache(file) is { Version: EntryVersion, Runs: not null } cached
            && cached.Tree == tree && cached.Build == config.Commands.Build.Trim() && cached.Test == TestKey && cached.ToolVersion == ToolVersion
            ? cached
            : null;

    private Served Serve(string file, string tree, TestPlan? plan) => ServeRuns(ReadValid(file, tree)?.Runs ?? [], plan);

    /// <summary>The result of a plan from <paramref name="runs"/>; there is one only when every part of the plan is covered.</summary>
    private Served ServeRuns(IReadOnlyList<StoredRun> runs, TestPlan? plan)
    {
        var parts = BaseCoverage.PartsOf(config.Commands.Test, plan);
        var found = parts.Select(part => runs.FirstOrDefault(r => r.Part == part)
                ?? runs.Select(r => BaseCoverage.Cover(r, part)).FirstOrDefault(r => r is not null))
            .OfType<StoredRun>()
            .ToList();
        if (parts.Count == 0 || found.Count < parts.Count)
        {
            return new Served(parts, found, null);
        }

        var failed = found.Sum(r => r.Failed);
        var counts = new TrxCounts(found.Sum(r => r.TrxFiles), found.Sum(r => r.Total), found.Sum(r => r.Skipped), failed)
        {
            Names = Union(found.Select(r => r.TestNames)),
            FailedNames = Union(found.Select(r => r.FailedNames)),
        };
        var hit = new CheckoutRun(true, found.All(r => r.TestsSucceeded), counts, null, null, config.Commands.Test,
            FromCache: true, FlakyTests: [.. found.SelectMany(r => r.FlakyTests ?? []).Distinct(StringComparer.Ordinal)]);
        return new Served(parts, found, hit);
    }

    /// <summary>The names of all lists, sorted, each once; null when one of them is unknown.</summary>
    private static List<string>? Union(IEnumerable<IReadOnlyList<string>?> lists)
    {
        var all = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var list in lists)
        {
            if (list is null)
            {
                return null;
            }

            all.UnionWith(list);
        }

        return [.. all];
    }

    /// <summary>When the oldest of the used results was made.</summary>
    private static DateTimeOffset Made(IReadOnlyList<StoredRun> runs) => runs.Min(r => r.CreatedAt);

    private static void LogReuse(StringBuilder log, string label, string commit, string file, Served served)
    {
        var counts = served.Hit!.Counts;
        var what = served.Parts is [{ Project: BaseCoverage.WholeCommand }]
            ? "the whole test run"
            : $"{served.Parts.Count} of {served.Parts.Count} projects";
        log.AppendLine($"== {label} ({Short(commit)}): {what} from the cache (made {Made(served.Found):u}); reused the cached result in {file}; build and tests were not run again");
        log.AppendLine($"-> cached: build ok, tests {(served.Hit.TestsSucceeded ? "passed" : "failed")}, {counts.Total} tests, {counts.Skipped} skipped, {counts.Failed} failed");
    }

    /// <summary>The affected plan with only the projects no stored run covers; null when the whole plan has to run.</summary>
    private static TestPlan? PlanForUncovered(TestPlan? plan, Served served) =>
        plan is { IsAffected: true, BuildOnly: false } && served.Found.Count > 0
            ? plan with { TestProjects = [.. plan.TestProjects.Zip(served.Parts).Where(p => !served.Found.Any(f => f.Part == p.Second)).Select(p => p.First)] }
            : null;

    /// <summary>
    /// The result of one part for the entry, or null when the run did not finish: no counts, an aborted run, or a failed run
    /// that names no failed test. A test keeps its failure only where the run's verdict does (a test that passed on a rerun
    /// passed). The tests are left out, so the result serves only an equal part, when a failure cannot be named.
    /// </summary>
    private static StoredRun? Complete(CachedRun part, bool succeeded, bool aborted, TrxCounts counts, IReadOnlyList<string>? flaky)
    {
        if (!counts.Found || aborted || (!succeeded && counts.Failed == 0))
        {
            return null;
        }

        var failed = counts.FailedNames?.Select(BaseCoverage.WithoutArguments).ToHashSet(StringComparer.Ordinal);
        return new StoredRun(part, succeeded, counts.Files, counts.Total, counts.Skipped, counts.Failed, DateTimeOffset.UtcNow)
        {
            TestNames = counts.Names,
            FailedNames = counts.FailedNames,
            FlakyTests = flaky is { Count: > 0 } ? flaky : null,
            Tests = failed is null && counts.Failed > 0
                ? null
                : counts.Tests?.Select(t => t.Failed > 0 && failed?.Contains(t.Name) != true ? t with { Failed = 0 } : t).ToList(),
        };
    }

    /// <summary>The result of a part that has nothing to test in this tree: a build-only plan, or a project the tree does not have.</summary>
    private static StoredRun NoTests(CachedRun part) =>
        new(part, true, 1, 0, 0, 0, DateTimeOffset.UtcNow) { TestNames = [], FailedNames = [], Tests = [] };

    /// <summary>
    /// The test project an assembly of a report was built from, as a path relative to the checkout: the only project file in the
    /// nearest folder above it that has one, when it has the assembly's name. Empty when that is not certain.
    /// </summary>
    private static string ProjectOfAssembly(string checkout, string assembly)
    {
        if (!Path.IsPathFullyQualified(assembly))
        {
            return string.Empty;
        }

        for (var folder = Path.GetDirectoryName(Path.GetFullPath(assembly)); folder is not null; folder = Path.GetDirectoryName(folder))
        {
            var relative = Path.GetRelativePath(checkout, folder);
            if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            {
                break;
            }

            var projects = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.csproj") : [];
            if (projects.Length == 0)
            {
                continue;
            }

            return projects is [var project] && string.Equals(Path.GetFileNameWithoutExtension(project), Path.GetFileNameWithoutExtension(assembly), StringComparison.OrdinalIgnoreCase)
                ? Path.GetRelativePath(checkout, project).Replace('\\', '/')
                : string.Empty;
        }

        return string.Empty;
    }

    /// <summary>
    /// Adds the complete results of a run to the entry of its tree (ADR 0281): a result of the same part replaces the older one,
    /// and results are never added up.
    /// </summary>
    private void Store(string tree, CheckoutRun run, string what, StringBuilder log, string? headCommit = null)
    {
        // Only a complete result is kept: a failed build or uncounted tests may be a passing problem, and a run that stopped
        // early has not tested what a plan is judged by.
        if (!run.BuildSucceeded || !run.Counts.Found || run.Test is { TimedOut: true } || run.EarlyStop || run.Runs is not { Count: > 0 } made)
        {
            return;
        }

        var file = CacheFile(tree);
        var kept = (ReadValid(file, tree)?.Runs ?? []).Where(old => !made.Any(m => m.Part == old.Part));
        var entry = new BaseCacheEntry(EntryVersion, tree, config.Commands.Build.Trim(), TestKey, ToolVersion,
            [.. kept, .. made.Select(m => m with { HeadCommit = headCommit })]);
        if (WriteCache(file, entry))
        {
            log.AppendLine($"-> {what} result cached in {file}");
        }
    }
}
