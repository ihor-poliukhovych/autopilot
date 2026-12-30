using System.Diagnostics;
using SysProcess = System.Diagnostics.Process;
using System.Globalization;

namespace Autopilot.Core.Facts;

/// <summary>
/// The machine's CPU load, free memory and the other dotnet/testhost processes with the worktree, shortened command line and
/// parent of each (ADR 0333), as one text for a slow-step line. Each figure is read on its own and a failed read says
/// "unknown": this never throws.
/// </summary>
public static class MachineSnapshot
{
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

    private static string Processes() => DescribeProcesses(DotnetProcesses.Read());

    /// <summary>Each process with its worktree (or "worktree unknown"), shortened command line and parent; the first 20 only.</summary>
    internal static string DescribeProcesses(IReadOnlyList<ListedProcess> found)
    {
        if (found.Count == 0)
        {
            return "none";
        }

        return string.Join(", ", found.Take(20).Select(DotnetProcesses.Describe)) + (found.Count > 20 ? $" and {found.Count - 20} more" : string.Empty);
    }
}
