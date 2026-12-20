using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Autopilot.Core.Config;
using Autopilot.Core.Paths;

namespace Autopilot.Core.Facts;

/// <summary>
/// Reads test counts from report files a test runner wrote: TRX, JUnit XML, or the JSON report of Jest
/// and Vitest. No file found means the counts are unknown (<see cref="TrxCounts.Found"/> is false).
/// </summary>
public static class TestReportCounts
{
    /// <summary>Where a runner usually writes its report when gate.testReport.path is empty.</summary>
    public static IReadOnlyList<string> DefaultPatterns { get; } =
    [
        "junit.xml", "junit*.xml", "**/junit*.xml", "test-results/**/*.xml", "test-results/**/*.json",
        "reports/**/*.xml", "reports/**/*.json", "jest-results.json", "test-results.json", "vitest-results.json",
        "**/jest-results.json", "**/vitest-results.json",
        "results.json", "report.json", "**/TestResults/**/*.trx",
    ];

    private static readonly string[] SkippedFolders = ["node_modules", ".git"];

    /// <summary>
    /// Remembers size and write time of every file the report patterns match, taken before the test command
    /// runs. A report that was committed to the repository is in this snapshot and is ignored by
    /// <c>Read(root, report, before)</c> unless the run rewrote it.
    /// </summary>
    public static IReadOnlyDictionary<string, (long Length, long Ticks)> Snapshot(string root, TestReportConfig report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var result = new Dictionary<string, (long Length, long Ticks)>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(root))
        {
            return result;
        }

        var patterns = string.IsNullOrWhiteSpace(report.Path) ? DefaultPatterns : [report.Path.Trim()];
        foreach (var file in Files(root, patterns))
        {
            var info = new FileInfo(file);
            result[file] = (info.Length, info.LastWriteTimeUtc.Ticks);
        }

