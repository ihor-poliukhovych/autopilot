using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Autopilot.Core.Process;

/// <summary>
/// What a platform offers to keep a set of processes together (ADR 0190): a Job Object with kill-on-close on Windows,
/// a process group per child on macOS and Linux.
/// </summary>
public interface IContainmentBackend
{
    /// <summary>Changes the start info before the process starts (Unix: start the child as the leader of a new process group).</summary>
    void Prepare(ProcessStartInfo info);

    /// <summary>Puts a started process under containment. Returns its process group id when the platform uses groups, else null.</summary>
    long? Attach(System.Diagnostics.Process process);

    /// <summary>Ends every process of the containment: the whole job, or each recorded group.</summary>
    void KillAll(IReadOnlyCollection<long> groups);

    /// <summary>Ends one process group by its id. False when the group is not alive any more (nothing is thrown).</summary>
    bool KillGroup(long group);

    /// <summary>Releases the handle. On Windows the job closes and the system ends what is still inside.</summary>
    void Close();
}

/// <summary>
/// The processes one pool run started: every agent and every build or test command it starts goes inside it, and they all end
/// together when the run stops, pauses now, or the pool process itself dies (Windows). Processes are ended by the handle or
/// the group id this object owns, never by name.
/// </summary>
public sealed class ProcessContainment : IDisposable
{
    private static readonly AsyncLocal<ProcessContainment?> Scope = new();

    private readonly IContainmentBackend _backend;
    private readonly string? _recordFile;
    private readonly object _gate = new();
    private readonly List<long> _groups = [];
    private bool _disposed;

    public ProcessContainment(IContainmentBackend? backend = null, string? recordFolder = null)
    {
        _backend = backend ?? DefaultBackend();
        if (recordFolder is not null)
        {
            _recordFile = Path.Combine(recordFolder, $"run-{Environment.ProcessId}.txt");
        }
    }

    /// <summary>The containment of the run whose code is executing, or null outside a pool run. Flows with the async context.</summary>
    public static ProcessContainment? Current => Scope.Value;

    /// <summary>Makes <paramref name="containment"/> the current one for this async flow and the tasks it starts after this call.</summary>
    public static void Use(ProcessContainment? containment) => Scope.Value = containment;

    private static readonly AsyncLocal<IContainmentBackend?> CommandBackendScope = new();

    /// <summary>
    /// The backend a command's own containment uses instead of the platform's (null: the platform's). Lets a test check the Job Object
    /// order of calls on any system; a command that finds one set always gets its own containment, as on Windows.
    /// </summary>
    internal static IContainmentBackend? CommandBackend => CommandBackendScope.Value;

    internal static void UseCommandBackend(IContainmentBackend? backend) => CommandBackendScope.Value = backend;

    /// <summary>Called before a process starts.</summary>
    public void Prepare(ProcessStartInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        _backend.Prepare(info);
    }

