using System.ComponentModel;
using Autopilot.Core.Jobs;

namespace Autopilot.Core.Updates;

/// <summary>What one run of a program printed and how it ended.</summary>
public sealed record RunOutcome(int ExitCode, string Output);

/// <summary>Runs a program and waits for it. Tests use a fake so no real <c>dotnet</c> is started.</summary>
public interface IUpdateRunner
{
    Task<RunOutcome> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken ct);
}

/// <summary>The real runner. A program that cannot be started is an exit code of -1 with the reason as output.</summary>
public sealed class ProcessUpdateRunner : IUpdateRunner
{
    public async Task<RunOutcome> RunAsync(string file, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken ct)
    {
        try
        {
            var result = await Process.ProcessRunner.RunAsync(file, arguments, workingDirectory, TimeSpan.FromMinutes(20), null, ct).ConfigureAwait(false);
            return new RunOutcome(result.TimedOut ? -1 : result.ExitCode, result.Output);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return new RunOutcome(-1, $"{file} could not be started: {ex.Message}");
        }
    }
}

/// <summary>Where an update gets the new version from.</summary>
public enum UpdateSource
{
    /// <summary>The newest release on NuGet.org (<c>dotnet tool update --global Autopilot</c>). The default.</summary>
    Feed,

    /// <summary>The head of main in a clone: git pull, dotnet pack, dotnet tool update from the local package.</summary>
    Clone,
}

/// <summary>
/// Everything the update needs from outside. The defaults are the real feed, the real <c>dotnet</c> and the real
/// machine; tests replace the parts that use the network, start processes or depend on the operating system.
/// </summary>
public sealed class UpdateOptions
{
    /// <summary>The version that runs now. Null reads this assembly's.</summary>
    public AppVersion? Current { get; init; }

    public CommitFeedOptions Feed { get; init; } = new();

    /// <summary>Where the new version comes from. The package feed unless a person asks for the clone.</summary>
    public UpdateSource Source { get; init; } = UpdateSource.Feed;

    /// <summary>Where the newest release is looked up.</summary>
    public PackageFeedOptions Packages { get; init; } = new();

    /// <summary>The client for the feed and the downloads. Null makes one.</summary>
    public HttpClient? Http { get; init; }

    public IUpdateRunner Runner { get; init; } = new ProcessUpdateRunner();

    /// <summary>Starts the helper that finishes an update after this program exits. Null means a detached process.</summary>
    public IJobLauncher? Launcher { get; init; }

    /// <summary>Tells whether a process is alive (finds busy projects). Null asks the operating system.</summary>
    public Func<int, bool>? IsProcessAlive { get; init; }

    /// <summary>Finds other running Autopilot programs of this install before it is replaced. Null reads the process table.</summary>
    public IInstallProcessLister? Processes { get; init; }

    /// <summary>How long an update waits for other running Autopilot programs of this install to end before it gives up.</summary>
    public TimeSpan ProcessWait { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>How often the wait looks again.</summary>
    public TimeSpan ProcessPoll { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Sleeps between two looks. Null really waits; tests make it instant.</summary>
    public Func<TimeSpan, CancellationToken, Task>? Delay { get; init; }

    public Func<DateTimeOffset> Now { get; init; } = () => TimeProvider.System.GetUtcNow();

    /// <summary>The folder of global .NET tools. Null means the one of the person (.dotnet/tools).</summary>
    public string? ToolsFolder { get; init; }

    /// <summary>The program that runs now. Null reads the process.</summary>
    public string? ProcessPath { get; init; }

    /// <summary>
    /// True runs <c>dotnet tool update</c> from this process. False (the default on Windows, where a running tool's files
    /// are locked) writes a small script that waits for this program to exit and then does the update.
    /// </summary>
    public bool? RunsInPlace { get; init; }

    /// <summary>The process the helper script waits for. Null means this process.</summary>
    public int? OwnPid { get; init; }

    /// <summary>Folder for downloads, the log and the helper script. Null means <c>updates</c> in the workspace.</summary>
    public string? UpdatesFolder { get; init; }

    /// <summary>The clone this build came from (embedded at build time). Null reads the assembly metadata; tests set it.</summary>
    public string? BuiltFrom { get; init; }

    public string ToolsFolderOrDefault() => ToolsFolder ?? Path.Combine(
        Environment.GetEnvironmentVariable("DOTNET_CLI_HOME") is { Length: > 0 } home ? home : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".dotnet", "tools");
}
