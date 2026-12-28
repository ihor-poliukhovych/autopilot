using System.Text.RegularExpressions;
using System.Xml.Linq;
using Autopilot.Core.Process;

namespace Autopilot.Core.Facts;

/// <summary>
/// Whether one test command of a small base run in the extra test slot proves something about the code, so it counts at once
/// (ADR 0290): it passed, every failed test failed on an assertion, or a C# compile error stopped the build of the tests. A busy
/// computer can cause every other failure. When in doubt the answer is no, and the run is repeated in the normal queue.
/// </summary>
internal static partial class BaseRunProof
{
    /// <summary>
    /// <paramref name="results"/> is the folder the command wrote its result files to, new for this run. Throws for a result file
    /// that cannot be read, as <see cref="TrxTestCounts.ReadFile"/> does.
    /// </summary>
    public static bool Proves(ProcessResult test, string results)
    {
        if (test.TimedOut || BrokenRun().IsMatch(test.Output) || LoadBuildError().IsMatch(test.Output))
        {
            return false;
        }

        var files = Directory.Exists(results) ? Directory.GetFiles(results, "*.trx", SearchOption.AllDirectories) : [];
        var failed = 0;
        foreach (var file in files)
        {
            // Each file by itself: summed over files, a test keeps only the message of its first failure.
            var counts = TrxTestCounts.ReadFile(file);
            var messages = counts.Failed > 0 ? FailureMessages(file) : [];
            if (counts.FailedNames is null || messages.Count != counts.Failed || !messages.All(IsAssertion))
            {
                return false;
            }

            failed += counts.Failed;
        }

        if (failed > 0)
        {
            return true;
        }

        return test.Succeeded ? files.Length > 0 : CompileError().IsMatch(test.Output);
    }

    /// <summary>
    /// The whole failure message of every failed test of one result file, empty for a test without one. Read here because
    /// <see cref="FailedTestDetail"/> keeps only the start of the first line.
    /// </summary>
    private static List<string> FailureMessages(string file)
    {
        using var stream = File.OpenRead(file);
        return XDocument.Load(stream).Descendants()
            .Where(e => e.Name.LocalName == "UnitTestResult" && e.Attribute("outcome")?.Value is { } outcome
                && (outcome.Equals("Failed", StringComparison.OrdinalIgnoreCase) || outcome.Equals("Error", StringComparison.OrdinalIgnoreCase)))
            .Select(result => result.Descendants().FirstOrDefault(e => e.Name.LocalName == "ErrorInfo")?
                .Elements().FirstOrDefault(e => e.Name.LocalName == "Message")?.Value.ReplaceLineEndings("\n").Trim() ?? string.Empty)
            .ToList();
    }

    /// <summary>
    /// Whether a failure message is that of an assertion of xUnit, NUnit or MSTest about a value the code gave. A message of the
    /// test's own is not recognised unless it is written in the form of a library's assertion. Nor is an assertion that holds or
    /// may hold another exception, such as a timeout: one that names an exception as its actual value or as an inner exception,
    /// all items of a collection, several assertions at once, the type of a thrown exception, and MSTest's <c>IsNull</c>, which
    /// does not say what it got.
    /// </summary>
    private static bool IsAssertion(string message)
    {
        // A very long message is not judged: the patterns grow with the square of its length and cannot be cancelled.
        if (message.Length > MaxMessageLength)
        {
            return false;
        }

        try
        {
            return IsAssertionShort(message);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>The longest failure message that is judged; a longer one is a doubt and the run is repeated.</summary>
    internal const int MaxMessageLength = 50_000;

    private const int MatchTimeoutMs = 2000;

    private static bool IsAssertionShort(string message)
    {
        if (HeldException().IsMatch(message))
        {
            return false;
        }

        var firstLine = message.Split('\n')[0];
        if (XunitAssertion().IsMatch(firstLine))
        {
            return !firstLine.Contains("Exception type", StringComparison.Ordinal);
        }

        if (NUnitAssertion().IsMatch(firstLine))
        {
            return !firstLine.Contains("Exception", StringComparison.Ordinal) && NUnitActual().IsMatch(message);
        }

        return MsTestAssertion().IsMatch(firstLine);
    }

    // An exception type named after the label of an actual value (xUnit also labels it Collection, Value or String), an inner
    // exception as xUnit writes it, or an assertion that itself threw. "No exception was thrown" names none.
    [GeneratedRegex(@"(\bActual\b|\bBut was\b|^Collection|^Value|^String)[^\n:]*:[\s\S]*Exception\b|^---- |Exception thrown during comparison",
        RegexOptions.Multiline | RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex HeldException();

    [GeneratedRegex(@"^Assert\.(?!All\(|Collection\(|Multiple\()\w+\(\) Failure\b", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex XunitAssertion();

    [GeneratedRegex(@"^(Expected: |Assert\.That\()", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex NUnitAssertion();

    // NUnit writes what it got on a line of its own; a message of the test that only starts like NUnit's has none.
    [GeneratedRegex(@"^\s*But was: ", RegexOptions.Multiline | RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex NUnitActual();

    [GeneratedRegex(@"^(Collection|String)?Assert\.(?!IsNull |[A-Za-z]*Throw)[A-Za-z]+ failed\.", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex MsTestAssertion();

    // The test host ended before its tests did.
    [GeneratedRegex("crashed|test run (was )?aborted", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BrokenRun();

    // Errors of the build tools, and the compiler's errors about files it could not read or write.
    [GeneratedRegex(@"\berror (MSB|NETSDK|NU|CS(0006|0009|0016|1504|2012)\b)", RegexOptions.CultureInvariant)]
    private static partial Regex LoadBuildError();

    // A diagnostic of the compiler as the build prints it, not the words inside a test's message.
    [GeneratedRegex(@"(\(\d+,\d+\)|^\s*CSC ): error CS\d+:", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex CompileError();
}
