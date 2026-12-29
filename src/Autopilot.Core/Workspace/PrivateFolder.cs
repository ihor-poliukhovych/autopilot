namespace Autopilot.Core.Workspace;

/// <summary>
/// Keeps a folder private to its owner (Unix mode 0700) outside Windows (ADR: workspace and worktree folders are private).
/// A failure to change the mode is a warning, never an error.
/// </summary>
public static class PrivateFolder
{
    public const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>Sets the folder to 0700 when it is not already. Does nothing on Windows or when the folder is missing.</summary>
    public static void Ensure(string path) =>
        Ensure(path, message => Console.Error.WriteLine(message), SetMode);

    private static void SetMode(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, mode);
        }
    }

    /// <summary>Same as <see cref="Ensure(string)"/> with the warning sink and the chmod call given (tests).</summary>
    public static void Ensure(string path, Action<string> warn, Action<string, UnixFileMode> setMode)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (!Directory.Exists(path) || File.GetUnixFileMode(path) == OwnerOnly)
            {
                return;
            }

            setMode(path, OwnerOnly);
        }
        catch (Exception ex)
        {
            try
            {
                warn($"warning: could not make '{path}' private to its owner (mode 0700): {ex.Message}");
            }
            catch (Exception)
            {
                // A warning that cannot be written must not stop the command either.
            }
        }
    }
}
