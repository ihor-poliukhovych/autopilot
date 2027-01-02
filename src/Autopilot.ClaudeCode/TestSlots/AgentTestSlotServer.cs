using Autopilot.Core.Facts;

namespace Autopilot.ClaudeCode.TestSlots;

/// <summary>
/// The runner's side of the test slot (ADR 0343). The hook process ends before the command starts, so the process that runs the
/// agent holds the slot for it. It looks at the request files of one run folder, takes a slot of the machine for each request,
/// answers, and frees the slot when the command ended, when the hook was stopped before the command started, and at the latest
/// when it is disposed at the end of the agent process. When this process dies, the operating system frees the slot.
/// </summary>
public sealed class AgentTestSlotServer : IAsyncDisposable
{
    private static readonly TimeSpan SignOfLife = TimeSpan.FromSeconds(5);

    private readonly string _folder;
    private readonly GateTestSlots _slots;
    private readonly int _limit;
    private readonly Func<IDisposable>? _onWait;
    private readonly Action<string>? _log;
    private readonly TimeSpan _poll;
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, Request> _open = new(StringComparer.Ordinal);
    private readonly HashSet<string> _done = new(StringComparer.Ordinal);
    private readonly List<Task> _releases = [];
    private readonly Task _serving;
    private int _disposed;

    private AgentTestSlotServer(string folder, GateTestSlots slots, int limit, Func<IDisposable>? onWait, Action<string>? log, TimeSpan poll)
    {
        _folder = folder;
        _slots = slots;
        _limit = limit;
        _onWait = onWait;
        _log = log;
        _poll = poll;
        _serving = Task.Run(ServeAsync);
    }

    /// <summary>
    /// Starts to answer the requests of one run. Call it before the agent starts. Null when the folder cannot be made: the
    /// hook then finds no folder and does not wait. <paramref name="onWait"/> is called when a request has to wait, and its
    /// result is disposed when the wait ends.
    /// </summary>
    public static AgentTestSlotServer? Start(
        string runDirectory, GateTestSlots slots, int limit, Func<IDisposable>? onWait = null, Action<string>? log = null, TimeSpan? poll = null)
    {
        ArgumentNullException.ThrowIfNull(slots);
        var folder = AgentTestSlotFiles.FolderIn(runDirectory);
        try
        {
            // Requests of an earlier run in this folder are not of this agent.
            DeleteFolder(folder);
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"the agent's full test runs are not limited, because its run folder cannot be used: {ex.Message}");
            return null;
        }

        return new AgentTestSlotServer(folder, slots, limit, onWait, log, poll ?? TimeSpan.FromMilliseconds(250));
    }

    /// <summary>Frees every slot and stops answering.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _stop.CancelAsync().ConfigureAwait(false);
        await _serving.ConfigureAwait(false);
        foreach (var request in _open.Values.ToList())
        {
            Close(request);
        }

        await Task.WhenAll(_releases).ConfigureAwait(false);
        _stop.Dispose();
        try
        {
            DeleteFolder(_folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A hook that is being stopped may still hold its file: the folder goes with the run folder.
        }
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                Look();
            }
            catch (Exception)
            {
                // Mostly a file that is being replaced right now: the next look sees it. Whatever else it is, the loop goes on,
                // because the slots are freed after it.
            }

            await Task.Delay(_poll, _stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private void Look()
    {
        foreach (var file in Directory.EnumerateFiles(_folder, "*" + AgentTestSlotFiles.Ask))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (!_done.Contains(name) && !_open.ContainsKey(name))
            {
                _open[name] = new Request(name, TakeAsync);
            }
        }

        foreach (var request in _open.Values.ToList())
        {
            if (IsOver(request))
            {
                Close(request);
            }
        }
    }

    /// <summary>Answers a request, or says that it needs its slot no more.</summary>
    private bool IsOver(Request request)
    {
        string File(string extension) => Path.Combine(_folder, request.Name + extension);
        if (System.IO.File.Exists(File(AgentTestSlotFiles.End)))
        {
            return true;
        }

        if (System.IO.File.Exists(File(AgentTestSlotFiles.Taken)))
        {
            return false;
        }

        // The hook ended. It writes the taken file first, so without one the command does not start with this slot.
        if (!AgentTestSlotFiles.HookRuns(_folder, request.Name))
        {
            return !System.IO.File.Exists(File(AgentTestSlotFiles.Taken));
        }

        if (request.Slot.IsCompleted)
        {
            request.Told = request.Told || AgentTestSlotFiles.TryWrite(File(AgentTestSlotFiles.Answer), AgentTestSlotFiles.Go);
        }
        else if (request.Signs == 0 || System.Diagnostics.Stopwatch.GetElapsedTime(request.LastSign) >= SignOfLife)
        {
            request.LastSign = System.Diagnostics.Stopwatch.GetTimestamp();
            AgentTestSlotFiles.TryWrite(File(AgentTestSlotFiles.Answer), $"wait {++request.Signs}");
        }

        return false;
    }

    private async Task<IDisposable?> TakeAsync(CancellationToken ct)
    {
        IDisposable? wait = null;
        try
        {
            return await _slots.AcquireAsync(_limit, () => wait = _onWait?.Invoke(), ct,
                reason => _log?.Invoke($"the test slot folder cannot be used, so only this process's limit holds: {reason}")).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No slot can be had: the test run starts without one instead of waiting for ever.
            _log?.Invoke($"an agent's full test run starts without a test slot: {ex.Message}");
            return null;
        }
        finally
        {
            wait?.Dispose();
        }
    }

    private void Close(Request request)
    {
        _open.Remove(request.Name);
        _done.Add(request.Name);
        _releases.Add(request.ReleaseAsync());
        AgentTestSlotFiles.Delete(_folder, request.Name);
    }

    private static void DeleteFolder(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private sealed class Request
    {
        private readonly CancellationTokenSource _cancel = new();

        public Request(string name, Func<CancellationToken, Task<IDisposable?>> take)
        {
            Name = name;
            Slot = take(_cancel.Token);
        }

        public string Name { get; }

        public Task<IDisposable?> Slot { get; }

        public bool Told { get; set; }

        public int Signs { get; set; }

        public long LastSign { get; set; }

        /// <summary>Gives the slot back, or leaves the queue. A slot that came at the same moment is given back too.</summary>
        public async Task ReleaseAsync()
        {
            await _cancel.CancelAsync().ConfigureAwait(false);
            try
            {
                (await Slot.ConfigureAwait(false))?.Dispose();
            }
            catch (OperationCanceledException)
            {
                // It still waited, so there is nothing to give back.
            }

            _cancel.Dispose();
        }
    }
}
