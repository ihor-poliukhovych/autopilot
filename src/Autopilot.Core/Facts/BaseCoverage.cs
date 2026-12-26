using System.Globalization;
using Autopilot.Core.Gate;

namespace Autopilot.Core.Facts;

/// <summary>
/// One test stored in a base cache entry (ADR 0280): its full name without theory arguments, the test project it ran in (the
/// project file name without its extension, or the assembly name a report gives), its categories joined by a comma (null when
/// unknown), and how many results, skipped results and failed results it had.
/// </summary>
public sealed record CachedTest(string Name, string Project, string? Category, int Cases = 1, int Skipped = 0, int Failed = 0);

/// <summary>
/// A test run that is stored in a base cache entry, or a part a gate plan needs: the test project (its file name without the
/// extension, <see cref="BaseCoverage.WholeCommand"/> for the whole configured test command), the name filter the run had (null for
/// none) and whether end-to-end classes ran in it (ADR 0165).
/// </summary>
public sealed record CachedRun(string Project, string? Filter, bool IncludesE2E);

/// <summary>What stored runs cover of a plan (ADR 0280), and the filter language that picks the tests of a part.</summary>
public static class BaseCoverage
{
    /// <summary>The project name of a run of the whole configured test command (a solution, or every project).</summary>
    public const string WholeCommand = "*";

    /// <summary>The project name of the part of a plan that only builds.</summary>
    public const string BuildOnlyPart = "#build-only";

    public const string E2E = "E2E";

    /// <summary>The project of a test project path: its file name without the extension.</summary>
    public static string ProjectName(string path) => Path.GetFileNameWithoutExtension(path.Trim().Replace('\\', '/'));

