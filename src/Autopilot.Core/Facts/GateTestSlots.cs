using System.Collections.Concurrent;

namespace Autopilot.Core.Facts;

/// <summary>
/// Caps how many gate test steps run at once (<c>gate.maxConcurrentTestSteps</c>, ADR 0262). A gate takes a slot before its
/// test projects start; they still run in parallel inside it. Gates of one process start in the order they asked. With a
/// <see cref="Folder"/> the limit also holds between processes: a slot is a file in that folder held open with no sharing, so the
/// operating system frees it when its process ends, however it ends. A full test run of an agent takes a slot too (ADR 0343).
/// </summary>
public sealed class GateTestSlots
{
    /// <summary>The line a gate writes to <c>gate-progress.txt</c> while it waits for a slot.</summary>
    public const string WaitingText = "waiting for another gate's tests";

    /// <summary>The step a pool slot shows while its gate, or its agent, waits for a test slot.</summary>
    public const string StepName = "waits for a test slot";

    /// <summary>The folder of the slot files, inside the workspace folder.</summary>
    public const string FolderName = "gate-test-slots";

    /// <summary>The file a process holds while it waits for a slot file, so only one waiting gate of the machine looks at a time.</summary>
    private const string TurnFile = "turn.lock";

    private static readonly ConcurrentDictionary<string, GateTestSlots> ByFolder =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>The slots of a process that has no workspace: the limit holds inside the process only.</summary>
    public static GateTestSlots Shared { get; } = new();

    /// <summary>The slots every gate of this process shares for one folder.</summary>
    public static GateTestSlots For(string folder) => ByFolder.GetOrAdd(Path.GetFullPath(folder), full => new GateTestSlots(full));

    private readonly Lock _lock = new();
    private readonly LinkedList<Waiter> _waiters = new();
    private readonly TimeSpan _poll;
    private int _active;
    private int _warned;
    private long _yieldUntil;

    public GateTestSlots(string? folder = null, TimeSpan? pollInterval = null)
    {
        Folder = folder;
        _poll = pollInterval ?? TimeSpan.FromSeconds(1);
    }

    /// <summary>The folder of the slot files; null when the limit holds inside this process only.</summary>
    public string? Folder { get; }

    /// <summary>The most test classes a <c>gate-basetests</c> run may have to use the extra slot (ADR 0290).</summary>
    public const int SmallRunMaxClasses = 5;

    /// <summary>The name of the normal slot in <c>gate-progress.txt</c>.</summary>
    public const string NormalSlotName = "normal";

    /// <summary>The name of the extra slot in <c>gate-progress.txt</c>.</summary>
    public const string ExtraSlotName = "extra";

    private readonly Lock _extraLock = new();
    private GateTestSlots? _extra;

    /// <summary>The one extra slot for small runs: its own lane, so it never waits behind the normal slots (ADR 0290).</summary>
    public GateTestSlots Extra
    {
        get
        {
            lock (_extraLock)
            {
                return _extra ??= new GateTestSlots(Folder is null ? null : Path.Combine(Folder, "extra"), _poll);
            }
        }
    }

    /// <summary>
    /// Runs <paramref name="run"/> in the extra slot. When it says its result does not count (<c>Untrusted</c>), the extra slot is
    /// released and <paramref name="run"/> runs again in the normal queue; only that second result is returned. <paramref name="run"/>
    /// gets the name of the slot it runs in.
    /// </summary>
    public static async Task<T> RunSmallAsync<T>(Func<string, Task<(T Value, bool Untrusted)>> run,
        Func<string, Task<IDisposable>> take, Action<string>? note)
    {
        using (await take(ExtraSlotName).ConfigureAwait(false))
        {
            var (value, untrusted) = await run(ExtraSlotName).ConfigureAwait(false);
            if (!untrusted)
            {
                return value;
            }
        }

        note?.Invoke("the run in the extra test slot proved nothing about the code, so it is repeated in the normal queue");
        using (await take(NormalSlotName).ConfigureAwait(false))
        {
            return (await run(NormalSlotName).ConfigureAwait(false)).Value;
        }
    }

