using System.Text.RegularExpressions;

namespace Autopilot.Core.Pipeline;

/// <summary>
/// Runs the configured build and test commands on a worktree for the red check. The pipeline uses the shell; tests
/// give it a fake. Each method returns null when the project configures no such command.
/// </summary>
public interface ITestRunner
{
    Task<SliceCommandResult?> BuildAsync(string worktree, CancellationToken ct);

    Task<SliceCommandResult?> TestAsync(string worktree, CancellationToken ct);
}

/// <summary>What the red check found. Only <see cref="RedKind.RedProven"/> counts as red.</summary>
public enum RedKind
{
    /// <summary>The build passed and at least one test failed with an assertion or a missing behaviour.</summary>
    RedProven,

    /// <summary>The build passed and every test passed: the new tests prove nothing yet.</summary>
    RedNotProven,

    /// <summary>The build command failed.</summary>
    BuildError,

    /// <summary>The test command failed to compile or load the tests.</summary>
    CompileError,

    /// <summary>The test host crashed or aborted, or the run failed without naming a failing test.</summary>
    HostCrash,

    /// <summary>The run found no tests.</summary>
    NoTests,
}

/// <summary>The result of the red check and the failing test names (empty unless red).</summary>
public sealed record RedCheckResult(RedKind Kind, IReadOnlyList<string> FailingTests, string Message)
{
    public bool Proven => Kind == RedKind.RedProven;

    /// <summary>The word stored on the Red Test sub-step: red-proven, red-not-proven, or the error kind.</summary>
    public string Outcome => Kind switch
    {
        RedKind.RedProven => "red-proven",
        RedKind.RedNotProven => "red-not-proven",
        RedKind.BuildError => "build-error",
        RedKind.CompileError => "compile-error",
        RedKind.HostCrash => "host-crash",
        _ => "no-tests",
    };
}

/// <summary>
/// Step 2 of test-first: decides from the build and test output whether the new tests are really red. A failing
/// assertion or a missing behaviour at run time is red. A build or compile error, a crash of the test host and a run
/// with no tests are not. The decision reads the output text, so it is pure and covered by unit tests.
/// </summary>
public static partial class RedCheck
{
    [GeneratedRegex(@"Test host process crashed|The active test run was aborted|Test Run Aborted|test host.{0,40}(crash|exited unexpectedly|terminated)|Segmentation fault|core dumped|Stack overflow|StackOverflow|OutOfMemoryException|Fatal error|FATAL ERROR|Process terminated|fatal runtime error", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex CrashPattern();

    [GeneratedRegex(@"\berror (CS|FS|MSB|TS|BC|NU)\d+|Build FAILED|Build failed|could not compile|error\[E\d+\]|SyntaxError|Test suite failed to run|ERROR collecting|Interrupted: \d+ errors? during collection|ModuleNotFoundError|ImportError|cannot find symbol|\[build failed\]|\[setup failed\]|Compilation failed", RegexOptions.CultureInvariant)]
    private static partial Regex CompilePattern();

    [GeneratedRegex(@"No test is available|No tests? (were )?found|No tests were run|Total tests:\s*0\b|collected 0 items|no tests ran|Tests:\s+0 total|no test files|running 0 tests|\b0 tests? (found|ran)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex NoTestsPattern();

    // dotnet "  Failed Ns.Class.Method [5 ms]", pytest "FAILED path::name", go "--- FAIL: Name", cargo "test name ... FAILED",
    // jest and vitest "  ✕ name (3 ms)" or " × name".
    [GeneratedRegex(@"^\s*Failed\s+(?<n>[^\r\n\[]+?)\s*\[\d|^FAILED\s+(?<n>\S+)|^\s*--- FAIL:\s+(?<n>\S+)|^test\s+(?<n>\S+)\s+\.\.\.\s+FAILED|^\s*[✕×]\s+(?<n>.+?)(\s+\(\d+\s*m?s\))?\s*$", RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex FailedTestPattern();

    /// <summary>Failing test names found in the output of a test run, once each, in order.</summary>
    public static IReadOnlyList<string> FailingTests(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var names = new List<string>();
        foreach (Match match in FailedTestPattern().Matches(output))
        {
            var name = match.Groups["n"].Value.Trim();
            if (name.Length > 0 && !names.Contains(name, StringComparer.Ordinal))
            {
                names.Add(name);
            }
        }

        return names;
    }

    /// <summary>
    /// Decides from the results of the build and the test command (null when the project has none). Order: a failed build,
    /// a host crash, a compile or load error, a failing test (red), no tests, a failure that names no test, else all passed.
    /// </summary>
    public static RedCheckResult Evaluate(SliceCommandResult? build, SliceCommandResult? test)
    {
        if (build is { Succeeded: false })
        {
            return new RedCheckResult(RedKind.BuildError, [], $"The build failed: {Tail(build.Output)}");
        }

        if (test is null)
        {
            return new RedCheckResult(RedKind.NoTests, [], "The project has no test command.");
        }

        var output = test.Output ?? string.Empty;
        if (CrashPattern().IsMatch(output))
        {
            return new RedCheckResult(RedKind.HostCrash, [], $"The test host crashed or aborted: {Tail(output)}");
        }

        if (CompilePattern().IsMatch(output))
        {
            return new RedCheckResult(RedKind.CompileError, [], $"The tests did not compile or load: {Tail(output)}");
        }

        var failing = FailingTests(output);
        if (!test.Succeeded && failing.Count > 0)
        {
            return new RedCheckResult(RedKind.RedProven, failing, $"{failing.Count} test(s) fail: {string.Join(", ", failing)}");
        }

        if (NoTestsPattern().IsMatch(output))
        {
            return new RedCheckResult(RedKind.NoTests, [], "The test run found no tests.");
        }

        if (!test.Succeeded)
        {
            return new RedCheckResult(RedKind.HostCrash, [], $"The test command failed but names no failing test: {Tail(output)}");
        }

        return new RedCheckResult(RedKind.RedNotProven, [], "Every test passed, so the new tests prove nothing yet.");
    }

    /// <summary>Runs the build, then (when it passed) the tests, and decides.</summary>
    public static async Task<RedCheckResult> RunAsync(ITestRunner runner, string worktree, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(runner);
        var build = await runner.BuildAsync(worktree, ct).ConfigureAwait(false);
        if (build is { Succeeded: false })
        {
            return Evaluate(build, null);
        }

        return Evaluate(build, await runner.TestAsync(worktree, ct).ConfigureAwait(false));
    }

    private static string Tail(string? output)
    {
        var text = (output ?? string.Empty).Trim();
        return text.Length <= 400 ? text : "..." + text[^400..];
    }
}
