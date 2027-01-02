using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Autopilot.TestSupport;

/// <summary>
/// Names and deletes the temporary folders of test hosts. A name carries the process id of its host, which shows a
/// person whose folder it is. Whether the host still runs is decided by a lock (<see cref="OwnedHostFolder"/>); only the
/// folders of older builds, which have no lock, are still judged by the process id.
/// </summary>
public static partial class HostFolders
{
    /// <summary>A folder name for this test host: <c>&lt;prefix&gt;&lt;process id&gt;-&lt;random&gt;</c>.</summary>
    public static string NewName(string prefix) =>
        $"{prefix}{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..8]}";

    /// <summary>
    /// Whether <see cref="NewName"/> can have made this name. A cleaner deletes nothing else: a person or another program
    /// may have a folder with the same first letters in the same place.
    /// </summary>
    public static bool IsHostName(string name, string prefix) =>
        name.StartsWith(prefix, StringComparison.Ordinal) && HostPart().IsMatch(name[prefix.Length..]);

    [GeneratedRegex(@"\A[0-9]+-[0-9a-f]{8}\z", RegexOptions.CultureInvariant)]
    private static partial Regex HostPart();

    /// <summary>
    /// Deletes the folders under <paramref name="parent"/> with a name of <see cref="NewName"/> whose process has ended.
    /// Folders of running processes and all other names are left alone, and so is everything when
    /// <paramref name="parent"/> is a link, because it then leads to a place that is not the temp folder. Never throws.
    /// </summary>
    public static int DeleteEnded(string parent, string prefix, Func<int, bool>? isRunning = null)
    {
        isRunning ??= IsRunning;
        var deleted = 0;
        try
        {
            if (!Directory.Exists(parent) || IsLink(parent))
            {
                return 0;
            }

            foreach (var folder in Directory.EnumerateDirectories(parent, prefix + "*"))
            {
                var name = Path.GetFileName(folder);
                if (!IsHostName(name, prefix) || IsLink(folder)
                    || !int.TryParse(name[prefix.Length..name.LastIndexOf('-')], NumberStyles.None, CultureInfo.InvariantCulture, out var processId)
                    || isRunning(processId))
                {
                    continue;
                }

                if (TryDelete(folder))
                {
                    deleted++;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another host is cleaning up at the same moment; what is left goes next time.
        }

        return deleted;
    }

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // A process this user may not look at is running; keep its folder.
            return true;
        }
    }

    /// <summary>
    /// Deletes a folder with everything in it. A link in it is deleted, never followed. False, and never an exception,
    /// when something could not be deleted.
    /// </summary>
    public static bool TryDelete(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Something in it refuses to go; the second try below comes after the permissions are opened.
        }

        if (!Directory.Exists(folder)) return true;

        try
        {
            OpenPermissions(new DirectoryInfo(folder));
            Directory.Delete(folder, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A folder that vanishes between two steps has no valid permissions, which .NET reports as a bad argument.
            return !Directory.Exists(folder);
        }
    }

    /// <summary>Whether the path itself is a symbolic link or a Windows junction.</summary>
    public static bool IsLink(string path) =>
        new DirectoryInfo(Path.TrimEndingDirectorySeparator(path)).Attributes.HasFlag(FileAttributes.ReparsePoint);

    /// <summary>
    /// Windows does not delete a read-only file (git writes its objects so), and Linux deletes nothing from a folder that
    /// its owner may not write. Goes into no link: behind it are files that do not belong to the test.
    /// </summary>
    private static void OpenPermissions(DirectoryInfo folder)
    {
        if (!OperatingSystem.IsWindows())
        {
            folder.UnixFileMode |= UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        }

        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;

            if (entry is DirectoryInfo inner)
            {
                OpenPermissions(inner);
            }
            else if (OperatingSystem.IsWindows())
            {
                entry.Attributes = FileAttributes.Normal;
            }
        }
    }
}
