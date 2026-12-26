using System.Text;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Facts;

/// <summary>Serving a plan from the base cache entry of its tree (ADR 0280).</summary>
public sealed partial class GateFactsCollector
{
    /// <summary>
    /// What an entry gives for a plan (ADR 0280): the parts the plan needs, the ones no stored run covers, the entry, and the result
    /// when every part is covered.
    /// </summary>
    private sealed record Served(IReadOnlyList<CachedRun> Parts, IReadOnlyList<CachedRun> Uncovered, BaseCacheEntry? Entry, CheckoutRun? Hit);

    /// <summary>The entry of a file when it is of this tree, build command, tool version and format; null otherwise.</summary>
    private BaseCacheEntry? ReadValid(string file, string tree) =>
        ReadCache(file) is { Version: EntryVersion } cached
            && cached.Tree == tree && cached.Build == config.Commands.Build.Trim() && cached.ToolVersion == ToolVersion
            ? cached
            : null;

    private Served Serve(string file, string tree, TestPlan? plan) =>
        ReadValid(file, tree) is { } entry ? ServeFrom(entry, plan) : new Served(BaseCoverage.PartsOf(config.Commands.Test, plan), BaseCoverage.PartsOf(config.Commands.Test, plan), null, null);

    private Served ServeFrom(BaseCacheEntry entry, TestPlan? plan)
    {
        var hasTests = entry.Tests is not null;
        var runs = entry.Runs ?? [];
        var parts = BaseCoverage.PartsOf(config.Commands.Test, plan);
        // A whole-command plan that no stored run covers is checked project by project when the entry knows the test projects.
        if (parts is [{ Project: BaseCoverage.WholeCommand, Filter: null } whole] && hasTests && entry.TestProjects is { Count: > 0 } known
            && !runs.Any(r => BaseCoverage.Covers(r, whole, true)) && IsDotnetTest(config.Commands.Test) && UsesHarnessTrx())
        {
            parts = [.. known.Select(p => new CachedRun(BaseCoverage.ProjectName(p), null, true))];
        }

        // A run of the whole command names its projects by assembly: a project it does not list by that name is not proven covered.
        var uncovered = parts.Where(p => !runs.Any(r => BaseCoverage.Covers(r, p, hasTests)
            && (!hasTests || r.Project != BaseCoverage.WholeCommand || p.Project == BaseCoverage.WholeCommand
                || entry.Tests!.Any(t => string.Equals(t.Project, p.Project, StringComparison.OrdinalIgnoreCase))))).ToList();
        if (uncovered.Count > 0 || !entry.BuildSucceeded)
        {
            return new Served(parts, uncovered, entry, null);
        }

        TrxCounts counts;
        bool succeeded;
        if (!hasTests)
        {
            // Without the stored tests only the same runs give the same counts.
            if (runs.Count != parts.Count)
            {
                return new Served(parts, parts, entry, null);
            }

            counts = new TrxCounts(entry.TrxFiles, entry.Total, entry.Skipped, entry.Failed) { Names = entry.TestNames, FailedNames = entry.FailedNames };
            succeeded = entry.TestsSucceeded;
        }
        else if (parts is [{ Project: BaseCoverage.WholeCommand } one] && runs.Any(r => BaseCoverage.Covers(r, one, true)))
        {
            counts = new TrxCounts(entry.TrxFiles, entry.Total, entry.Skipped, entry.Failed) { Names = entry.TestNames, FailedNames = entry.FailedNames, Tests = entry.Tests };
            succeeded = entry.TestsSucceeded;
        }
        else
        {
            var chosen = new Dictionary<(string, string), CachedTest>();
            foreach (var part in parts)
            {
                if (BaseCoverage.Select(entry.Tests!, part) is not { } picked)
                {
                    // A filter this code cannot read: the stored runs cannot say what it runs.
                    return new Served(parts, parts, entry, null);
                }

                foreach (var test in picked)
                {
                    chosen[(test.Project.ToUpperInvariant(), test.Name)] = test;
                }
            }

            var failed = chosen.Values.Where(t => t.Failed > 0).Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
            counts = new TrxCounts(Math.Max(1, entry.TrxFiles), chosen.Values.Sum(t => t.Cases), chosen.Values.Sum(t => t.Skipped), chosen.Values.Sum(t => t.Failed))
            {
                Names = [.. chosen.Values.Select(t => t.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                FailedNames = failed.Count == 0 ? [] : entry.FailedNames?.Where(n => failed.Contains(BaseCoverage.WithoutArguments(n))).ToList(),
                Tests = [.. chosen.Values],
            };
            succeeded = counts.Failed == 0;
        }

        var hit = new CheckoutRun(entry.BuildSucceeded, succeeded, counts, null, null, config.Commands.Test, FromCache: true, FlakyTests: entry.FlakyTests ?? []);
        return new Served(parts, [], entry, hit);
    }

    private static void LogReuse(StringBuilder log, string label, string commit, string file, Served served)
    {
        var entry = served.Entry!;
        var counts = served.Hit!.Counts;
        var what = served.Parts is [{ Project: BaseCoverage.WholeCommand }]
            ? "the whole test run"
            : $"{served.Parts.Count} of {served.Parts.Count} projects";
        log.AppendLine($"== {label} ({Short(commit)}): {what} from the cache (made {entry.CreatedAt:u}); reused the cached result in {file}; build and tests were not run again");
        log.AppendLine($"-> cached: build {(entry.BuildSucceeded ? "ok" : "failed")}, tests {(served.Hit.TestsSucceeded ? "passed" : "failed")}, {counts.Total} tests, {counts.Skipped} skipped, {counts.Failed} failed");
    }

    /// <summary>
    /// The plan that runs only the parts no stored run covers: the affected plan with just those projects, or, for a whole-command
    /// plan the entry knows the projects of, a plan of the uncovered test projects with their end-to-end classes. Null when the whole
    /// plan has to run.
    /// </summary>
    private TestPlan? PlanForUncovered(TestPlan? plan, Served served)
    {
        var names = served.Uncovered.Select(u => u.Project).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (plan is { IsAffected: true, BuildOnly: false })
        {
            return plan with { TestProjects = [.. plan.TestProjects.Where(p => names.Contains(BaseCoverage.ProjectName(p)))] };
        }

        if (plan is not { IsAffected: true } && served.Entry?.TestProjects is { } known && IsDotnetTest(config.Commands.Test) && UsesHarnessTrx())
        {
            var paths = known.Where(p => names.Contains(BaseCoverage.ProjectName(p))).ToList();
            return new TestPlan(true, paths, $"gate scope: full, only the test projects the cache does not cover ({string.Join(", ", paths)})")
            {
                UnfilteredTestProjects = paths,
            };
        }

        return null;
    }

    private const int EntryVersion = 4;

    /// <summary>
    /// Adds a run to the entry of its tree (ADR 0280): the entry keeps every run of the tree with its projects and filters, and the
    /// tests with their project and category. Returns the entry as it is now, also when the file could not be written; null when
    /// the run is not stored.
    /// </summary>
    private BaseCacheEntry? Store(string tree, CheckoutRun run, string what, StringBuilder log, string? headCommit = null)
    {
        // Only a complete result is kept: a failed build or uncounted tests may be a passing problem. A run that stopped early
        // or that has no parts has not tested what a plan is judged by.
        if (!run.BuildSucceeded || !run.Counts.Found || run.Test is { TimedOut: true } || run.Runs is null || run.EarlyStop)
        {
            return null;
        }

        var file = CacheFile(tree);
        var made = new BaseCacheEntry(EntryVersion, tree, config.Commands.Build.Trim(), ToolVersion,
            run.BuildSucceeded, run.TestsSucceeded, run.Counts.Files, run.Counts.Total, run.Counts.Skipped, run.Counts.Failed, DateTimeOffset.UtcNow)
        {
            TestNames = run.Counts.Names,
            FailedNames = run.Counts.FailedNames,
            HeadCommit = headCommit,
            FlakyTests = run.FlakyTests is { Count: > 0 } ? run.FlakyTests : null,
            Runs = [.. run.Runs],
            Tests = StorableTests(run),
            TestProjects = run.AllTestProjects is { Count: > 0 } ? [.. run.AllTestProjects] : null,
        };
        var entry = BaseCoverage.Merge(ReadValid(file, tree), made);
        if (entry is null)
        {
            return null;
        }

        if (WriteCache(file, entry))
        {
            log.AppendLine($"-> {what} result cached in {file}");
        }

        return entry;
    }

    /// <summary>
    /// The tests of a run for the entry, with a failure only where the run's verdict keeps it (a test that passed on a rerun passed).
    /// Null when no part of a plan can be picked from them: no test list, a test without a project, or a failure nobody can name.
    /// </summary>
    private static List<CachedTest>? StorableTests(CheckoutRun run)
    {
        if (run.Counts.Tests is not { } tests || tests.Any(t => string.IsNullOrEmpty(t.Project))
            || (run.Counts.Failed > 0 && run.Counts.FailedNames is null) || (!run.TestsSucceeded && run.Counts.Failed == 0))
        {
            return null;
        }

        var failed = (run.Counts.FailedNames ?? []).Select(BaseCoverage.WithoutArguments).ToHashSet(StringComparer.Ordinal);
        return [.. tests.Select(t => t.Failed > 0 && !failed.Contains(t.Name) ? t with { Failed = 0 } : t)];
    }
}
