using System.Text.RegularExpressions;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Facts;

/// <summary>
/// One test of a stored run (ADR 0281): the name the report gives it without theory arguments, its fully qualified name (null
/// when the report does not tell it for certain, so no filter is evaluated on it), the repo-relative path of its test project
/// (empty when unknown) and how many results, skipped results and failed results it had.
/// </summary>
public sealed record CachedTest(string Name, string? FullyQualifiedName, string Project, int Cases = 1, int Skipped = 0, int Failed = 0);

/// <summary>
/// A part of a gate plan, and what a stored run ran: the repo-relative path of the test project
/// (<see cref="BaseCoverage.WholeCommand"/> for the whole configured test command), the plan's filter of that project (null for
/// none) and whether end-to-end classes ran in it (ADR 0165).
/// </summary>
public sealed record CachedRun(string Project, string? Filter, bool IncludesE2E);

/// <summary>The complete result of one run of one part, as a base cache entry holds it (ADR 0281).</summary>
public sealed record StoredRun(CachedRun Part, bool TestsSucceeded, int TrxFiles, int Total, int Skipped, int Failed, DateTimeOffset CreatedAt)
{
    /// <summary>The names of the tests that ran (ADR 0088); null when they were not readable.</summary>
    public IReadOnlyList<string>? TestNames { get; init; }

    /// <summary>The names of the failed tests; null when unknown.</summary>
    public IReadOnlyList<string>? FailedNames { get; init; }

    /// <summary>The tests that passed only on a rerun in this run; null for none.</summary>
    public IReadOnlyList<string>? FlakyTests { get; init; }

    /// <summary>The head commit whose own gate run made this result (task 1001); null for a base result.</summary>
    public string? HeadCommit { get; init; }

    /// <summary>Each test with its project; null when a part cannot be picked from them, so the run serves only an equal part.</summary>
    public IReadOnlyList<CachedTest>? Tests { get; init; }
}

/// <summary>
/// What a stored run covers of a plan (ADR 0281). Every doubt means "not covered": a missed hit costs a test run, a wrong one
/// compares the branch with a wrong base.
/// </summary>
public static class BaseCoverage
{
    /// <summary>The project of a run of the whole configured test command.</summary>
    public const string WholeCommand = "*";

    /// <summary>The project of the part of a plan that only builds.</summary>
    public const string BuildOnlyPart = "#build-only";

    /// <summary>
    /// The parts a plan needs. A plan that runs the whole command is one part; an affected plan has one part per test project
    /// with its filter and its end-to-end setting.
    /// </summary>
    public static IReadOnlyList<CachedRun> PartsOf(string testCommand, TestPlan? plan)
    {
        // A command that leaves the end-to-end classes out itself does so in every run of it.
        var excluded = TrxTestCounts.FilterValues(testCommand) is [GateFactsCollector.SlowTestFilter];
        if (plan is { BuildOnly: true })
        {
            return [new CachedRun(BuildOnlyPart, null, false)];
        }

        if (plan is not { IsAffected: true })
        {
            return [new CachedRun(WholeCommand, null, !excluded)];
        }

        return [.. plan.TestProjects.Select(project => new CachedRun(
            project.Replace('\\', '/'),
            plan.TestFilters.TryGetValue(project, out var filter) ? filter : null,
            !excluded && plan.UnfilteredTestProjects.Contains(project, StringComparer.OrdinalIgnoreCase)))];
    }

    /// <summary>
    /// The result <paramref name="run"/> gives for <paramref name="need"/>; null when it does not cover it. An equal part is
    /// served as it was stored. Besides that only one test project can be picked, from a run of it (or of the whole command)
    /// that had no filter of the plan and the same end-to-end setting: the reports do not name the categories of every test
    /// framework, so the end-to-end tests of a run cannot be told apart. A filter is evaluated on fully qualified names only, and
    /// a selection without any test is no result.
    /// </summary>
    public static StoredRun? Cover(StoredRun run, CachedRun need)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(need);
        if (run.Part == need)
        {
            return run;
        }

