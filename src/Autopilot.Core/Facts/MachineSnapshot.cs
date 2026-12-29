using System.Diagnostics;
using SysProcess = System.Diagnostics.Process;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Facts;

/// <summary>
/// The machine's CPU load, free memory and the other dotnet/testhost processes with the worktree each belongs to, as one text for
/// a slow-step line. Each figure is read on its own and a failed read says "unknown": this never throws.
/// </summary>
public static partial class MachineSnapshot
{
    private static readonly TimeSpan ProcessListLimit = TimeSpan.FromSeconds(5);

    public static string Describe() =>
        $"cpu load {Safe(CpuLoad)}, free memory {Safe(FreeMemory)}, other dotnet/testhost processes: {Safe(Processes)}";

    private static string Safe(Func<string> read)
    {
        try { return read(); }
        catch (Exception) { return "unknown"; }
    }

    private static string CpuLoad()
    {
        if (OperatingSystem.IsLinux() && File.Exists("/proc/loadavg"))
        {
            var first = File.ReadAllText("/proc/loadavg").Split(' ')[0];
            return $"{first} (1 min average, {Environment.ProcessorCount} cores)";
        }

        // Elsewhere: the CPU time all processes used in a short sample, against the time and the cores.
        var before = CpuTimes();
        var started = Stopwatch.GetTimestamp();
        Thread.Sleep(250);
        var after = CpuTimes();
        var elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
        var used = after.Where(p => before.ContainsKey(p.Key)).Sum(p => p.Value - before[p.Key]);
        var percent = Math.Clamp(used / (elapsed * Environment.ProcessorCount) * 100, 0, 100);
        return string.Create(CultureInfo.InvariantCulture, $"{percent:0}% ({Environment.ProcessorCount} cores)");
    }

    private static Dictionary<int, double> CpuTimes()
    {
        var times = new Dictionary<int, double>();
        foreach (var p in SysProcess.GetProcesses())
        {
            using (p)
            {
                try { times[p.Id] = p.TotalProcessorTime.TotalSeconds; }
                catch (Exception) { /* A process that ended or refuses access has no CPU time to count. */ }
            }
        }

        return times;
    }

    private static string FreeMemory()
    {
        var info = GC.GetGCMemoryInfo();
        var total = info.TotalAvailableMemoryBytes;
        var free = total - info.MemoryLoadBytes;
        if (total <= 0 || free < 0)
        {
            return "unknown";
        }

        return string.Create(CultureInfo.InvariantCulture, $"{free / 1073741824.0:0.0} GB of {total / 1073741824.0:0.0} GB");
    }

    private static string Processes()
    {
        var own = Environment.ProcessId;
        var found = new List<string>();
        foreach (var name in new[] { "dotnet", "testhost" })
        {
            foreach (var p in SysProcess.GetProcessesByName(name))
            {
                using (p)
                {
                    if (p.Id != own)
                    {
                        found.Add($"{name} {p.Id}");
                    }
                }
            }
        }

        if (found.Count == 0)
        {
            return "none";
        }

        var where = WorktreesOf();
        var parts = found.Take(20).Select(f => where.TryGetValue(int.Parse(f[(f.IndexOf(' ') + 1)..], CultureInfo.InvariantCulture), out var w) ? $"{f} ({w})" : $"{f} (worktree unknown)");
        return string.Join(", ", parts) + (found.Count > 20 ? $" and {found.Count - 20} more" : string.Empty);
    }

    /// <summary>The worktree of each dotnet/testhost process, read from its command line; empty when that cannot be read.</summary>
    private static Dictionary<int, string> WorktreesOf()
    {
        var result = new Dictionary<int, string>();
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                return result;
            }

            var info = new ProcessStartInfo("powershell", "-NoProfile -NonInteractive -Command \"Get-CimInstance Win32_Process -Filter \\\"Name='dotnet.exe' OR Name='testhost.exe'\\\" | ForEach-Object { '' + $_.ProcessId + '|' + $_.CommandLine }\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Autopilot.Core.Process.ProcessStarter.Start(info);
            if (process is null)
            {
                return result;
            }

            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(ProcessListLimit))
            {
                try { process.Kill(true); } catch (Exception) { /* It may have ended already; the list stays empty either way. */ }
                return result;
            }

            foreach (var line in output.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var bar = line.IndexOf('|', StringComparison.Ordinal);
                if (bar > 0 && int.TryParse(line[..bar], NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
                {
                    var match = WorktreePath().Match(line[(bar + 1)..]);
                    if (match.Success)
                    {
                        result[pid] = match.Value;
                    }
                }
            }
        }
        catch (Exception)
        {
            // The worktree is only a hint in a diagnostic line; the caller prints "worktree unknown".
        }

        return result;
    }

    [GeneratedRegex(@"worktrees[\\/][^\\/\s""]+[\\/][^\\/\s""]+")]
    private static partial Regex WorktreePath();
}