    /// <summary>
    /// Waits until fewer than <paramref name="limit"/> test steps run, then takes a slot. <paramref name="onWait"/> is called once
    /// when the caller has to wait. Dispose the result to release the slot. A folder that cannot be used never holds the gate:
    /// the process's own limit holds then, and <paramref name="onUnusable"/> gets the reason once.
    /// </summary>
    public async Task<IDisposable> AcquireAsync(int limit, Action? onWait, CancellationToken ct, Action<string>? onUnusable = null)
    {
        limit = Math.Max(1, limit);
        var waiter = new Waiter();
        LinkedListNode<Waiter> node;
        lock (_lock)
        {
            node = _waiters.AddLast(waiter);
        }

        var waited = false;
        var granted = false;
        try
        {
            while (true)
            {
                string? unusable = null;
                Lease? lease = null;
                Task wake;
                lock (_lock)
                {
                    if (node == _waiters.First && _active < limit && TryEnterMachine(waiter, limit, out var file, out unusable))
                    {
                        _waiters.Remove(node);
                        _active++;
                        granted = true;
                        if (waited && file is not null)
                        {
                            // This process waited, so other processes may be waiting too: it lets them look first.
                            _yieldUntil = Environment.TickCount64 + (long)(_poll.TotalMilliseconds * 2);
                        }

                        lease = new Lease(this, file);
                        WakeHead();
                    }

                    if (waiter.Wake.Task.IsCompleted)
                    {
                        waiter.Wake = NewWake();
                    }

                    wake = waiter.Wake.Task;
                }

                if (unusable is not null && Interlocked.Exchange(ref _warned, 1) == 0)
                {
                    Quietly(() => onUnusable?.Invoke(unusable));
                }

                if (lease is not null)
                {
                    return lease;
                }

                if (!waited)
                {
                    waited = true;
                    Quietly(() => onWait?.Invoke());
                }

                try
                {
                    await wake.WaitAsync(Folder is null ? Timeout.InfiniteTimeSpan : _poll, ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Another process gives no signal: look again.
                }
            }
        }
        finally
        {
            if (!granted)
            {
                lock (_lock)
                {
                    _waiters.Remove(node);
                    waiter.LeaveTurn();
                    WakeHead();
                }
            }
        }
    }

    private static TaskCompletionSource NewWake() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Takes a slot file for the gate at the head of this process's queue. False: another process holds what it needs.</summary>
    private bool TryEnterMachine(Waiter waiter, int limit, out FileStream? slot, out string? unusable)
    {
        slot = null;
        unusable = null;
        if (Folder is null)
        {
            return true;
        }

        if (waiter.Turn is null && Environment.TickCount64 < _yieldUntil)
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(Folder);
            waiter.Turn ??= TryHold(Path.Combine(Folder, TurnFile));
            if (waiter.Turn is null)
            {
                return false;
            }

            // The highest slot first: a pool with a lower limit can use only the low ones.
            for (var number = limit; number >= 1 && slot is null; number--)
            {
                slot = TryHold(Path.Combine(Folder, $"slot-{number}.lock"));
            }

            if (slot is null)
            {
                return false;
            }

            waiter.LeaveTurn();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            waiter.LeaveTurn();
            unusable = ex.Message;
            return true;
        }
    }

    /// <summary>The file held with no sharing, or null when another holder has it. Every other failure is thrown.</summary>
    public static FileStream? TryHold(string path)
    {
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1);
        }
        catch (IOException ex) when (IsHeld(ex))
        {
            return null;
        }
    }

    // Windows: a sharing or lock violation. Unix: .NET takes an advisory flock and reports EWOULDBLOCK as the raw errno.
    private static bool IsHeld(IOException ex) => OperatingSystem.IsWindows()
        ? (ex.HResult & 0xFFFF) is 32 or 33
        : ex.HResult == (OperatingSystem.IsLinux() ? 11 : 35);

    private void WakeHead() => _waiters.First?.Value.Wake.TrySetResult();

    private static void Quietly(Action action)
    {
        try { action(); }
        catch (Exception) { /* a failed log line never holds the gate */ }
    }

    private void Release(FileStream? file)
    {
        lock (_lock)
        {
            file?.Dispose();
            _active--;
            WakeHead();
        }
    }

    private sealed class Waiter
    {
        public TaskCompletionSource Wake { get; set; } = NewWake();

        /// <summary>The turn file while this waiter holds it.</summary>
        public FileStream? Turn { get; set; }

        public void LeaveTurn()
        {
            Turn?.Dispose();
            Turn = null;
        }
    }

    private sealed class Lease(GateTestSlots owner, FileStream? file) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.Release(file);
            }
        }
    }
}