    /// <summary>The value of a <c>--filter</c> the test command already has; null for none.</summary>
    public static string? CommandFilter(string testCommand)
    {
        var match = System.Text.RegularExpressions.Regex.Match(testCommand, "\\s--filter\\s+(\"([^\"]*)\"|(\\S+))",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        return match.Success ? (match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value).Trim() : null;
    }

    /// <summary>
    /// The parts a plan needs. A plan that runs the whole command is one part; an affected plan has one part per test project
    /// with its filter and its end-to-end setting; a build-only plan has a part no test run can cover.
    /// </summary>
    public static IReadOnlyList<CachedRun> PartsOf(string testCommand, TestPlan? plan)
    {
        var commandFilter = CommandFilter(testCommand);
        if (plan is { BuildOnly: true })
        {
            return [new CachedRun(BuildOnlyPart, null, false)];
        }

        if (plan is not { IsAffected: true })
        {
            return [new CachedRun(WholeCommand, commandFilter, true)];
        }

        return [.. plan.TestProjects.Select(project =>
        {
            var classFilter = plan.TestFilters.TryGetValue(project, out var f) ? f : null;
            var filter = commandFilter is null ? classFilter : classFilter is null ? commandFilter : $"({commandFilter})&({classFilter})";
            return new CachedRun(ProjectName(project), filter, plan.UnfilteredTestProjects.Contains(project, StringComparer.OrdinalIgnoreCase));
        })];
    }

    /// <summary>
    /// True when <paramref name="stored"/> has every test <paramref name="need"/> asks for. A run of the whole command covers any
    /// project; a run of a project without a filter covers any filter on it; a run with end-to-end classes covers a plan that
    /// leaves them out, and a run that left them out never covers a plan that needs them. Without the stored tests
    /// (<paramref name="hasTests"/> false) only an equal run counts, because nothing can pick tests from it.
    /// </summary>
    public static bool Covers(CachedRun stored, CachedRun need, bool hasTests)
    {
        if (!hasTests || need.Project is BuildOnlyPart)
        {
            return stored == need;
        }

        var project = need.Project == WholeCommand
            ? stored.Project == WholeCommand
            : stored.Project == WholeCommand || string.Equals(stored.Project, need.Project, StringComparison.OrdinalIgnoreCase);
        return project
            && (stored.Filter is null || string.Equals(stored.Filter, need.Filter, StringComparison.Ordinal))
            && (stored.IncludesE2E || !need.IncludesE2E);
    }

    /// <summary>The tests of <paramref name="tests"/> that <paramref name="part"/> runs; null when its filter cannot be read.</summary>
    public static IReadOnlyList<CachedTest>? Select(IEnumerable<CachedTest> tests, CachedRun part)
    {
        Func<CachedTest, bool>? filter = null;
        if (part.Filter is not null && (filter = TryParseFilter(part.Filter)) is null)
        {
            return null;
        }

        return [.. tests.Where(t => (part.Project == WholeCommand || string.Equals(t.Project, part.Project, StringComparison.OrdinalIgnoreCase))
            && (part.IncludesE2E || !Categories(t).Contains(E2E, StringComparer.OrdinalIgnoreCase))
            && (filter is null || filter(t)))];
    }

    private static string[] Categories(CachedTest test) =>
        string.IsNullOrEmpty(test.Category) ? [] : test.Category.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The name of a failed test without the arguments of a theory case.</summary>
    public static string WithoutArguments(string name)
    {
        var paren = name.IndexOf('(', StringComparison.Ordinal);
        return (paren > 0 ? name[..paren] : name).Trim();
    }

    /// <summary>
    /// Reads a <c>dotnet test --filter</c> expression: <c>FullyQualifiedName</c>, <c>Name</c>, <c>DisplayName</c>, <c>Category</c> or
    /// <c>TestCategory</c> with <c>=</c>, <c>!=</c>, <c>~</c> or <c>!~</c>, joined by <c>&amp;</c> and <c>|</c> with parentheses.
    /// Null for anything else, so a filter this does not understand never claims to be covered.
    /// </summary>
    public static Func<CachedTest, bool>? TryParseFilter(string filter)
    {
        try
        {
            var reader = new FilterReader(filter);
            var result = reader.Or();
            return reader.AtEnd ? result : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private sealed class FilterReader(string text)
    {
        private int _at;

        public bool AtEnd => _at >= text.Length;

        public Func<CachedTest, bool> Or()
        {
            var left = And();
            while (Peek() == '|')
            {
                _at++;
                var l = left;
                var right = And();
                left = t => l(t) || right(t);
            }

            return left;
        }

        private Func<CachedTest, bool> And()
        {
            var left = Primary();
            while (Peek() == '&')
            {
                _at++;
                var l = left;
                var right = Primary();
                left = t => l(t) && right(t);
            }

            return left;
        }

        private Func<CachedTest, bool> Primary()
        {
            if (Peek() == '(')
            {
                _at++;
                var inner = Or();
                if (Peek() != ')')
                {
                    throw new FormatException("missing )");
                }

                _at++;
                return inner;
            }

            var start = _at;
            var value = new System.Text.StringBuilder();
            while (_at < text.Length && text[_at] is not ('(' or ')' or '&' or '|'))
            {
                if (text[_at] == '\\' && _at + 1 < text.Length)
                {
                    _at++;
                }

                value.Append(text[_at]);
                _at++;
            }

            return Term(value.ToString().Trim(), start);
        }

        private char? Peek()
        {
            while (_at < text.Length && char.IsWhiteSpace(text[_at]))
            {
                _at++;
            }

            return _at < text.Length ? text[_at] : null;
        }

        private static Func<CachedTest, bool> Term(string term, int start)
        {
            var op = term.IndexOfAny(['=', '~', '!']);
            if (op <= 0)
            {
                throw new FormatException($"no operator at {start.ToString(CultureInfo.InvariantCulture)}");
            }

            var negated = term[op] == '!';
            var kind = negated ? (op + 1 < term.Length ? term[op + 1] : ' ') : term[op];
            if (kind is not ('=' or '~'))
            {
                throw new FormatException("unknown operator");
            }

            var property = term[..op].Trim();
            var value = term[(op + (negated ? 2 : 1))..].Trim();
            bool Matches(string text) => kind == '='
                ? string.Equals(text, value, StringComparison.OrdinalIgnoreCase)
                : text.Contains(value, StringComparison.OrdinalIgnoreCase);

            if (property.Equals("FullyQualifiedName", StringComparison.OrdinalIgnoreCase) || property.Equals("DisplayName", StringComparison.OrdinalIgnoreCase))
            {
                return t => Matches(t.Name) != negated;
            }

            if (property.Equals("Name", StringComparison.OrdinalIgnoreCase))
            {
                return t => Matches(t.Name[(t.Name.LastIndexOf('.') + 1)..]) != negated;
            }

            if (property.Equals("Category", StringComparison.OrdinalIgnoreCase) || property.Equals("TestCategory", StringComparison.OrdinalIgnoreCase))
            {
                return t => Categories(t).Any(Matches) != negated;
            }

            throw new FormatException("unknown property " + property);
        }
    }

    /// <summary>
    /// The entry after one more run of the same tree was added (ADR 0280): runs another run covers are replaced, tests are joined by
    /// project and name, and the totals are those of all stored tests. <paramref name="existing"/> null makes a new entry. Null when
    /// the run cannot be added (it has no test list but the entry has one, and it covers less than the whole command).
    /// </summary>
    public static GateFactsCollector.BaseCacheEntry? Merge(GateFactsCollector.BaseCacheEntry? existing, GateFactsCollector.BaseCacheEntry made)
    {
        if (existing is null || existing.Tests is null || made.Tests is null)
        {
            if (existing?.Tests is not null && made.Tests is null && !(made.Runs?.Any(r => r.Project == WholeCommand && r.Filter is null) ?? false))
            {
                return null;
            }

            return made;
        }

        var runs = (existing.Runs ?? []).Where(old => !(made.Runs ?? []).Any(r => Covers(r, old, true))).Concat(made.Runs ?? []).ToList();
        var tests = new Dictionary<(string, string), CachedTest>();
        foreach (var test in existing.Tests.Concat(made.Tests))
        {
            tests[(test.Project.ToUpperInvariant(), test.Name)] = test;
        }

        var all = tests.Values.OrderBy(t => t.Project, StringComparer.Ordinal).ThenBy(t => t.Name, StringComparer.Ordinal).ToList();
        var failedNames = existing.FailedNames is { } a && made.FailedNames is { } b ? a.Union(b, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList() : null;
        var flaky = (existing.FlakyTests ?? []).Union(made.FlakyTests ?? [], StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return made with
        {
            Runs = runs,
            Tests = all,
            TrxFiles = existing.TrxFiles + made.TrxFiles,
            Total = all.Sum(t => t.Cases),
            Skipped = all.Sum(t => t.Skipped),
            Failed = all.Sum(t => t.Failed),
            BuildSucceeded = existing.BuildSucceeded && made.BuildSucceeded,
            TestsSucceeded = existing.TestsSucceeded && made.TestsSucceeded,
            TestNames = [.. all.Select(t => t.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            FailedNames = failedNames,
            HeadCommit = made.HeadCommit ?? existing.HeadCommit,
            FlakyTests = flaky.Count > 0 ? flaky : null,
            TestProjects = (existing.TestProjects ?? []).Union(made.TestProjects ?? [], StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList(),
        };
    }
}
