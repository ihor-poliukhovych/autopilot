using System.Globalization;
using System.Runtime.InteropServices;

namespace Autopilot.Core.Pool;

/// <summary>How busy the machine is, in percent (0 to 100). A value is null when it cannot be read.</summary>
public readonly record struct MachineLoadReading(double? CpuPercent, double? MemoryPercent);

/// <summary>Reads the load of the whole machine. The pool asks before it starts one more agent (D-070).</summary>
public interface IMachineLoad
{
    /// <summary>Reads CPU and memory use now. Never throws: what cannot be read is null, and null never holds a task back.</summary>
    MachineLoadReading Read();
}

/// <summary>
/// The real reader for Windows, Linux and macOS. CPU is the share of busy time since the previous call on Windows and Linux
/// (the first call has nothing to compare with and reports null), and the one-minute load average per core on macOS.
/// </summary>
public sealed class SystemMachineLoad : IMachineLoad
{
    private readonly object _gate = new();
    private (ulong Busy, ulong Total)? _last;

    public MachineLoadReading Read()
    {
        try
        {
            lock (_gate)
            {
                return OperatingSystem.IsWindows() ? ReadWindows()
                    : OperatingSystem.IsLinux() ? ReadLinux()
                    : OperatingSystem.IsMacOS() ? ReadMac()
                    : default;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or InvalidOperationException
            or System.ComponentModel.Win32Exception or DllNotFoundException or EntryPointNotFoundException or NotSupportedException)
        {
            return default;
        }
    }

    private double? CpuSince((ulong Busy, ulong Total) now)
    {
        var before = _last;
        _last = now;
        if (before is not { } b || now.Total <= b.Total)
        {
            return null;
        }

        return Math.Clamp((now.Busy - b.Busy) * 100.0 / (now.Total - b.Total), 0, 100);
    }

    // ---------- Windows ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime { public uint Low; public uint High; public readonly ulong Value => ((ulong)High << 32) | Low; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    private MachineLoadReading ReadWindows()
    {
        double? cpu = null;
        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            // Kernel time includes idle time.
            var total = kernel.Value + user.Value;
            cpu = CpuSince((total - idle.Value, total));
        }

        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        double? memory = GlobalMemoryStatusEx(ref status) ? status.MemoryLoad : null;
        return new MachineLoadReading(cpu, memory);
    }

    // ---------- Linux ----------

    private MachineLoadReading ReadLinux()
    {
        double? cpu = null;
        var first = File.ReadLines("/proc/stat").FirstOrDefault();
        if (first is not null && first.StartsWith("cpu ", StringComparison.Ordinal))
        {
            var parts = first.Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(p => ulong.Parse(p, CultureInfo.InvariantCulture)).ToArray();
            if (parts.Length >= 5)
            {
                // idle + iowait count as idle; guest time is already inside user time.
                var idle = parts[3] + parts[4];
                var total = parts.Take(8).Aggregate(0UL, (a, b) => a + b);
                cpu = CpuSince((total - idle, total));
            }
        }

        return new MachineLoadReading(cpu, LinuxMemory(File.ReadLines("/proc/meminfo")));
    }

    /// <summary>Used memory in percent from the text of <c>/proc/meminfo</c>: total minus available.</summary>
    public static double? LinuxMemory(IEnumerable<string> meminfo)
    {
        double? total = null, available = null;
        foreach (var line in meminfo)
        {
            if (line.StartsWith("MemTotal:", StringComparison.Ordinal)) { total = KiloBytes(line); }
            else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal)) { available = KiloBytes(line); }
        }

        return total is > 0 && available is not null ? Math.Clamp((total.Value - available.Value) * 100.0 / total.Value, 0, 100) : null;

        static double? KiloBytes(string line) =>
            double.TryParse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    // ---------- macOS ----------

    private static MachineLoadReading ReadMac()
    {
        double? cpu = null;
        var loadAverage = Run("sysctl", "-n vm.loadavg"); // "{ 1.52 1.60 1.71 }"
        var one = loadAverage?.Trim('{', '}', ' ', '\n', '\r').Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (double.TryParse(one, NumberStyles.Float, CultureInfo.InvariantCulture, out var load))
        {
            cpu = Math.Clamp(load * 100.0 / Environment.ProcessorCount, 0, 100);
        }

        double? memory = null;
        if (double.TryParse(Run("sysctl", "-n hw.memsize")?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var bytes) && bytes > 0)
        {
            memory = MacMemory(Run("vm_stat", string.Empty) ?? string.Empty, bytes);
        }

        return new MachineLoadReading(cpu, memory);
    }

    /// <summary>Used memory in percent from the text of <c>vm_stat</c>: free, inactive and speculative pages count as available.</summary>
    public static double? MacMemory(string vmStat, double totalBytes)
    {
        var lines = vmStat.Split('\n');
        var pageSize = 4096.0;
        var header = lines.FirstOrDefault();
        var size = header?.Split("page size of ").ElementAtOrDefault(1)?.Split(' ').FirstOrDefault();
        if (double.TryParse(size, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
        {
            pageSize = parsed;
        }

        double Pages(string name)
        {
            var line = lines.FirstOrDefault(l => l.StartsWith(name + ":", StringComparison.Ordinal));
            var value = line?.Split(':').ElementAtOrDefault(1)?.Trim().TrimEnd('.');
            return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
        }

        var available = (Pages("Pages free") + Pages("Pages inactive") + Pages("Pages speculative")) * pageSize;
        return available > 0 ? Math.Clamp((totalBytes - available) * 100.0 / totalBytes, 0, 100) : null;
    }

    private static string? Run(string file, string arguments)
    {
        using var process = Autopilot.Core.Process.ProcessStarter.Start(new System.Diagnostics.ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
        if (process is null)
        {
            return null;
        }

        var output = process.StandardOutput.ReadToEnd();
        return process.WaitForExit(2000) ? output : null;
    }
}
