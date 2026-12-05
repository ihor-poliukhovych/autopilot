namespace Autopilot.Core.Pool;

/// <summary>
/// Tells a passing lock apart from other errors of a task (task 745): a file or folder another process holds open (a
/// Windows sharing or lock violation), or a git lock file that is still there. Such an error is gone after a while, so
/// the pool tries the same task again after a pause instead of using one of its retries.
/// </summary>
public static class TransientLocks
{
    // ERROR_SHARING_VIOLATION and ERROR_LOCK_VIOLATION, the low word of the HRESULT of an IOException on Windows.
    private const int SharingViolation = 32;
    private const int LockViolation = 33;

    private static readonly string[] Words =
    [
        "being used by another process",
        "in use by another process",
        "index.lock",
        ".lock': file exists",
        "another git process seems to be running",
    ];

    /// <summary>Whether the error is a held file or a held git lock.</summary>
    public static bool Is(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            if (current is IOException io && (io.HResult & 0xFFFF) is SharingViolation or LockViolation)
            {
                return true;
            }

            if (IsText(current.Message))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether an error message says a file or a git lock is held.</summary>
    public static bool IsText(string? message) =>
        message is not null && Words.Any(w => message.Contains(w, StringComparison.OrdinalIgnoreCase));
}
