using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Autopilot.Core.Process;

namespace Autopilot.Core.Facts;

/// <summary>A test of a report: its full name (describe and it text), its own title, and whether it failed.</summary>
public sealed record ReportedTest(string FullName, string Title, bool Failed);

/// <summary>A failed test of a report: its full name and the first line of its failure message (empty when the report has none).</summary>
public sealed record FailedTestDetail(string Name, string Message)
{
    private const int MaxMessageLength = 200;

    /// <summary>The first non-empty line of a failure message, without terminal colour codes, cut to a length a finding can carry.</summary>
    public static string FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var plain = System.Text.RegularExpressions.Regex.Replace(text, "\u001b\\[[0-9;]*m", string.Empty);
        var line = plain.ReplaceLineEndings("\n").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? string.Empty;
        return line.Length <= MaxMessageLength ? line : line[..MaxMessageLength] + "...";
    }
}

/// <summary>Test counts summed over the TRX files of one test run.</summary>
public sealed record TrxCounts(int Files, int Total, int Skipped, int Failed)
{
    public static TrxCounts None { get; } = new(0, 0, 0, 0);

    public bool Found => Files > 0;

    /// <summary>
    /// The full names of the tests in the counted files, each once (ADR 0088). Null when a counted file carries no
    /// names (for example a Jest report) or no name could be read: the names are then unknown, never "none".
    /// </summary>
    public IReadOnlyList<string>? Names { get; init; }

    /// <summary>
    /// The full names of the failed tests, theory arguments included, each once. Null when they are unknown (a report
    /// without names, or failures it counts and does not name), never "none" for that.
    /// </summary>
    public IReadOnlyList<string>? FailedNames { get; init; }

    /// <summary>
    /// The failed tests with the first line of each failure message, in the order of the report files, each name once.
    /// Null when no failed test could be read from the reports. Unlike <see cref="FailedNames"/> it can be partial (a failure
    /// the report counts and does not name is missing), and it is read for Jest and Vitest reports too.
    /// </summary>
    public IReadOnlyList<FailedTestDetail>? FailedDetails { get; init; }

    /// <summary>
    /// The tests of a Jest or Vitest report with their full name, title and status, for matching the acceptance tests a
    /// reviewer cited by name. Unlike <see cref="Names"/> it does not feed the added or removed test rules. Null when unknown.
    /// </summary>
    public IReadOnlyList<ReportedTest>? Reported { get; init; }

    /// <summary>
    /// Each test with its fully qualified name and result counts, for the base cache (ADR 0281); <see cref="CachedTest.Project"/>
    /// holds the assembly path the report gives, until the collector maps it to the test project. Null when a counted report names
    /// no test, so nothing can be picked from it, never "none" for that.
    /// </summary>
    public IReadOnlyList<CachedTest>? Tests { get; init; }

    /// <summary>Joins the tests of one more file into a running set; <paramref name="complete"/> turns false when the file has none.</summary>
    internal static void CollectTests(Dictionary<(string, string, string?), CachedTest> all, ref bool complete, TrxCounts file)
    {
        if (file.Tests is null)
        {
            complete &= file.Total == 0;
            return;
        }

        foreach (var test in file.Tests)
        {
            Add(all, test);
        }
    }

    /// <summary>Adds the results of one test to those of the same project and names.</summary>
    internal static void Add(Dictionary<(string, string, string?), CachedTest> all, CachedTest one)
    {
        var key = (one.Project, one.Name, one.FullyQualifiedName);
        all[key] = all.TryGetValue(key, out var seen)
            ? seen with { Cases = seen.Cases + one.Cases, Skipped = seen.Skipped + one.Skipped, Failed = seen.Failed + one.Failed }
            : one;
    }

    /// <summary>
    /// The project one report file belongs to (the project field of a JUnit report). Set on a single file's counts only;
    /// the sum of a run names its projects in <see cref="ProjectTotals"/>.
    /// </summary>
    public string? Project { get; init; }

    /// <summary>
    /// The number of tests per project in a whole run, read from the reports (ADR 0185). Null when any counted report names
    /// no project: the projects of the run are then unknown, never "none".
    /// </summary>
    public IReadOnlyDictionary<string, int>? ProjectTotals { get; init; }

    // The names are extra detail about the counts, not part of them: two results with the same counts are equal.
    public bool Equals(TrxCounts? other) =>
        other is not null && Files == other.Files && Total == other.Total && Skipped == other.Skipped && Failed == other.Failed;

    public override int GetHashCode() => HashCode.Combine(Files, Total, Skipped, Failed);

    /// <summary>Adds the names of one more file to a running set; <paramref name="complete"/> turns false when the file has none.</summary>
    internal static void Collect(SortedSet<string> all, ref bool complete, TrxCounts file)
    {
        if (file.Names is null)
        {
            complete = false;
            return;
        }

        all.UnionWith(file.Names);
    }

