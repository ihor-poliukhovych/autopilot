using System.Collections.Concurrent;

namespace Autopilot.Core.Workspace;

/// <summary>
/// Keeps a folder private to its owner (Unix mode 0700) outside Windows (ADR 0322).
/// A failure to change the mode is a warning, once for each process and path, never an error.
/// </summary>
public static class PrivateFolder
{
    public const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private static readonly ConcurrentDictionary<string, bool> Warned = new(StringComparer.Ordinal);

    // Set by a test for its own async flow, so tests that run side by side do not see each other's hooks.
    private static readonly AsyncLocal<(Action<string> Warn, Action<string, UnixFileMode> SetMode)?> Hooks = new();

    internal static IDisposable UseHooks(Action<string> warn, Action<string, UnixFileMode> setMode)
    {
        Hooks.Value = (warn, setMode);
        return new Reset();
    }

    private sealed class Reset : IDisposable
    {
        public void Dispose() => Hooks.Value = null;
    }

    /// <summary>Sets the folder to 0700 when it is not already. Does nothing on Windows or when the folder is missing.</summary>
    public static void Ensure(string path)
    {
        var hooks = Hooks.Value;
        Ensure(path, hooks?.Warn ?? (message => Console.Error.WriteLine(message)), hooks?.SetMode ?? SetMode);
    }

    private static void SetMode(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, mode);
        }
    }

    /// <summary>Same as <see cref="Ensure(string)"/> with the warning sink and the chmod call given.</summary>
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
            if (!Warned.TryAdd(Path.GetFullPath(path), true))
            {
                return;
            }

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
