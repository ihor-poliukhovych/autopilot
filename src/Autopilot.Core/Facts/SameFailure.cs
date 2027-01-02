using System.Text.RegularExpressions;
using System.Xml.Linq;
using Autopilot.Core.Process;

namespace Autopilot.Core.Facts;

/// <summary>
/// Whether two runs of the new tests on the old code failed in the same way (ADR 0347): the same tests ran with the same outcomes,
/// and every failed test has the same message once the parts that change between any two runs are taken out. Everything else, and
/// every doubt, is a difference.
/// </summary>
internal static partial class SameFailure
{
    private const int MatchTimeoutMs = 2000;

    private sealed record Result(string Test, string Outcome, string Message);

    /// <summary>
    /// Why one test command can never be half of such a pair, else null: it timed out, it was broken or aborted, it failed from the
    /// environment, or it does not name each failed test with a message that can be compared.
    /// </summary>
    public static string? WhyNotComparable(ProcessResult test, string results, string? environment)
    {
        if (BaseRunProof.BreakSign(test) is { } sign)
        {
            return sign;
        }

        if (environment is not null)
        {
            return $"it failed because of the environment: {environment}";
        }

        var files = Directory.Exists(results) ? Directory.GetFiles(results, "*.trx", SearchOption.AllDirectories) : [];
        if (files.Length == 0)
        {
            return "it left no result file";
        }

        if (files.Any(f => TrxTestCounts.ReadFile(f) is { FailedNames: null }))
        {
            return "a result file counts a failed test that it does not name";
        }

        var failed = Read(results).Where(r => IsFailure(r.Outcome)).ToList();
        if (failed.Count == 0)
        {
            return test.Succeeded ? null : "the command failed without a failed test";
        }

        foreach (var (name, _, message) in failed)
        {
            if (message.Length == 0)
            {
                return $"{name} failed without a message";
            }

            if (message.Length > BaseRunProof.MaxMessageLength)
            {
                return $"{name} failed with a message that is too long to compare";
            }

            if (TimeoutWords().IsMatch(message))
            {
                return $"{name} failed on a timeout or a cancelled task";
            }
        }

        return null;
    }

    /// <summary>The first difference between the results in two folders, or null when both runs failed in the same way.</summary>
    public static string? Difference(string first, string second)
    {
        try
        {
            var before = Read(first);
            var after = Read(second);
            if (!before.Select(r => (r.Test, r.Outcome)).SequenceEqual(after.Select(r => (r.Test, r.Outcome))))
            {
                return "not the same tests ran and failed";
            }

            var other = before.Zip(after).FirstOrDefault(p => Comparable(p.First.Message, first) != Comparable(p.Second.Message, second));
            return other.First is { } changed ? $"{changed.Test} failed with another message" : null;
        }
        catch (RegexMatchTimeoutException)
        {
            return "a message could not be compared in time";
        }
    }

    /// <summary>A message without the parts that change between any two runs. <paramref name="results"/> is the run's own results folder.</summary>
    internal static string Comparable(string message, string results)
    {
        // The marks start with a control character, so no message holds one by itself.
        var text = message.Replace(results, "\u0001results", StringComparison.Ordinal);
        text = TempFolder().Replace(text, "\u0001temp");
        text = ClockTime().Replace(text, "\u0001time");
        text = ReportedDuration().Replace(text, "${before}\u0001time${after}");
        text = LongId().Replace(text, "\u0001id");
        text = ProcessId().Replace(text, "${before}\u0001id");
        text = Port().Replace(text, "${before}\u0001port");
        return MemoryAddress().Replace(text, "\u0001address");
    }

    private static bool IsFailure(string outcome) => outcome.Equals("Failed", StringComparison.OrdinalIgnoreCase) || outcome.Equals("Error", StringComparison.OrdinalIgnoreCase);

    /// <summary>Every test result under a folder with its class, its outcome and its whole message, in a fixed order. Two results of one test both stay.</summary>
    private static List<Result> Read(string results)
    {
        var all = new List<Result>();
        foreach (var file in Directory.GetFiles(results, "*.trx", SearchOption.AllDirectories))
        {
            using var stream = File.OpenRead(file);
            var document = XDocument.Load(stream);
            var classes = document.Descendants().Where(e => e.Name.LocalName == "UnitTest")
                .GroupBy(e => e.Attribute("id")?.Value ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First().Elements().FirstOrDefault(e => e.Name.LocalName == "TestMethod")?.Attribute("className")?.Value, StringComparer.OrdinalIgnoreCase);
            all.AddRange(document.Descendants().Where(e => e.Name.LocalName == "UnitTestResult").Select(e =>
            {
                var owner = classes.GetValueOrDefault(e.Attribute("testId")?.Value ?? string.Empty);
                var name = e.Attribute("testName")?.Value ?? string.Empty;
                var message = e.Descendants().FirstOrDefault(x => x.Name.LocalName == "ErrorInfo")?.Elements().FirstOrDefault(x => x.Name.LocalName == "Message")?.Value;
                return new Result(owner is null || name.StartsWith(owner + ".", StringComparison.Ordinal) ? name : $"{owner}.{name}",
                    e.Attribute("outcome")?.Value ?? string.Empty, message?.ReplaceLineEndings("\n").Trim() ?? string.Empty);
            }));
        }

        return [.. all.OrderBy(r => r.Test, StringComparer.Ordinal).ThenBy(r => r.Outcome, StringComparer.Ordinal).ThenBy(r => r.Message, StringComparer.Ordinal)];
    }

    // A busy computer makes the same timeout twice, so it is never accepted here.
    [GeneratedRegex(@"time(d|s)?[ -]?out|TaskCanceledException|OperationCanceledException|\bETIMEDOUT\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex TimeoutWords();

    // The folder for temporary files and the first name under it. Names further down stay. Node writes the path as file:///tmp/...
    [GeneratedRegex(@"(?:(?<![\w.\\/-])|(?<=\bfile://))(?:/private)?(?:/tmp|/var/tmp|/var/folders/[^/\s]+/[^/\s]+/T)/[^/\s'"":;,()]+|\b[A-Za-z]:\\Users\\[^\\\n]+\\AppData\\Local\\Temp\\[^\\\s'"":;,()]+",
        RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex TempFolder();

    [GeneratedRegex(@"\b\d{4}-\d\d-\d\d[T ]\d\d:\d\d:\d\d(?:\.\d+)?(?:Z|[+-]\d\d:?\d\d)?|\b\d\d:\d\d:\d\d(?:\.\d+)?\b", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex ClockTime();

    // Only as a test reporter writes how long a test took: "(12 ms)", "[1.5 s]", "duration_ms 12.3". A bare "812 ms" may be the reason of the failure and stays.
    [GeneratedRegex(@"(?<before>[(\[])(?:< ?)?\d+(?:\.\d+)? ?(?:ms|s)(?<after>[)\]])|(?<before>\bduration_ms:? )\d+(?:\.\d+)?", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex ReportedDuration();

    // A GUID, with or without dashes.
    [GeneratedRegex(@"(?<![0-9A-Za-z])(?:[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}|[0-9a-fA-F]{32})(?![0-9A-Za-z])", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex LongId();

    [GeneratedRegex(@"(?<before>\(node:|\bpid[ :=]{1,2})\d+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex ProcessId();

    [GeneratedRegex(@"(?<before>(?:\blocalhost|\b127\.0\.0\.1|\b0\.0\.0\.0|\[::1?\]|::1):|\bport[ :=]{1,2})\d{2,5}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex Port();

    [GeneratedRegex(@"\b0x[0-9a-fA-F]{6,16}\b", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex MemoryAddress();
}