    /// <summary>Adds the failed tests of one more file, keeping the first message of a name.</summary>
    internal static void CollectDetails(List<FailedTestDetail> all, TrxCounts file)
    {
        foreach (var detail in file.FailedDetails ?? [])
        {
            if (!all.Any(d => string.Equals(d.Name, detail.Name, StringComparison.Ordinal)))
            {
                all.Add(detail);
            }
        }
    }

    /// <summary><see cref="Collect"/> for the failed names; a file without failures needs none.</summary>
    internal static void CollectFailed(SortedSet<string> all, ref bool complete, TrxCounts file)
    {
        if (file.FailedNames is { } names)
        {
            all.UnionWith(names);
        }
        else if (file.Failed > 0)
        {
            complete = false;
        }
    }
}

/// <summary>
/// The gate counts tests from TRX result files, not from console text the tests themselves could print.
/// For <c>dotnet test</c> the collector adds a TRX logger and a results folder that only the harness
/// writes to, then reads every TRX file in it.
/// </summary>
public static partial class TrxTestCounts
{
    /// <summary>
    /// Returns the test command with <c>--logger trx --results-directory "&lt;folder&gt;"</c> added, or null
    /// when the command does not start with <c>dotnet test</c> (then no TRX is written and the counts
    /// stay unknown, which the gate rejects).
    /// </summary>
    public static string? WithTrxLogger(string testCommand, string resultsDirectory)
    {
        ArgumentNullException.ThrowIfNull(testCommand);
        ArgumentException.ThrowIfNullOrWhiteSpace(resultsDirectory);
        if (resultsDirectory.Contains('"'))
        {
            throw new ArgumentException("The results folder must not contain a double quote.", nameof(resultsDirectory));
        }

        var command = testCommand.Trim();
        return IsPlainDotnetTest(command)
            ? $"{command} --logger trx --results-directory \"{resultsDirectory}\""
            : null;
    }

    /// <summary>
    /// True for one <c>dotnet test</c> command. A line chained with <c>&amp;&amp;</c> (or another shell operator that
    /// joins commands) is not one: options added at its end would reach the last part, not the .NET part.
    /// </summary>
    public static bool IsPlainDotnetTest(string testCommand)
    {
        var command = testCommand.Trim();
        var isDotnetTest = command.Equals("dotnet test", StringComparison.OrdinalIgnoreCase)
            || command.StartsWith("dotnet test ", StringComparison.OrdinalIgnoreCase);
        return isDotnetTest && !command.Contains("&&", StringComparison.Ordinal)
            && !command.Contains("||", StringComparison.Ordinal);
    }

    /// <summary>
    /// Sums ResultSummary/Counters over every <c>*.trx</c> file under <paramref name="resultsDirectory"/>
    /// written at or after <paramref name="notBeforeUtc"/>. Skipped is <c>notExecuted</c> (or
    /// <c>skipped</c> where a writer uses that name); failed is <c>failed</c> plus <c>error</c>.
    /// Throws <see cref="InvalidDataException"/> when a file has no counters, so the caller fails closed.
    /// </summary>
    public static TrxCounts Read(string resultsDirectory, DateTime notBeforeUtc)
    {
        if (!Directory.Exists(resultsDirectory))
        {
            return TrxCounts.None;
        }

        int files = 0, total = 0, skipped = 0, failed = 0;
        var names = new SortedSet<string>(StringComparer.Ordinal);
        var complete = true;
        var failedNames = new SortedSet<string>(StringComparer.Ordinal);
        var failedComplete = true;
        var details = new List<FailedTestDetail>();
        var tests = new Dictionary<(string, string, string?), CachedTest>();
        var testsComplete = true;
        foreach (var file in Directory.EnumerateFiles(resultsDirectory, "*.trx", SearchOption.AllDirectories))
        {
            if (File.GetLastWriteTimeUtc(file) < notBeforeUtc)
            {
                continue;
            }

            var counts = ReadFile(file);
            TrxCounts.CollectTests(tests, ref testsComplete, counts);
            TrxCounts.Collect(names, ref complete, counts);
            TrxCounts.CollectFailed(failedNames, ref failedComplete, counts);
            TrxCounts.CollectDetails(details, counts);
            files++;
            total += counts.Total;
            skipped += counts.Skipped;
            failed += counts.Failed;
        }

        return new TrxCounts(files, total, skipped, failed)
        {
            Names = complete && files > 0 ? [.. names] : null,
            FailedNames = failedComplete && files > 0 ? [.. failedNames] : null,
            FailedDetails = details.Count > 0 ? details : null,
            Tests = testsComplete && files > 0 ? [.. tests.Values.OrderBy(t => t.Project, StringComparer.Ordinal).ThenBy(t => t.Name, StringComparer.Ordinal)] : null,
        };
    }

