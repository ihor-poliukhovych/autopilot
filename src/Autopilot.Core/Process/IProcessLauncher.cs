namespace Autopilot.Core.Process;

/// <summary>One shell command the merge gate wants to run (a build or a test command).</summary>
public sealed record ShellLaunch(
    string CommandLine,
    string WorkingDirectory,
    TimeSpan? Timeout,
    IReadOnlyDictionary<string, string?>? Environment,
    IReadOnlyList<string>? PassEnvironment);

/// <summary>
/// Starts the gate's build and test commands. The default launcher runs them as the current user; the run-as
/// launcher (<c>sandbox.runAs</c>) runs them as another Windows account. Both start from the
/// <see cref="ChildEnvironment"/> allow-list.
/// </summary>
public interface IProcessLauncher
{
    Task<ProcessResult> RunShellAsync(ShellLaunch launch, CancellationToken ct);
}

/// <summary>Runs the command as the current user through <see cref="ShellRunner"/>, exactly as the gate always did.</summary>
public sealed class DefaultProcessLauncher : IProcessLauncher
{
    public static DefaultProcessLauncher Instance { get; } = new();

    public Task<ProcessResult> RunShellAsync(ShellLaunch launch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(launch);
        return ShellRunner.RunAsync(launch.CommandLine, launch.WorkingDirectory, launch.Timeout, launch.Environment, ct, launch.PassEnvironment);
    }
}
