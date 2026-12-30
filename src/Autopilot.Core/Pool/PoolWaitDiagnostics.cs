using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Autopilot.Core.Pool;

/// <summary>One process in the "top by memory" list of the pool log.</summary>
public sealed record ProcessUse(string Name, int Pid, long MemoryBytes, bool StartedByPool, double? CpuPercent = null, string? Worktree = null);

/// <summary>Lists the processes that use the most memory. Never throws: what cannot be read is left out.</summary>
public interface IProcessProbe
{
    IReadOnlyList<ProcessUse> Top(int count);

    /// <summary>The processes that use the most CPU now, with their worktree when it can be read. Defaults to <see cref="Top"/>.</summary>
    IReadOnlyList<ProcessUse> TopByCpu(int count) => Top(count);
}

/// <summary>The real probe. A process counts as started by the pool when it descends from the pool's own process.</summary>
public sealed class SystemProcessProbe : IProcessProbe
{
    public IReadOnlyList<ProcessUse> Top(int count)
    {
        try
        {
            var parents = ParentMap();
            var own = Environment.ProcessId;
            bool Owned(int pid)
            {
                for (var depth = 0; depth < 64 && parents.TryGetValue(pid, out var parent); depth++)
                {
                    if (parent == own)
                    {
                        return true;
                    }

                    pid = parent;
                }

                return false;
            }

            var found = new List<ProcessUse>();
            foreach (var process in System.Diagnostics.Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        found.Add(new ProcessUse(process.ProcessName, process.Id, process.WorkingSet64, Owned(process.Id)));
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                    {
                        // The process ended or may not be read.
                    }
                }
            }

            return [.. found.OrderByDescending(p => p.MemoryBytes).Take(count)];
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or PlatformNotSupportedException)
        {
            return [];
        }
    }

    public IReadOnlyList<ProcessUse> TopByCpu(int count)
    {
        try
        {
            var first = CpuTimes();
            var started = System.Diagnostics.Stopwatch.StartNew();
            Thread.Sleep(300);
            var second = CpuTimes();
            var seconds = Math.Max(started.Elapsed.TotalSeconds, 0.001);
            var known = Top(int.MaxValue).ToDictionary(p => p.Pid);
            return [.. second
                .Where(kv => first.ContainsKey(kv.Key) && known.ContainsKey(kv.Key))
                .Select(kv => known[kv.Key] with
                {
                    CpuPercent = Math.Max(0, (kv.Value - first[kv.Key]) / seconds * 100 / Environment.ProcessorCount),
                    Worktree = WorktreeOf(kv.Key),
                })
                .OrderByDescending(p => p.CpuPercent)
                .Take(count)];
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or PlatformNotSupportedException or IOException)
        {
            return [];
        }
    }

    private static Dictionary<int, double> CpuTimes()
    {
        var times = new Dictionary<int, double>();
        foreach (var process in System.Diagnostics.Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    times[process.Id] = process.TotalProcessorTime.TotalSeconds;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // The process ended or may not be read.
                }
            }
        }

        return times;
    }

    // The worktree is the folder under ".../worktrees/<project>/<task>" a process runs in. Only Linux exposes the folder cheaply.
    private static string? WorktreeOf(int pid)
    {
        try
        {
            if (!OperatingSystem.IsLinux())
            {
                return null;
            }

            var cwd = new FileInfo($"/proc/{pid}/cwd").LinkTarget;
            return cwd is null ? null : PoolWaitDiagnostics.WorktreeOfFolder(cwd);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Dictionary<int, int> ParentMap()
    {
        var map = new Dictionary<int, int>();
        try
        {
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var snapshot = CreateToolhelp32Snapshot(2, 0);
                if (snapshot == new IntPtr(-1))
                {
                    return map;
                }

                try
                {
                    var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
                    for (var ok = Process32First(snapshot, ref entry); ok; ok = Process32Next(snapshot, ref entry))
                    {
                        map[(int)entry.ProcessId] = (int)entry.ParentProcessId;
                    }
                }
                finally
                {
                    CloseHandle(snapshot);
                }
            }
            else
            {
                var start = new System.Diagnostics.ProcessStartInfo("ps", "-A -o pid=,ppid=") { RedirectStandardOutput = true, UseShellExecute = false };
                using var ps = Autopilot.Core.Process.ProcessStarter.Start(start);
                var text = ps?.StandardOutput.ReadToEnd() ?? string.Empty;
                ps?.WaitForExit(2000);
                foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 2 && int.TryParse(parts[0], CultureInfo.InvariantCulture, out var pid) && int.TryParse(parts[1], CultureInfo.InvariantCulture, out var ppid))
                    {
                        map[pid] = ppid;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            // Nothing is marked as started by the pool.
        }

        return map;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}

/// <summary>The words of the memory log line, the wait time in <c>pool status</c> and the run-folder wait record.</summary>
public static class PoolWaitDiagnostics
{
    /// <summary>The file in a task's run folder that lists the waits between its rounds, one JSON object per line.</summary>
    public const string WaitFile = "waits.jsonl";

    /// <summary>The pool log line when memory first holds a task back.</summary>
    public static string MemoryLine(DateTimeOffset at, string taskId, double memoryPercent, int limitPercent, IReadOnlyList<ProcessUse> top)
    {
        var list = top.Count == 0
            ? "none could be read"
            : string.Join("; ", top.Select(p => string.Create(CultureInfo.InvariantCulture,
                $"{p.Name} (pid {p.Pid}, {p.MemoryBytes / 1048576} MB, {(p.StartedByPool ? "started by the pool" : "not started by the pool")})")));
        return string.Create(CultureInfo.InvariantCulture,
            $"{at:yyyy-MM-dd HH:mm:ss}Z memory wait: task {taskId} is held back, memory used {memoryPercent:0}%, limit {limitPercent}%. Top processes by memory: {list}");
    }

    /// <summary>The CPU limit is judged over the readings of this long.</summary>
    public static readonly TimeSpan CpuWindow = TimeSpan.FromSeconds(45);

    /// <summary>The pool log line when the CPU average first holds a task back.</summary>
    public static string CpuLine(DateTimeOffset at, string taskId, double cpuPercent, int limitPercent, IReadOnlyList<ProcessUse> top)
    {
        var list = top.Count == 0
            ? "none could be read"
            : string.Join("; ", top.Select(p => string.Create(CultureInfo.InvariantCulture,
                $"{p.Name} (pid {p.Pid}, {p.CpuPercent ?? 0:0}% CPU, {(p.Worktree is { } w ? "worktree " + w : p.StartedByPool ? "started by the pool" : "outside the pool")})")));
        return string.Create(CultureInfo.InvariantCulture,
            $"{at:yyyy-MM-dd HH:mm:ss}Z cpu wait: task {taskId} is held back, CPU averaged {cpuPercent:0}% over {(int)CpuWindow.TotalSeconds} s, limit {limitPercent}%. Top processes by CPU: {list}");
    }

    /// <summary>The task folder name when <paramref name="folder"/> is inside a "worktrees/&lt;project&gt;/&lt;task&gt;" folder, else null.</summary>
    public static string? WorktreeOfFolder(string folder)
    {
        var parts = folder.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        var at = Array.LastIndexOf(parts, "worktrees");
        return at >= 0 && at + 2 < parts.Length ? parts[at + 2] : null;
    }

    /// <summary>"waited 12 min" for a task that is held back since <paramref name="since"/>.</summary>
    public static string Waited(DateTimeOffset since, DateTimeOffset now)
    {
        var span = now - since;
        return span < TimeSpan.Zero ? "waited 0 min" : string.Create(CultureInfo.InvariantCulture, $"waited {(int)Math.Floor(span.TotalMinutes)} min");
    }

    /// <summary>memory, usage-limit, serial-path, master-decision or other, from the wait text.</summary>
    public static string Classify(string reason)
    {
        if (reason.Contains("memory is over", StringComparison.Ordinal))
        {
            return "memory";
        }

        if (reason.StartsWith(PoolDecisionLimit.WaitPrefix, StringComparison.Ordinal))
        {
            return "master-decision";
        }

        if (reason.StartsWith("shares files with", StringComparison.Ordinal))
        {
            return "serial-path";
        }

        if (reason.Contains("usage limit", StringComparison.OrdinalIgnoreCase))
        {
            return "usage-limit";
        }

        return reason.Contains("CPU is over", StringComparison.Ordinal) ? "cpu" : "other";
    }

    /// <summary>Adds one wait to the task's run folder. A folder that cannot be written is skipped: the record only explains a gap.</summary>
    public static void Record(string runFolder, string reason, DateTimeOffset started, DateTimeOffset ended)
    {
        try
        {
            Directory.CreateDirectory(runFolder);
            var line = JsonSerializer.Serialize(new { reason = Classify(reason), detail = reason, started, ended });
            File.AppendAllText(Path.Combine(runFolder, WaitFile), line + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only a help for the next look.
        }
    }
}
