using System.Diagnostics;
using System.Globalization;

namespace Autopilot.Core.Facts;

// The Windows and macOS readers of the process table; the Linux one reads /proc and sits with the rest.
public static partial class DotnetProcesses
{
    private static Dictionary<int, Entry> ReadCim()
    {
        var result = new Dictionary<int, Entry>();
        // Every process gives its parent and name (the owner of a tree is told from its ancestors); only dotnet and testhost give their
        // owner and command line.
        const string Script = "Get-CimInstance Win32_Process | ForEach-Object { $o = ''; $c = ''; "
            + "if ($_.Name -eq 'dotnet.exe' -or $_.Name -eq 'testhost.exe') { $o = (Invoke-CimMethod -InputObject $_ -MethodName GetOwner).User; $c = $_.CommandLine }; "
            + "'' + $_.ProcessId + '|' + $_.ParentProcessId + '|' + $_.Name + '|' + $o + '|' + $c }";
        var output = RunForOutput(new ProcessStartInfo("powershell", "-NoProfile -NonInteractive -Command \"" + Script + "\""));
        if (output is null)
        {
            return result;
        }

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.TrimEnd('\r').Split('|', 5);
            if (parts.Length == 5 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
            {
                int? parent = int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var pp) ? pp : null;
                var name = parts[2].EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? parts[2][..^4] : parts[2];
                var mine = parts[3].Length > 0 && string.Equals(parts[3], Environment.UserName, StringComparison.OrdinalIgnoreCase);
                var command = parts[4].Length == 0 ? null : parts[4];
                result[pid] = new Entry(pid, parent, name, mine ? command : null, null, mine ? WorktreeOf(command) : null, mine);
            }
        }

        return result;
    }

    private static Dictionary<int, Entry> ReadPs()
    {
        var result = new Dictionary<int, Entry>();
        var output = RunForOutput(new ProcessStartInfo("/bin/ps", "-A -o pid=,ppid=,user=,comm="));
        if (output is null)
        {
            return result;
        }

        var full = new Dictionary<int, string>();
        foreach (var line in (RunForOutput(new ProcessStartInfo("/bin/ps", "-A -o pid=,args=")) ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            {
                full[id] = parts[1];
            }
        }

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split(' ', 4, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 4 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parent))
            {
                var mine = string.Equals(parts[2], Environment.UserName, StringComparison.Ordinal);
                full.TryGetValue(pid, out var command);
                result[pid] = new Entry(pid, parent, FileNameOf(parts[3]), mine ? command : null, null, mine ? WorktreeOf(command) : null, mine);
            }
        }

        return result;
    }

    /// <summary>The standard output of a short helper process, or null when it did not end in time.</summary>
    private static string? RunForOutput(ProcessStartInfo info)
    {
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        using var process = Autopilot.Core.Process.ProcessStarter.Start(info);
        if (process is null)
        {
            return null;
        }

        var output = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(ListLimit))
        {
            try { process.Kill(true); } catch (Exception) { /* It may have ended already; the list stays empty either way. */ }
            return null;
        }

        return output.Result;
    }
}
