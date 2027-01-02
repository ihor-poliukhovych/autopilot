using Autopilot.Core.Process;

namespace Autopilot.Core.Git;

/// <summary>
/// Raised when a worktree folder stays held by another process (a leftover build server, MSBuild node or test host)
/// after every retry. It is a problem of the machine, not of the task: the message carries
/// <see cref="Marker"/>, which <c>InfrastructureErrors</c> recognises.
/// </summary>
public sealed class LockedFolderException(string message, Exception inner) : IOException(message, inner)
{
    /// <summary>Text in the message that marks the failure as a host problem.</summary>
    public const string Marker = "is held by another process";
}

/// <summary>
/// How the file operations on a worktree folder cope with a lock: shut the dotnet build servers down (best effort,
/// bounded), then retry the operation a few times with a growing pause. The pause and the shutdown are injected so
/// that tests neither sleep nor start a process.
/// </summary>
public sealed class LockedFolderRetry
{
    /// <summary>How long <c>dotnet build-server shutdown</c> may take before it is given up.</summary>
    public static readonly TimeSpan ShutdownLimit = TimeSpan.FromSeconds(30);

    /// <summary>Total tries of one operation (the first one included).</summary>
    public int Attempts { get; init; } = 8;

    /// <summary>The pause before try <c>attempt + 1</c>; the default grows by half a second per try.</summary>
    public Func<int, CancellationToken, Task> Delay { get; init; } = (attempt, ct) => Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), ct);

    /// <summary>Stops the build servers that may hold the folder. Gets the folder to run from (never the locked one).</summary>
    public Func<string, CancellationToken, Task> ShutdownBuildServers { get; init; } = DotnetBuildServerShutdown;

    /// <summary>The policy the product uses.</summary>
    public static LockedFolderRetry Default { get; } = new();

    /// <summary>True when git reported a file it could not remove or replace because another process holds it.</summary>
    public static bool LooksLocked(string gitError) =>
        gitError.Contains("unlink", StringComparison.OrdinalIgnoreCase) || gitError.Contains("used by another process", StringComparison.OrdinalIgnoreCase) || gitError.Contains("Permission denied", StringComparison.OrdinalIgnoreCase);

    /// <summary>True for the exceptions a file held by another process gives.</summary>
    public static bool IsLock(Exception ex) => ex is IOException and not DirectoryNotFoundException and not FileNotFoundException or UnauthorizedAccessException;

    /// <summary>
    /// Like <see cref="IsLock"/>, without a refusal for lack of rights (<see cref="UnauthorizedAccessException"/>) where that is
    /// known to be no lock: no retry helps it. On Windows a file in use, such as a loaded DLL, gives the same error, so it counts there.
    /// </summary>
    public static bool IsHeldFile(Exception ex) => IsHeldFile(ex, OperatingSystem.IsWindows());

    internal static bool IsHeldFile(Exception ex, bool windows) => IsLock(ex) && (windows || ex is not UnauthorizedAccessException);

    /// <summary>The same rule for git's error text: git says "Permission denied" for both, and only on Windows it can be a file in use.</summary>
    public static bool LooksHeld(string gitError) => LooksHeld(gitError, OperatingSystem.IsWindows());

    internal static bool LooksHeld(string gitError, bool windows) =>
        LooksLocked(gitError) && (windows || !gitError.Contains("Permission denied", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Runs <paramref name="operation"/>. When it throws a lock error, shuts the build servers down once, waits and tries again.
    /// After the last try the error becomes a <see cref="LockedFolderException"/> naming <paramref name="folder"/>.
    /// <paramref name="isLock"/> says which errors count as a lock; the default is <see cref="IsLock"/>.
    /// </summary>
    public async Task RunAsync(string folder, string runFrom, Func<Task> operation, CancellationToken ct = default, Func<Exception, bool>? isLock = null)
    {
        isLock ??= IsLock;
        var shutDown = false;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await operation().ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (isLock(ex) && ex is not LockedFolderException)
            {
                if (attempt >= Attempts)
                {
                    throw new LockedFolderException(
                        $"The folder {folder} {LockedFolderException.Marker} (a leftover dotnet build server, MSBuild node or test host) and could not be changed after {attempt} tries: {ex.Message} Nothing of the task is lost: its branch is kept. Try again later or end the process that holds the folder.",
                        ex);
                }

                if (!shutDown)
                {
                    shutDown = true;
                    await ShutdownQuietlyAsync(runFrom, ct).ConfigureAwait(false);
                }

                await Delay(attempt, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Best effort: a shutdown that fails or hangs never fails the caller.</summary>
    public async Task ShutdownQuietlyAsync(string runFrom, CancellationToken ct = default)
    {
        try
        {
            await ShutdownBuildServers(runFrom, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The servers may be gone already or dotnet may be missing; the retry decides.
        }
    }

    private static async Task DotnetBuildServerShutdown(string runFrom, CancellationToken ct)
    {
        if (!Directory.Exists(runFrom))
        {
            return;
        }

        await ProcessRunner.RunAsync("dotnet", ["build-server", "shutdown"], runFrom, ShutdownLimit, null, ct).ConfigureAwait(false);
    }
}
