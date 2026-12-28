using System.Text.RegularExpressions;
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
            if (counts.FailedNames is null
                || (counts.Failed > 0 && (counts.FailedDetails?.Count != counts.Failed || !counts.FailedDetails.All(d => IsAssertion(d.Message)))))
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
    /// Whether the first line of a failure message is that of an assertion of xUnit, NUnit or MSTest. A message of the test's own
    /// (xUnit and NUnit write only it) is not recognised. Nor is an assertion that can hold another exception, such as a timeout:
    /// all items of a collection, or the type of a thrown exception.
    /// </summary>
    private static bool IsAssertion(string firstLine) =>
        XunitAssertion().IsMatch(firstLine) ? !firstLine.Contains("Exception type", StringComparison.Ordinal)
        : NUnitAssertion().IsMatch(firstLine) ? !firstLine.Contains("Exception", StringComparison.Ordinal)
        : MsTestAssertion().IsMatch(firstLine);

    [GeneratedRegex(@"^Assert\.(?!All\(|Collection\()\w+\(\) Failure\b", RegexOptions.CultureInvariant)]
    private static partial Regex XunitAssertion();

    [GeneratedRegex(@"^(Expected: |Assert\.That\()", RegexOptions.CultureInvariant)]
    private static partial Regex NUnitAssertion();

    [GeneratedRegex(@"^(Collection|String)?Assert\.(?![A-Za-z]*Throw)[A-Za-z]+ failed\.", RegexOptions.CultureInvariant)]
    private static partial Regex MsTestAssertion();

    // The test host ended before its tests did.
    [GeneratedRegex("crashed|test run (was )?aborted", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BrokenRun();

    // Errors of the build tools, and the compiler's errors about files it could not read or write.
    [GeneratedRegex(@"\berror (MSB|NETSDK|NU|CS(0006|0016|2012)\b)", RegexOptions.CultureInvariant)]
    private static partial Regex LoadBuildError();

    // A diagnostic of the compiler as the build prints it, not the words inside a test's message.
    [GeneratedRegex(@"(\(\d+,\d+\)|^\s*CSC ): error CS\d+:", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex CompileError();
}
