using System.Globalization;

namespace Autopilot.Core.Pool;

/// <summary>
/// Tells a stop by Windows apart from a failure of the task (ADR 0070): when the host kills or starves child processes,
/// git and Claude Code end with STATUS_DLL_INIT_FAILED (0xC0000142) or STATUS_CONTROL_C_EXIT (0xC000013A).
/// </summary>
public static class HostFailures
{
    public const int DllInitFailed = unchecked((int)0xC0000142);
    public const int ControlCExit = unchecked((int)0xC000013A);

    /// <summary>The start of the pool's pause reason when several slots hit a host failure.</summary>
    public const string PauseReason = "Host failure: Windows stopped the child processes";

    /// <summary>The start of the reason when an agent was killed from outside (SIGKILL) and Autopilot did not end it (ADR 0309).</summary>
    public const string KillPauseReason = "Host failure: an agent was killed from outside (SIGKILL)";

    /// <summary>The reason text that starts every host-failure pause or park, whatever the cause.</summary>
    public static bool IsReason(string? reason) =>
        reason is not null && reason.StartsWith("Host failure:", StringComparison.Ordinal);

    /// <summary>The start of the pause or park reason for this failure: it names the SIGKILL when that was the cause.</summary>
    public static string ReasonStart(string? message) => AgentKill.IsOutside(message) ? KillPauseReason : PauseReason;

    // "exit code N" is how GitClient words it, "exited with code N" how the Claude Code parser does.
    private static readonly string[] Words =
    [
        AgentKill.OutsideMarker,
        .. new[] { DllInitFailed, ControlCExit }.SelectMany(code => new[]
        {
            "exit code " + code.ToString(CultureInfo.InvariantCulture),
            "exited with code " + code.ToString(CultureInfo.InvariantCulture),
        }),
    ];

    public static bool IsExitCode(int exitCode) => exitCode is DllInitFailed or ControlCExit;

    /// <summary>Whether the error, or one inside it, names one of the two exit codes.</summary>
    public static bool Is(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (IsText(current.Message))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsText(string? message) =>
        message is not null && Words.Any(w => message.Contains(w, StringComparison.OrdinalIgnoreCase));
}

/// <summary>A run or a helper ended in a result, not an exception, that names a host failure.</summary>
internal sealed class HostFailureException(string message) : Exception(message);

/// <summary>A usage limit or a lost login took one sign-in out and another one can run the task: the pool starts the same task again (ADR 0074).</summary>
internal sealed class SignInRetryException(string message) : Exception(message);