    /// <summary>Called right after a process started. A failure to contain never stops the run.</summary>
    /// <returns>
    /// A lease to dispose when the process has ended: on macOS and Linux it ends what is left of the process's group and drops the
    /// group id from the list and the record, so only groups of running processes are ever kept or killed later (a freed id may be reused).
    /// </returns>
    public IDisposable Attach(System.Diagnostics.Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        try
        {
            if (_backend.Attach(process) is { } group)
            {
                lock (_gate)
                {
                    _groups.Add(group);
                    WriteRecord();
                }

                return new Lease(this, group);
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            // The process ended already, or the system refused: it stays outside, and the normal tree kill still applies.
        }

        return new Lease(this, null);
    }

    /// <summary>Ends the group of a process that has ended (its leftovers) and forgets the id.</summary>
    private void Release(long group)
    {
        lock (_gate)
        {
            if (!_groups.Remove(group))
            {
                return; // already ended by KillAll/Dispose, or never kept
            }

            try
            {
                WriteRecord();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The record is only a help for the next start.
            }
        }

        _backend.KillGroup(group);
    }

    private sealed class Lease(ProcessContainment owner, long? group) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (group is { } id && Interlocked.Exchange(ref _done, 1) == 0)
            {
                owner.Release(id);
            }
        }
    }

    /// <summary>Ends every process this containment holds, by handle or group id. The containment can be used again after it.</summary>
    public void KillAll()
    {
        long[] groups;
        lock (_gate)
        {
            groups = [.. _groups];
        }

        _backend.KillAll(groups);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        KillAll();
        _backend.Close();
        if (_recordFile is not null)
        {
            try
            {
                File.Delete(_recordFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A leftover record is swept by the next start; the groups it names are gone by then.
            }
        }
    }

    /// <summary>
    /// At pool start: ends the recorded process groups of runs whose process is dead, by recorded id only, and removes their
    /// records. A group that is no longer alive is skipped. A record of a live run is left alone. Returns how many groups were alive.
    /// </summary>
    /// <param name="isOwnerAlive">Given the owner's process id and start time (UTC ticks); null checks the operating system.</param>
    public static int SweepDead(string recordFolder, IContainmentBackend? backend = null, Func<int, long, bool>? isOwnerAlive = null)
    {
        if (!Directory.Exists(recordFolder))
        {
            return 0;
        }

        backend ??= DefaultBackend();
        isOwnerAlive ??= OwnerAlive;
        var ended = 0;
        foreach (var file in Directory.GetFiles(recordFolder, "run-*.txt"))
        {
            string[] lines;
            try
            {
                lines = File.ReadAllLines(file);
            }
            catch (IOException)
            {
                continue;
            }

            var header = lines.Length > 0 ? lines[0].Split(' ') : [];
            if (header.Length != 3 || header[0] != "owner"
                || !int.TryParse(header[1], NumberStyles.None, CultureInfo.InvariantCulture, out var owner)
                || !long.TryParse(header[2], NumberStyles.None, CultureInfo.InvariantCulture, out var started))
            {
                continue; // not a record of ours
            }

            if (isOwnerAlive(owner, started))
            {
                continue;
            }

            foreach (var line in lines.Skip(1))
            {
                if (long.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out var group) && group > 1 && backend.KillGroup(group))
                {
                    ended++;
                }
            }

            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Tried again at the next start.
            }
        }

        return ended;
    }

    private void WriteRecord()
    {
        if (_recordFile is null)
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_recordFile)!);
        var header = $"owner {Environment.ProcessId.ToString(CultureInfo.InvariantCulture)} {OwnStartTicks().ToString(CultureInfo.InvariantCulture)}";
        File.WriteAllLines(_recordFile, new[] { header }.Concat(_groups.Select(g => g.ToString(CultureInfo.InvariantCulture))));
    }

    private static long OwnStartTicks()
    {
        using var self = System.Diagnostics.Process.GetCurrentProcess();
        return self.StartTime.ToUniversalTime().Ticks;
    }

    private static bool OwnerAlive(int pid, long startTicks)
    {
        try
        {
            using var other = System.Diagnostics.Process.GetProcessById(pid);
            return !other.HasExited && other.StartTime.ToUniversalTime().Ticks == startTicks;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static IContainmentBackend DefaultBackend() =>
        OperatingSystem.IsWindows() ? new JobObjectBackend() : new ProcessGroupBackend();
}

/// <summary>Windows: one Job Object with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE. When the pool process dies the handle closes and the system ends the job.</summary>
internal sealed class JobObjectBackend : IContainmentBackend
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint KillOnJobClose = 0x2000;

    private IntPtr _job;

    public JobObjectBackend()
    {
        _job = CreateJobObject(IntPtr.Zero, null);
        if (_job == IntPtr.Zero)
        {
            return; // no job: processes stay outside, the normal tree kill applies
        }

        var info = new ExtendedLimitInformation();
        info.Basic.LimitFlags = KillOnJobClose;
        var size = Marshal.SizeOf<ExtendedLimitInformation>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            if (!SetInformationJobObject(_job, JobObjectExtendedLimitInformation, buffer, (uint)size))
            {
                CloseHandle(_job);
                _job = IntPtr.Zero;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public void Prepare(ProcessStartInfo info)
    {
    }

    public long? Attach(System.Diagnostics.Process process)
    {
        if (_job != IntPtr.Zero)
        {
            AssignProcessToJobObject(_job, process.Handle);
        }

        return null;
    }

    public void KillAll(IReadOnlyCollection<long> groups)
    {
        if (_job != IntPtr.Zero)
        {
            TerminateJobObject(_job, 1);
        }
    }

    public bool KillGroup(long group) => false;

    public void Close()
    {
        if (_job != IntPtr.Zero)
        {
            CloseHandle(_job);
            _job = IntPtr.Zero;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(IntPtr job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }
}

/// <summary>
/// macOS and Linux: the child starts as the leader of its own process group (through perl's setsid, which both systems ship),
/// and its group id is the child's process id. A system without perl starts the child as before, uncontained. The limit:
/// a process that leaves its group itself (a daemon calling setsid) is not reached; and when the pool process is killed, the
/// groups end at the next pool start, by recorded id, not at once.
/// </summary>
internal sealed class ProcessGroupBackend : IContainmentBackend
{
    private const string Perl = "/usr/bin/perl";
    private const string Script = "use POSIX (); POSIX::setsid(); exec { $ARGV[0] } @ARGV; exit 127;";
    private const int Sigkill = 9;

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ProcessStartInfo, object> _wrapped = new();

    public void Prepare(ProcessStartInfo info)
    {
        if (!File.Exists(Perl) || !string.IsNullOrEmpty(info.Arguments))
        {
            return;
        }

        var original = info.ArgumentList.ToArray();
        var file = info.FileName;
        info.ArgumentList.Clear();
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(Script);
        info.ArgumentList.Add(file);
        foreach (var argument in original)
        {
            info.ArgumentList.Add(argument);
        }

        info.FileName = Perl;
        _wrapped.Add(info, new object());
    }

    public long? Attach(System.Diagnostics.Process process) =>
        _wrapped.TryGetValue(process.StartInfo, out _) ? process.Id : null;

    public void KillAll(IReadOnlyCollection<long> groups)
    {
        foreach (var group in groups)
        {
            KillGroup(group);
        }
    }

    public bool KillGroup(long group) => group > 1 && kill(-(int)group, Sigkill) == 0;

    public void Close()
    {
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int signal);
}
