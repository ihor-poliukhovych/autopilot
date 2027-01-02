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

    /// <summary>The named cause when the whole message says the computer ran out of something (<see cref="BaseRunProof.EnvironmentCause"/>), else null.</summary>
    public string? Environment { get; init; }

    /// <summary>The detail of a failed test with this whole failure message.</summary>
    public static FailedTestDetail Of(string name, string? message) => new(name, FirstLine(message)) { Environment = BaseRunProof.EnvironmentCause(message) };

    /// <summary>Keeps the first message of a name. A failure of the same name from the environment is kept too, so it is never lost behind another.</summary>
    internal static void Add(List<FailedTestDetail> all, FailedTestDetail detail)
    {
        var at = all.FindIndex(d => string.Equals(d.Name, detail.Name, StringComparison.Ordinal));
        if (at < 0)
        {
            all.Add(detail);
        }
        else if (all[at].Environment is null && detail.Environment is not null)
        {
            all[at] = all[at] with { Environment = detail.Environment };
        }
    }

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
    /// The project one report file belongs to (the project field of a JUnit report). Set on a single file's counts only;
    /// the sum of a run names its projects in <see cref="ProjectTotals"/>.
    /// </summary>
    public string? Project { get; init; }

    /// <summary>
    /// The number of tests per project in a whole run, read from the reports (ADR 0185). Null when any counted report names
    /// no project: the projects of the run are then unknown, never "none".
    /// </summary>
    public IReadOnlyDictionary<string, int>? ProjectTotals { get; init; }

    /// <summary>True when a result file says that its test host crashed. Written by the test platform, apart from the messages of the tests.</summary>
    public bool HostCrashed { get; init; }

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
            FailedTestDetail.Add(all, detail);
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
public static class TrxTestCounts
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
        var hostCrashed = false;
        foreach (var file in Directory.EnumerateFiles(resultsDirectory, "*.trx", SearchOption.AllDirectories))
        {
            if (File.GetLastWriteTimeUtc(file) < notBeforeUtc)
            {
                continue;
            }

            var counts = ReadFile(file);
            TrxCounts.Collect(names, ref complete, counts);
            TrxCounts.CollectFailed(failedNames, ref failedComplete, counts);
            TrxCounts.CollectDetails(details, counts);
            hostCrashed |= counts.HostCrashed;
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
            HostCrashed = hostCrashed,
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
        var bare = System.Text.RegularExpressions.Regex.Replace(testCommand.Trim(), "\\s--filter\\s+(\"[^\"]*\"|\\S+)", string.Empty);
        // "--filter=value" and "--filter:value" are the same option.
        bare = DotnetTestFilter.Read(bare) is { Filter: not null } own ? own.Before + own.After : bare;
        var command = $"{bare} --filter \"{string.Join('|', tests.Select(t => "FullyQualifiedName~" + t))}\"";
        return command.Length > CommandLineLimit.MaxCommandLength ? null : command;
    }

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
        foreach (var definition in document.Descendants().Where(e => e.Name.LocalName == "UnitTest"))
        {
            var id = definition.Attribute("id")?.Value;
            var className = definition.Elements().FirstOrDefault(e => e.Name.LocalName == "TestMethod")?.Attribute("className")?.Value;
            if (id is not null && !string.IsNullOrWhiteSpace(className))
            {
                // An old writer adds the assembly after a comma.
                classes[id] = className.Split(',')[0].Trim();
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
                    // A name with a dot that is not a qualified name (an xUnit display name such as "rounds 1.5 up") also gets its class.
                    var prefix = testId is not null && classes.TryGetValue(testId, out var owner)
                        && (!full.Contains('.') || (!full.StartsWith(owner + ".", StringComparison.Ordinal) && !full.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '+' or '`')))
                        ? owner + "."
                        : string.Empty;
                    names.Add(prefix + full);
                    if (result.Attribute("outcome")?.Value is { } outcome
                        && (outcome.Equals("Failed", StringComparison.OrdinalIgnoreCase) || outcome.Equals("Error", StringComparison.OrdinalIgnoreCase)))
                    {
                        // With the arguments: another case of a theory that fails on the base is a new failure.
                        failedNames.Add(prefix + name.Trim());
                        failedResults++;
                        var message = result.Descendants().FirstOrDefault(e => e.Name.LocalName == "ErrorInfo")?
                            .Elements().FirstOrDefault(e => e.Name.LocalName == "Message")?.Value;
                        FailedTestDetail.Add(details, FailedTestDetail.Of(prefix + name.Trim(), message));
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
            HostCrashed = document.Descendants().Any(e => e.Name.LocalName == "RunInfo" && BaseRunProof.SaysHostCrashed(e.Value.TrimStart())),
        };
    }

    private static int? Attribute(XElement element, string name)
    {
        var value = element.Attribute(name)?.Value;
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
    }
}