        if (need.Project is WholeCommand or BuildOnlyPart || run.Tests is null || run.Part.Filter is not null
            || run.Part.IncludesE2E != need.IncludesE2E || (run.Part.Project != WholeCommand && run.Part.Project != need.Project))
        {
            return null;
        }

        var tests = run.Tests.Where(t => t.Project == need.Project).ToList();
        if (need.Filter is not null)
        {
            if (TryParseFilter(need.Filter) is not { } matches || tests.Any(t => t.FullyQualifiedName is null))
            {
                return null;
            }

            tests = [.. tests.Where(t => matches(t.FullyQualifiedName!))];
        }

        if (tests.Count == 0)
        {
            return null;
        }

        var names = tests.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        return run with
        {
            Part = need,
            TestsSucceeded = tests.All(t => t.Failed == 0),
            TrxFiles = 1,
            Total = tests.Sum(t => t.Cases),
            Skipped = tests.Sum(t => t.Skipped),
            Failed = tests.Sum(t => t.Failed),
            TestNames = [.. names.Order(StringComparer.Ordinal)],
            FailedNames = run.FailedNames?.Where(n => names.Contains(WithoutArguments(n))).ToList(),
            Tests = tests,
        };
    }

    /// <summary>The name of a failed test without the arguments of a theory case.</summary>
    public static string WithoutArguments(string name)
    {
        var paren = name.IndexOf('(', StringComparison.Ordinal);
        return (paren > 0 ? name[..paren] : name).Trim();
    }

    /// <summary>
    /// Reads the part of the <c>dotnet test --filter</c> language that stored names can answer as vstest does:
    /// <c>FullyQualifiedName</c> with <c>=</c>, <c>!=</c>, <c>~</c> or <c>!~</c> (case ignored), joined by <c>&amp;</c> and <c>|</c>
    /// with parentheses. Null for anything else: another property, a bare value, white space or a <c>%</c> escape.
    /// </summary>
    public static Func<string, bool>? TryParseFilter(string filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        if (filter.Any(c => char.IsWhiteSpace(c) || c == '%'))
        {
            return null;
        }

        var at = 0;
        try
        {
            var result = Or();
            return at == filter.Length ? result : null;
        }
        catch (FormatException)
        {
            return null;
        }

        bool Take(char c)
        {
            if (at < filter.Length && filter[at] == c)
            {
                at++;
                return true;
            }

            return false;
        }

        Func<string, bool> Or()
        {
            var left = And();
            while (Take('|'))
            {
                var (l, r) = (left, And());
                left = name => l(name) || r(name);
            }

            return left;
        }

        Func<string, bool> And()
        {
            var left = Primary();
            while (Take('&'))
            {
                var (l, r) = (left, Primary());
                left = name => l(name) && r(name);
            }

            return left;
        }

        Func<string, bool> Primary()
        {
            if (Take('('))
            {
                var inner = Or();
                return Take(')') ? inner : throw new FormatException("missing )");
            }

            var term = new System.Text.StringBuilder();
            while (at < filter.Length && filter[at] is not ('(' or ')' or '&' or '|'))
            {
                if (filter[at] == '\\' && at + 1 < filter.Length)
                {
                    at++;
                }

                term.Append(filter[at++]);
            }

            var match = Regex.Match(term.ToString(), "^FullyQualifiedName(!?)([=~])(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            if (!match.Success)
            {
                throw new FormatException("not a condition on the fully qualified name");
            }

            var negated = match.Groups[1].Length > 0;
            var equals = match.Groups[2].Value == "=";
            var value = match.Groups[3].Value;
            return name => (equals ? string.Equals(name, value, StringComparison.OrdinalIgnoreCase) : name.Contains(value, StringComparison.OrdinalIgnoreCase)) != negated;
        }
    }
}