        return result;
    }

    /// <summary>Counts only the report files that are new or changed since <paramref name="before"/>.</summary>
    public static TrxCounts Read(string root, TestReportConfig report, IReadOnlyDictionary<string, (long Length, long Ticks)> before) =>
        Read(root, report, DateTime.MinValue, before);

    public static TrxCounts Read(string root, TestReportConfig report, DateTime notBeforeUtc,
        IReadOnlyDictionary<string, (long Length, long Ticks)>? before = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (!Directory.Exists(root))
        {
            return TrxCounts.None;
        }

        var kind = report.Kind ?? TestReportKinds.Auto;
        var patterns = string.IsNullOrWhiteSpace(report.Path) ? DefaultPatterns : [report.Path.Trim()];
        var explicitPath = !string.IsNullOrWhiteSpace(report.Path);

        int files = 0, total = 0, skipped = 0, failed = 0;
        var names = new SortedSet<string>(StringComparer.Ordinal);
        var complete = true;
        var failedNames = new SortedSet<string>(StringComparer.Ordinal);
        var failedComplete = true;
        var details = new List<FailedTestDetail>();
        var reported = new List<ReportedTest>();
        var projects = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var projectsKnown = true;
        foreach (var file in Files(root, patterns))
        {
            if (File.GetLastWriteTimeUtc(file) < notBeforeUtc)
            {
                continue;
            }

            if (before is not null && before.TryGetValue(file, out var old))
            {
                var info = new FileInfo(file);
                if (old.Length == info.Length && old.Ticks == info.LastWriteTimeUtc.Ticks)
                {
                    continue; // There before the run and not rewritten by it: a committed or stale report.
                }
            }

            var counts = ReadFile(file, kind, explicitPath);
            if (counts is null)
            {
                continue;
            }

            TrxCounts.Collect(names, ref complete, counts);
            TrxCounts.CollectFailed(failedNames, ref failedComplete, counts);
            TrxCounts.CollectDetails(details, counts);
            if (counts.Reported is { } fromFile)
            {
                reported.AddRange(fromFile);
            }

            var project = counts.Project ?? ProjectOfPath(root, file);
            if (project is null)
            {
                projectsKnown = false;
            }
            else
            {
                projects[project] = projects.GetValueOrDefault(project) + counts.Total;
            }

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
            Reported = reported.Count > 0 ? reported : null,
            ProjectTotals = projectsKnown && files > 0 ? projects : null,
        };
    }

    private static readonly string[] GenericReportFolders = ["test-results", "reports", "report", "coverage", "junit", "jest", "vitest", "results", "testresults"];

    /// <summary>
    /// The project of a report that names none itself: the folder it is in, relative to the checkout, without the generic
    /// report folders in front (<c>test-results/apps/gam/junit.xml</c> and <c>apps/gam/junit.xml</c> are both <c>apps/gam</c>).
    /// A report in the checkout root or only in a generic folder names no project (null).
    /// </summary>
    internal static string? ProjectOfPath(string root, string file)
    {
        var folder = GlobMatcher.Normalize(Path.GetRelativePath(root, Path.GetDirectoryName(file) ?? root));
        var parts = folder.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != ".").ToList();
        while (parts.Count > 0 && GenericReportFolders.Contains(parts[0], StringComparer.OrdinalIgnoreCase))
        {
            parts.RemoveAt(0);
        }

        return parts.Count == 0 ? null : string.Join('/', parts);
    }

    /// <summary>
    /// Counts one file. Returns null for a file that is not a supported report, when the kind is auto or the
    /// path was not set by the person (a default pattern may match unrelated files). Throws
    /// <see cref="InvalidDataException"/> for a file of the chosen kind that cannot be read.
    /// </summary>
    public static TrxCounts? ReadFile(string path, string kind, bool explicitPath)
    {
        var name = Path.GetFileName(path);
        var extension = Path.GetExtension(path);
        if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            if (kind is not (TestReportKinds.Auto or TestReportKinds.JestJson or TestReportKinds.VitestJson))
            {
                return null;
            }

            return ReadJestJson(path, name, tolerant: kind == TestReportKinds.Auto && !explicitPath);
        }

        if (kind is TestReportKinds.JestJson or TestReportKinds.VitestJson)
        {
            return null;
        }

        XDocument document;
        try
        {
            using var stream = File.OpenRead(path);
            document = XDocument.Load(stream, LoadOptions.None);
        }
        catch (XmlException ex)
        {
            if (kind == TestReportKinds.Auto && !explicitPath)
            {
                return null;
            }

            throw new InvalidDataException($"{name} is not valid XML: {ex.Message}", ex);
        }

        var root = document.Root?.Name.LocalName;
        var isTrx = root == "TestRun";
        var isJunit = root is "testsuites" or "testsuite";
        if (isTrx && kind is TestReportKinds.Auto or TestReportKinds.Trx)
        {
            return TrxTestCounts.ReadFile(path);
        }

        if (isJunit && kind is TestReportKinds.Auto or TestReportKinds.Junit)
        {
            return ReadJunit(document, name);
        }

        if (kind != TestReportKinds.Auto && explicitPath)
        {
            throw new InvalidDataException($"{name} is not a {kind} report.");
        }

        return null;
    }

    private static TrxCounts ReadJunit(XDocument document, string name)
    {
        var cases = document.Descendants().Where(e => e.Name.LocalName == "testcase").ToList();
        var skipped = cases.Count(c => c.Elements().Any(e => e.Name.LocalName == "skipped"));
        var failed = cases.Count(c => c.Elements().Any(e => e.Name.LocalName is "failure" or "error"));
        if (cases.Count == 0 && document.Root is { } root
            && int.TryParse(root.Attribute("tests")?.Value, out var declared) && declared > 0)
        {
            throw new InvalidDataException($"{name} declares {declared} tests but has no testcase elements.");
        }

        var names = new SortedSet<string>(StringComparer.Ordinal);
        var failedNames = new SortedSet<string>(StringComparer.Ordinal);
        var unnamedFailure = false;
        var details = new List<FailedTestDetail>();
        foreach (var testCase in cases)
        {
            var caseName = testCase.Attribute("name")?.Value;
            var className = testCase.Attribute("classname")?.Value;
            if (!string.IsNullOrWhiteSpace(caseName))
            {
                names.Add(string.IsNullOrWhiteSpace(className) ? caseName.Trim() : $"{className.Trim()}.{caseName.Trim()}");
            }

            if (testCase.Elements().Any(e => e.Name.LocalName is "failure" or "error"))
            {
                if (string.IsNullOrWhiteSpace(caseName))
                {
                    unnamedFailure = true;
                }
                else
                {
                    var full = string.IsNullOrWhiteSpace(className) ? caseName.Trim() : $"{className.Trim()}.{caseName.Trim()}";
                    failedNames.Add(full);
                    var failure = testCase.Elements().First(e => e.Name.LocalName is "failure" or "error");
                    var message = failure.Attribute("message")?.Value;
                    if (string.IsNullOrWhiteSpace(message))
                    {
                        message = failure.Value;
                    }

                    if (!details.Any(d => d.Name == full))
                    {
                        details.Add(new FailedTestDetail(full, FailedTestDetail.FirstLine(message)));
                    }
                }
            }
        }

        var project = document.Root?.Attribute("project")?.Value
            ?? document.Descendants().FirstOrDefault(e => e.Name.LocalName == "property" && e.Attribute("name")?.Value == "project")?.Attribute("value")?.Value;
        return new TrxCounts(1, cases.Count, skipped, failed)
        {
            Project = string.IsNullOrWhiteSpace(project) ? null : project.Trim(),
            Names = names.Count > 0 || cases.Count == 0 ? [.. names] : null,
            FailedNames = unnamedFailure ? null : [.. failedNames],
            FailedDetails = details.Count > 0 ? details : null,
        };
    }

    private static TrxCounts? ReadJestJson(string path, string name, bool tolerant)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("numTotalTests", out var totalElement)
                || !totalElement.TryGetInt32(out var total))
            {
                return tolerant ? null : throw new InvalidDataException($"{name} has no numTotalTests; it is not a Jest or Vitest JSON report.");
            }

            var skipped = Number(root, "numPendingTests") + Number(root, "numTodoTests");
            var failed = Number(root, "numFailedTests");
            return new TrxCounts(1, total, skipped, failed) { Reported = JestTests(root), FailedDetails = JestFailures(root) };
        }
        catch (JsonException ex)
        {
            return tolerant ? null : throw new InvalidDataException($"{name} is not valid JSON: {ex.Message}", ex);
        }
    }

    private static List<FailedTestDetail>? JestFailures(JsonElement root)
    {
        var failures = new List<FailedTestDetail>();
        if (root.TryGetProperty("testResults", out var files) && files.ValueKind == JsonValueKind.Array)
        {
            foreach (var file in files.EnumerateArray())
            {
                if (file.ValueKind != JsonValueKind.Object || !file.TryGetProperty("assertionResults", out var results) || results.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var result in results.EnumerateArray())
                {
                    if (result.ValueKind != JsonValueKind.Object || Text(result, "status") != "failed")
                    {
                        continue;
                    }

                    var name = Text(result, "fullName");
                    if (name.Length == 0)
                    {
                        name = Text(result, "title");
                    }

                    var message = result.TryGetProperty("failureMessages", out var messages) && messages.ValueKind == JsonValueKind.Array
                        ? messages.EnumerateArray().Where(m => m.ValueKind == JsonValueKind.String).Select(m => m.GetString()).FirstOrDefault()
                        : null;
                    if (name.Length > 0 && !failures.Any(f => f.Name == name))
                    {
                        failures.Add(new FailedTestDetail(name, FailedTestDetail.FirstLine(message)));
                    }
                }
            }
        }

        return failures.Count > 0 ? failures : null;
    }

    private static List<ReportedTest> JestTests(JsonElement root)
    {
        var tests = new List<ReportedTest>();
        if (!root.TryGetProperty("testResults", out var files) || files.ValueKind != JsonValueKind.Array)
        {
            return tests;
        }

        foreach (var file in files.EnumerateArray())
        {
            if (file.ValueKind != JsonValueKind.Object || !file.TryGetProperty("assertionResults", out var results) || results.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var result in results.EnumerateArray())
            {
                if (result.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var title = Text(result, "title");
                var fullName = Text(result, "fullName");
                var status = Text(result, "status");
                if ((title.Length > 0 || fullName.Length > 0) && status is "passed" or "failed")
                {
                    tests.Add(new ReportedTest(fullName, title, status == "failed"));
                }
            }
        }

        return tests;
    }

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()?.Trim() ?? string.Empty : string.Empty;

    private static int Number(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.TryGetInt32(out var number) ? number : 0;

    private static IEnumerable<string> Files(string root, IReadOnlyList<string> patterns)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (stack.Count > 0)
        {
            var folder = stack.Pop();
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                var relative = GlobMatcher.Normalize(Path.GetRelativePath(root, file));
                if (GlobMatcher.IsMatch(relative, patterns) && seen.Add(file))
                {
                    yield return file;
                }
            }

            foreach (var sub in Directory.EnumerateDirectories(folder))
            {
                if (!SkippedFolders.Contains(Path.GetFileName(sub), StringComparer.OrdinalIgnoreCase))
                {
                    stack.Push(sub);
                }
            }
        }
    }
}
