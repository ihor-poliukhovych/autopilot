using System.Diagnostics;

namespace Autopilot.Core.Process;

/// <summary>
/// Runs a configured command line through the platform shell: <c>cmd /c</c> on Windows,
/// <c>/bin/sh -c</c> elsewhere. Used for the project's build and test commands, so the child always
/// starts from the <see cref="ChildEnvironment"/> allow-list plus <c>passEnvironment</c>.
/// The child also gets a per-run fake profile folder (<see cref="ChildProfile"/>) unless <c>isolateProfile</c> is false: only
/// the commands that must sign in as the person (a configured sync command, a missed scheduled run, the setup command) ask for that.
/// </summary>
public static class ShellRunner
{
    public static Task<ProcessResult> RunAsync(
        string commandLine,
        string workingDirectory,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string?>? environment = null,
        CancellationToken ct = default,
        IReadOnlyList<string>? passEnvironment = null,
        string? standardInput = null,
        bool isolateProfile = true,
        bool cleanEnvironment = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commandLine);
        return ProcessRunner.RunAsync(
            CreateStartInfo(commandLine, workingDirectory), timeout, environment, ct, cleanEnvironment, passEnvironment, standardInput, isolateProfile, containCommand: true);
    }

    /// <summary>A missed scheduled run is not stopped by a limit of its own: it is as long as a normal scheduled start.</summary>
    public static readonly TimeSpan MissedRunTimeout = Timeout.InfiniteTimeSpan;

    /// <summary>
    /// Starts a missed scheduled command (<c>schedule catch-up</c>): no time limit, the caller's own environment and the
    /// person's real profile. Cancelling <paramref name="ct"/> ends the command and its process tree.
    /// </summary>
    public static Task<ProcessResult> RunMissedAsync(string commandLine, string workingDirectory, CancellationToken ct)
        => RunAsync(commandLine, workingDirectory, MissedRunTimeout, null, ct, isolateProfile: false, cleanEnvironment: false);

    public static ProcessStartInfo CreateStartInfo(string commandLine, string workingDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            // /s with outer quotes: cmd removes exactly the outer pair and runs the rest as typed.
            return new ProcessStartInfo("cmd.exe")
            {
                Arguments = $"/d /s /c \"{commandLine}\"",
                WorkingDirectory = workingDirectory,
            };
        }

        var startInfo = new ProcessStartInfo("/bin/sh") { WorkingDirectory = workingDirectory };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(commandLine);
        return startInfo;
    }
}
