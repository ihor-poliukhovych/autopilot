using System.Text.RegularExpressions;
using System.Xml.Linq;
using Autopilot.Core.Process;

namespace Autopilot.Core.Facts;

/// <summary>
/// Whether one test command of a small base run in the extra test slot proves something about the code, so it counts at once
/// (ADR 0290): it passed, every failed test failed on an assertion, or a C# compile error stopped the build of the tests. A busy
/// computer can cause every other failure. When in doubt the answer is no, and the run is repeated (ADR 0347).
/// </summary>
internal static partial class BaseRunProof
{
    /// <summary>
    /// <paramref name="results"/> is the folder the command wrote its result files to, new for this run. Throws for a result file
    /// that cannot be read, as <see cref="TrxTestCounts.ReadFile"/> does.
    /// </summary>
    public static bool Proves(ProcessResult test, string results) => WhyNot(test, results) is null;

    /// <summary>Null when the command proves something about the code, else the rule that refused it, with the first line of the message it refused.</summary>
    public static string? WhyNot(ProcessResult test, string results)
    {
        if (BreakSign(test) is { } sign)
        {
            return sign;
        }

        var files = Directory.Exists(results) ? Directory.GetFiles(results, "*.trx", SearchOption.AllDirectories) : [];
        var failed = 0;
        foreach (var file in files)
        {
            // Each file by itself: summed over files, a test keeps only the message of its first failure.
            var counts = TrxTestCounts.ReadFile(file);
            var messages = counts.Failed > 0 ? FailureMessages(file) : [];
            if (counts.FailedNames is null || messages.Count != counts.Failed)
            {
                return "a result file counts a failed test that it does not name";
            }

            if (messages.FirstOrDefault(m => !IsAssertion(m)) is { } refused)
            {
                var line = FailedTestDetail.FirstLine(refused);
                return EnvironmentCause(refused) is { } cause
                    ? $"a test failed because of the environment ({cause}): {line}"
                    : $"a test did not fail on a known assertion: {(line.Length == 0 ? "(no message)" : line)}";
            }

            failed += counts.Failed;
        }

        if (failed > 0)
        {
            return null;
        }

        if (test.Succeeded)
        {
            return files.Length > 0 ? null : "the run left no result file";
        }

        return CompileError().IsMatch(test.Output) ? null : "the command failed without a failed test or a compile error";
    }

    /// <summary>The sign that a command did not run its tests to the end, else null: a timeout, a broken or aborted run, an error of the build tools.</summary>
    public static string? BreakSign(ProcessResult test)
    {
        if (test.TimedOut)
        {
            return "the run timed out";
        }

        if (BrokenRun().Match(test.Output) is { Success: true } broken)
        {
            return $"the test run crashed or was aborted: {LineAt(test.Output, broken.Index)}";
        }

        return LoadBuildError().Match(test.Output) is { Success: true } build
            ? $"an error of the build tools or of a file they could not use: {LineAt(test.Output, build.Index)}"
            : null;
    }

    private static string LineAt(string text, int index)
    {
        var start = index == 0 ? 0 : text.LastIndexOf('\n', index - 1) + 1;
        return FailedTestDetail.FirstLine(text[start..]);
    }

    internal const string InotifyCause = "the inotify limit of the computer was reached";
    internal const string OpenFilesCause = "the limit of open files was reached";
    internal const string HostCrashCause = "the test host crashed";

    /// <summary>
    /// The named cause when a test failed because the computer ran out of something, else null (ADR 0346). Only the exceptions .NET
    /// throws for the inotify limit and the limit of open files count, as the thrown exception or as an inner one that the test
    /// framework lists on a line of its own. How many tests failed is never a sign.
    /// </summary>
    public static string? EnvironmentCause(string? message) => CauseOf(message is null ? null : EnvironmentException().Match(message));

    /// <summary>The same cause in the output of a failed build; null when the compiler also reports an error in the code.</summary>
    public static string? BuildEnvironmentCause(ProcessResult build) =>
        build.Succeeded || CompileError().IsMatch(build.Output) ? null : CauseOf(EnvironmentInBuild().Match(build.Output));

    /// <summary>Whether a line that the test platform writes about a run says that the test host crashed.</summary>
    public static bool SaysHostCrashed(string text) => HostCrashed().IsMatch(text);

    private static string? CauseOf(Match? match) =>
        match is not { Success: true } ? null : match.Groups["inotify"].Success ? InotifyCause : OpenFilesCause;

    private const string LimitText =
        @"System\.(?:IO\.IOException|Net\.Sockets\.SocketException|ComponentModel\.Win32Exception)(?: \(\d+\))? ?: "
        + @"(?:(?<inotify>The configured user limit \(\d+\) on the number of inotify (?:instances|watches) has been reached)"
        + @"|(?:An error occurred trying to start process [^\n]*)?Too many open files)";

    // At the start of a line: the thrown exception, an inner one ("---- " in xUnit, "----> " in NUnit), or the one MSTest puts after the method's name.
    [GeneratedRegex(@"^[ \t]*(?:-+>? |(?:Test|(?:Class |Assembly )?Initialization) method \S+ threw exception[.:] )?" + LimitText, RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentException();

    [GeneratedRegex(LimitText, RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentInBuild();

    [GeneratedRegex(@"^The active test run was aborted\. Reason: Test host process crashed", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex HostCrashed();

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
