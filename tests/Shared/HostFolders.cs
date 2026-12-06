using System.Diagnostics;

namespace Autopilot.TestSupport;

/// <summary>
/// Temporary folders that one test host builds once and shares between its tests (the template repositories, the
/// Node harness folder). The test runner ends a test host without running its exit handlers, so a host cannot delete
/// its own folder. Instead each folder name carries the host's process id, and the next host to start deletes the
/// folders of hosts that are no longer running.
/// </summary>
public static class HostFolders
{
    /// <summary>A folder name for this test host: <c>&lt;prefix&gt;&lt;process id&gt;-&lt;random&gt;</c>.</summary>
    public static string NewName(string prefix) =>
        $"{prefix}{Environment.ProcessId}-{Guid.NewGuid().ToString("N")[..8]}";

    /// <summary>
    /// Deletes the folders under <paramref name="parent"/> named <c>&lt;prefix&gt;&lt;process id&gt;-...</c> whose process
    /// has ended. Folders of running processes and names without a process id are left alone. Never throws.
    /// </summary>
    public static int DeleteEnded(string parent, string prefix, Func<int, bool>? isRunning = null)
    {
        isRunning ??= IsRunning;
        var deleted = 0;
        try
        {
            if (!Directory.Exists(parent))
            {
                return 0;
            }

            foreach (var folder in Directory.EnumerateDirectories(parent, prefix + "*"))
            {
                var rest = Path.GetFileName(folder)[prefix.Length..];
                var dash = rest.IndexOf('-');
                if (dash <= 0 || !int.TryParse(rest[..dash], out var processId) || isRunning(processId))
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

    private static bool TryDelete(string folder)
    {
        try
        {
            // Git writes its objects read-only, and Windows does not delete a read-only file.
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(folder, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
