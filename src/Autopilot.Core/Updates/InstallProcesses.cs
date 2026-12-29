using System.ComponentModel;
using System.Globalization;

namespace Autopilot.Core.Updates;

/// <summary>Another running program that holds files of the installed Autopilot (the tool store), so an install could fail on it.</summary>
public sealed record InstallProcess(int Pid, string CommandLine, DateTimeOffset? Started)
{
    /// <summary>One line for the log and the message: process id, start time, command line.</summary>
    public string Describe() => $"process {Pid}" + (Started is { } at ? $", started {at.ToUniversalTime():yyyy-MM-dd HH:mm:ss} UTC" : string.Empty) + $": {CommandLine}";
}

/// <summary>Finds the running programs that run from the installed Autopilot. Tests use a fake so no real process is looked at.</summary>
public interface IInstallProcessLister
{
    Task<IReadOnlyList<InstallProcess>> ListAsync(string toolsFolder, CancellationToken ct);
}

/// <summary>The real lister: reads the process table (the command lines through PowerShell on Windows, <c>/proc</c> elsewhere).</summary>
public sealed class SystemInstallProcessLister : IInstallProcessLister
{
    public async Task<IReadOnlyList<InstallProcess>> ListAsync(string toolsFolder, CancellationToken ct)
    {
        try
        {
            if (!Directory.Exists(Path.Combine(toolsFolder, ".store", "autopilot")))
            {
                // Nothing of Autopilot is installed there, so nothing can hold its files.
                return [];
            }

            var all = OperatingSystem.IsWindows() ? await ListWindowsAsync(ct).ConfigureAwait(false) : ListUnix();
            return [.. all.Where(p => RunsFromInstall(p.CommandLine, toolsFolder))];
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            // A process table that cannot be read must not stop an update; the install itself reports a lock.
            return [];
        }
    }

    /// <summary>
    /// True when a command line starts a program of the install: the tool's shim (<c>tools/autopilot</c>) or any file of the
    /// tool store of the package (<c>tools/.store/autopilot</c>), which is where the test hosts and the dotnet host of a run load from.
    /// </summary>
    public static bool RunsFromInstall(string commandLine, string toolsFolder)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var text = Normalize(commandLine);
        var tools = Normalize(Path.GetFullPath(toolsFolder)).TrimEnd('/');
        if (text.Contains(tools + "/.store/autopilot/", comparison))
        {
            return true;
        }

        var shim = tools + "/autopilot";
        for (var at = text.IndexOf(shim, comparison); at >= 0; at = text.IndexOf(shim, at + 1, comparison))
        {
            var end = at + shim.Length;
            if (end >= text.Length || text[end] is '.' or ' ' or '"')
            {
                return true;
            }
        }

        return false;
    }

    private static string Normalize(string path) => path.Replace('\\', '/');

    private static async Task<IReadOnlyList<InstallProcess>> ListWindowsAsync(CancellationToken ct)
    {
        const string script = "Get-CimInstance Win32_Process | ForEach-Object { $s = ''; if ($_.CreationDate) { $s = $_.CreationDate.ToUniversalTime().ToString('o') }; '{0}|{1}|{2}' -f $_.ProcessId, $s, ($_.CommandLine -replace '[\\r\\n]+', ' ') }";
        var run = await Process.ProcessRunner.RunAsync("powershell", ["-NoProfile", "-NonInteractive", "-Command", script], Environment.CurrentDirectory, TimeSpan.FromSeconds(30), null, ct).ConfigureAwait(false);
        return run.ExitCode == 0 ? Parse(run.Output) : [];
    }

    /// <summary>Reads lines of <c>pid|start time|command line</c>.</summary>
    public static IReadOnlyList<InstallProcess> Parse(string output)
    {
        var found = new List<InstallProcess>();
        foreach (var line in output.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('|', 3);
            if (parts.Length == 3 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && parts[2].Trim().Length > 0)
            {
                DateTimeOffset? started = DateTimeOffset.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;
                found.Add(new InstallProcess(pid, parts[2].Trim(), started));
            }
        }

        return found;
    }

    private static IReadOnlyList<InstallProcess> ListUnix()
    {
        var found = new List<InstallProcess>();
        if (!Directory.Exists("/proc"))
        {
            return found;
        }

        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
            {
                continue;
            }

            try
            {
                var line = File.ReadAllText(Path.Combine(dir, "cmdline")).Replace('\0', ' ').Trim();
                if (line.Length > 0)
                {
                    DateTimeOffset? started = null;
                    try
                    {
                        started = new DateTimeOffset(System.Diagnostics.Process.GetProcessById(pid).StartTime);
                    }
                    catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException)
                    {
                        // The process ended or is not ours to read: it is listed without a start time.
                    }

                    found.Add(new InstallProcess(pid, line, started));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A process that ended while its entry was read, or one we may not read, is not an install process.
            }
        }

        return found;
    }
}