    /// <summary>
    /// The fully qualified names of the tests in the TRX files under <paramref name="resultsDirectory"/> written at or
    /// after <paramref name="notBeforeUtc"/>, each once, without the arguments of a theory case. Null when the names are
    /// unknown (no folder, no file, or a file that counts tests but names none), never an empty set for that.
    /// Throws <see cref="InvalidDataException"/> for a file that cannot be read, as <see cref="Read"/> does.
    /// </summary>
    public static IReadOnlySet<string>? TestNames(string resultsDirectory, DateTime notBeforeUtc) =>
        Read(resultsDirectory, notBeforeUtc).Names is { } names ? new SortedSet<string>(names, StringComparer.Ordinal) : null;

    /// <summary>
    /// The full names of the tests that failed (outcome Failed or Error) in the TRX files under
    /// <paramref name="resultsDirectory"/> written at or after <paramref name="notBeforeUtc"/>, without the
    /// arguments of a theory case, each name once.
    /// </summary>
    public static IReadOnlyList<string> FailedTests(string resultsDirectory, DateTime notBeforeUtc)
    {
        if (!Directory.Exists(resultsDirectory))
        {
            return [];
        }

        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(resultsDirectory, "*.trx", SearchOption.AllDirectories))
        {
            if (File.GetLastWriteTimeUtc(file) < notBeforeUtc)
            {
                continue;
            }

            XDocument document;
            try
            {
                using var stream = File.OpenRead(file);
                document = XDocument.Load(stream, LoadOptions.None);
            }
            catch (XmlException)
            {
                continue;
            }

            foreach (var result in document.Descendants().Where(e => e.Name.LocalName == "UnitTestResult"))
            {
                var outcome = result.Attribute("outcome")?.Value;
                var name = result.Attribute("testName")?.Value;
                if (name is null || outcome is null
                    || !(outcome.Equals("Failed", StringComparison.OrdinalIgnoreCase) || outcome.Equals("Error", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var paren = name.IndexOf('(', StringComparison.Ordinal);
                names.Add((paren > 0 ? name[..paren] : name).Trim());
            }
        }

        return [.. names];
    }

    /// <summary>
    /// The test command that runs only the named tests again, or null when a name has a character a
    /// filter cannot carry safely or the command would be too long for a command line.
    /// </summary>
    public static string? RetryCommand(string testCommand, IReadOnlyList<string> tests)
    {
        ArgumentNullException.ThrowIfNull(testCommand);
        if (tests.Count == 0 || tests.Any(t => t.Length == 0 || !t.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '+' or '`')))
        {
            return null;
        }

        // A filter of the command (the end-to-end exclusion of an affected run, ADR 0165) gives way: the named tests are run, not the filter.
        var bare = FilterOption().Replace(testCommand.Trim(), string.Empty);
        var command = $"{bare} --filter \"{string.Join('|', tests.Select(t => "FullyQualifiedName~" + t))}\"";
        return command.Length > CommandLineLimit.MaxCommandLength ? null : command;
    }

    /// <summary>The values of the <c>--filter</c> options of a command, in any spelling, without their quotes.</summary>
    public static IReadOnlyList<string> FilterValues(string testCommand)
    {
        ArgumentNullException.ThrowIfNull(testCommand);
        return [.. FilterOption().Matches(testCommand).Select(m => m.Groups["value"].Value.Trim('"'))];
    }

    /// <summary>The command with each <c>--filter=X</c> or <c>--filter:X</c> written as <c>--filter X</c>.</summary>
    internal static string WithSpacedFilter(string testCommand) => FilterOption().Replace(testCommand, " --filter ${value}");

    [System.Text.RegularExpressions.GeneratedRegex("\\s--filter(?:\\s+|=|:)(?<value>\"[^\"]*\"|\\S+)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial System.Text.RegularExpressions.Regex FilterOption();

    public static TrxCounts ReadFile(string path)
    {
        XDocument document;
        try
        {
            using var stream = File.OpenRead(path);
            document = XDocument.Load(stream, LoadOptions.None);
        }
        catch (XmlException ex)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} is not valid TRX: {ex.Message}", ex);
        }

        var counters = document.Descendants()
            .Where(e => e.Name.LocalName == "Counters" && e.Parent?.Name.LocalName == "ResultSummary")
            .FirstOrDefault()
            ?? throw new InvalidDataException($"{Path.GetFileName(path)} has no ResultSummary counters.");

        var total = Attribute(counters, "total")
            ?? throw new InvalidDataException($"{Path.GetFileName(path)} has no total test count.");
        var skipped = Attribute(counters, "notExecuted") ?? Attribute(counters, "skipped") ?? 0;
        var failed = (Attribute(counters, "failed") ?? 0) + (Attribute(counters, "error") ?? 0);
        // The class of each test definition: MSTest and NUnit name a result by its method only.
        var classes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var origins = new Dictionary<string, (string CodeBase, string? FullyQualifiedName)>(StringComparer.OrdinalIgnoreCase);
        var cached = new Dictionary<(string, string, string?), CachedTest>();
        foreach (var definition in document.Descendants().Where(e => e.Name.LocalName == "UnitTest"))
        {
            var id = definition.Attribute("id")?.Value;
            var className = definition.Elements().FirstOrDefault(e => e.Name.LocalName == "TestMethod")?.Attribute("className")?.Value;
            if (id is not null && !string.IsNullOrWhiteSpace(className))
            {
                // An old writer adds the assembly after a comma.
                classes[id] = className.Split(',')[0].Trim();
            }

            if (id is not null && definition.Elements().FirstOrDefault(e => e.Name.LocalName == "TestMethod") is { } method)
            {
                // Only for xunit are the class and method of a definition the name a filter is matched against: a display name
                // changes the name of the result, not these two.
                var qualified = method.Attribute("adapterTypeName")?.Value.StartsWith("executor://xunit/", StringComparison.OrdinalIgnoreCase) == true
                    && !string.IsNullOrWhiteSpace(className) && method.Attribute("name")?.Value is { Length: > 0 } methodName
                    ? $"{classes[id]}.{methodName}"
                    : null;
                origins[id] = (method.Attribute("codeBase")?.Value ?? string.Empty, qualified);
            }
        }

        var names = new SortedSet<string>(StringComparer.Ordinal);
        var failedNames = new SortedSet<string>(StringComparer.Ordinal);
        var failedResults = 0;
        var details = new List<FailedTestDetail>();
        foreach (var result in document.Descendants().Where(e => e.Name.LocalName == "UnitTestResult"))
        {
            if (result.Attribute("testName")?.Value is { } name)
            {
                var paren = name.IndexOf('(', StringComparison.Ordinal);
                var full = (paren > 0 ? name[..paren] : name).Trim();
                if (full.Length > 0)
                {
                    var testId = result.Attribute("testId")?.Value;
                    var prefix = !full.Contains('.') && testId is not null && classes.TryGetValue(testId, out var owner)
                        ? owner + "."
                        : string.Empty;
                    names.Add(prefix + full);
                    var origin = testId is not null && origins.TryGetValue(testId, out var found) ? found : (CodeBase: string.Empty, FullyQualifiedName: (string?)null);
                    var kind = result.Attribute("outcome")?.Value;
                    TrxCounts.Add(cached, new CachedTest(prefix + full, origin.FullyQualifiedName, origin.CodeBase, 1,
                        string.Equals(kind, "NotExecuted", StringComparison.OrdinalIgnoreCase) ? 1 : 0,
                        string.Equals(kind, "Failed", StringComparison.OrdinalIgnoreCase) || string.Equals(kind, "Error", StringComparison.OrdinalIgnoreCase) ? 1 : 0));
                    if (result.Attribute("outcome")?.Value is { } outcome
                        && (outcome.Equals("Failed", StringComparison.OrdinalIgnoreCase) || outcome.Equals("Error", StringComparison.OrdinalIgnoreCase)))
                    {
                        // With the arguments: another case of a theory that fails on the base is a new failure.
                        failedNames.Add(prefix + name.Trim());
                        failedResults++;
                        var message = result.Descendants().FirstOrDefault(e => e.Name.LocalName == "ErrorInfo")?
                            .Elements().FirstOrDefault(e => e.Name.LocalName == "Message")?.Value;
                        if (!details.Any(d => d.Name == prefix + name.Trim()))
                        {
                            details.Add(new FailedTestDetail(prefix + name.Trim(), FailedTestDetail.FirstLine(message)));
                        }
                    }
                }
            }
        }

        // A file that counts tests but names none: the names are unknown, not empty.
        // A timed out or aborted test, or a counted failure without a result, cannot be named.
        var allNamed = failedResults >= failed && (Attribute(counters, "timeout") ?? 0) == 0 && (Attribute(counters, "aborted") ?? 0) == 0;
        return new TrxCounts(1, total, skipped, failed)
        {
            Names = names.Count > 0 || total == 0 ? [.. names] : null,
            FailedNames = allNamed ? [.. failedNames] : null,
            FailedDetails = details.Count > 0 ? details : null,
            // The counters, not the results, give the totals: a file whose results differ from them has no usable test list.
            Tests = (names.Count > 0 || total == 0) && cached.Values.Sum(t => t.Cases) == total ? [.. cached.Values] : null,
        };
    }

    private static int? Attribute(XElement element, string name)
    {
        var value = element.Attribute(name)?.Value;
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
    }
}
