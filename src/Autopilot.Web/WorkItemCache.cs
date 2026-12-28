using Autopilot.Core;

namespace Autopilot.Web;

/// <summary>
/// Keeps the open work items read from a tracker for a short time. One page load asks for the same list several
/// times (tasks, needs a person, pool); without this each ask is a call to the tracker. A fresh entry is returned
/// at once, a stale one is returned at once while one refresh runs in the background, and callers that arrive
/// while a fetch is running share it.
/// </summary>
public sealed class WorkItemCache(TimeSpan ttl, Func<DateTimeOffset>? clock = null)
{
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => TimeProvider.System.GetUtcNow());
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _notices = new(StringComparer.Ordinal);
    private readonly HashSet<string> _read = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>Why the list of this key is not live (the tracker could not be read and the kept copies are shown); null when it is live.</summary>
    public string? NoticeFor(string key)
    {
        lock (_gate)
        {
            return _notices.GetValueOrDefault(key);
        }
    }

    internal void SetNotice(string key, string? notice)
    {
        lock (_gate)
        {
            if (notice is null)
            {
                _notices.Remove(key);
            }
            else
            {
                _notices[key] = notice;
            }
        }
    }

    public bool Enabled => ttl > TimeSpan.Zero;

    /// <summary>
    /// True until the key is read once, or invalidated: the state right after a start. A page may then show the kept
    /// copies while the first read runs. After a change (invalidate) a read waits for the tracker again.
    /// </summary>
    public bool NeverRead(string key)
    {
        lock (_gate)
        {
            return Enabled && !_read.Contains(key);
        }
    }

    public Task<IReadOnlyList<WorkItem>> GetAsync(string key, Func<CancellationToken, Task<IReadOnlyList<WorkItem>>> fetch, CancellationToken ct)
    {
        if (!Enabled)
        {
            return fetch(ct);
        }

        Task<IReadOnlyList<WorkItem>> served;
        lock (_gate)
        {
            // A failed fetch is never served again, even before its continuation has removed it.
            if (!_entries.TryGetValue(key, out var entry) || entry.Task.IsFaulted || entry.Task.IsCanceled)
            {
                entry = new Entry { Task = Start(key, fetch), At = _clock() };
                _entries[key] = entry;
                served = entry.Task;
            }
            // A list that stands in for an unreadable tracker is never fresh: every call asks the tracker again in the background.
            else if (entry.Task.IsCompletedSuccessfully && (_clock() - entry.At > ttl || _notices.ContainsKey(key)) && !entry.Refreshing)
            {
                entry.Refreshing = true;
                var previous = entry;
                served = entry.Task; // the list we have now, even if the refresh finishes at once
                _ = Refresh(key, previous, fetch);
            }
            else
            {
                served = entry.Task;
            }
        }

        return served.WaitAsync(ct);
    }

    /// <summary>
    /// The cached list of the key, or null when there is none to give at once (no entry, or the first fetch is still running).
    /// Never waits for the tracker: a missing entry starts one background fetch, and a stale one is refreshed in the
    /// background as in <see cref="GetAsync"/>. Null as well when the cache is switched off.
    /// </summary>
    public IReadOnlyList<WorkItem>? TryGetNow(string key, Func<CancellationToken, Task<IReadOnlyList<WorkItem>>> fetch)
    {
        if (!Enabled)
        {
            return null;
        }

        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out var entry) || entry.Task.IsFaulted || entry.Task.IsCanceled)
            {
                _entries[key] = new Entry { Task = Start(key, fetch), At = _clock() };
                return null;
            }

            if (!entry.Task.IsCompletedSuccessfully)
            {
                return null;
            }

            if ((_clock() - entry.At > ttl || _notices.ContainsKey(key)) && !entry.Refreshing)
            {
                entry.Refreshing = true;
                _ = Refresh(key, entry, fetch);
            }

            return entry.Task.Result;
        }
    }

    public void Invalidate(string key)
    {
        lock (_gate)
        {
            _entries.Remove(key);
            _read.Add(key);
        }
    }

    private Task<IReadOnlyList<WorkItem>> Start(string key, Func<CancellationToken, Task<IReadOnlyList<WorkItem>>> fetch)
    {
        var task = Task.Run(async () =>
        {
            var items = await fetch(CancellationToken.None).ConfigureAwait(false);
            lock (_gate)
            {
                _read.Add(key);
            }

            return items;
        });
        _ = task.ContinueWith(t =>
        {
            lock (_gate)
            {
                if (t.IsCompletedSuccessfully && _entries.TryGetValue(key, out var e) && e.Task == t)
                {
                    e.At = _clock();
                }
                else if (!t.IsCompletedSuccessfully && _entries.TryGetValue(key, out var failed) && failed.Task == t)
                {
                    _entries.Remove(key); // do not keep a failure: the next call tries again
                }
            }
        }, TaskScheduler.Default);
        return task;
    }

    private async Task Refresh(string key, Entry previous, Func<CancellationToken, Task<IReadOnlyList<WorkItem>>> fetch)
    {
        try
        {
            var items = await fetch(CancellationToken.None).ConfigureAwait(false);
            lock (_gate)
            {
                if (_entries.TryGetValue(key, out var current) && current == previous)
                {
                    previous.Task = Task.FromResult(items);
                    previous.At = _clock();
                }
            }
        }
        catch (Exception)
        {
            // Keep the older list; it is shown as before and the next call tries again.
        }
        finally
        {
            lock (_gate)
            {
                previous.Refreshing = false;
            }
        }
    }

    private sealed class Entry
    {
        public Task<IReadOnlyList<WorkItem>> Task { get; set; } = null!;

        public DateTimeOffset At { get; set; } = TimeProvider.System.GetUtcNow();

        public bool Refreshing { get; set; }
    }
}

/// <summary>An <see cref="IWorkItemSource"/> whose list of open items comes through a <see cref="WorkItemCache"/>.</summary>
public sealed class CachedWorkItemSource(IWorkItemSource inner, WorkItemCache cache, string key) : IWorkItemSource
{
    /// <summary>
    /// Called with every list that was really read from the tracker (not with a kept one). The web UI uses it to
    /// make the workspace copies follow the list. The second argument holds the ancestors of the items (epic, feature) when
    /// the source reads them (<see cref="IWorkItemGroups"/>); null when it does not or the read failed. A failure in the
    /// callback must not lose the list, so it is not passed on.
    /// </summary>
    public Action<IReadOnlyList<WorkItem>, IReadOnlyList<WorkItem>?>? Fetched { get; init; }

    /// <summary>
    /// The last list the workspace kept, used when the tracker cannot be read (a sign-in that is gone or changed, no
    /// network). It is used only when it holds items; otherwise the failure is passed on, so a page never shows an empty
    /// list for a tracker that merely could not be reached.
    /// </summary>
    public Func<IReadOnlyList<WorkItem>>? StoredList { get; init; }

    public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => cache.GetAsync(key, ReadListAsync, ct);

    private async Task<IReadOnlyList<WorkItem>> ReadListAsync(CancellationToken ct)
    {
        IReadOnlyList<WorkItem> items;
        try
        {
            items = await inner.ListOpenAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && StoredList is not null)
        {
            var stored = StoredList();
            if (stored.Count == 0)
            {
                throw;
            }

            var reason = (ex.Message ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? ex.GetType().Name;
            cache.SetNotice(key, "The tracker could not be read, so the last kept copies are shown: " + (reason.Length > 300 ? reason[..300] + "..." : reason));
            return stored;
        }

        cache.SetNotice(key, null);

        if (Fetched is { } fetched)
        {
            IReadOnlyList<WorkItem>? groups = null;
            if (inner is IWorkItemGroups withGroups)
            {
                try
                {
                    groups = await withGroups.ListAncestorsAsync(items, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The groups are an extra: the list is still good, and the group rows stay as the last read left them.
                }
            }

            try
            {
                fetched(items, groups);
            }
            catch (Exception ex) when (ex is Autopilot.Core.Workspace.WorkspaceException or Microsoft.Data.Sqlite.SqliteException or IOException or ArgumentException or InvalidOperationException)
            {
                // The list is still good; the copies are brought up to date by the next read.
            }
        }

        return items;
    }

    /// <summary>
    /// The list for a small counter that must answer at once: the cached list, else the kept copies of the workspace
    /// (one background read of the tracker starts, so a later call shows it). Makes no tracker call itself.
    /// </summary>
    public IReadOnlyList<WorkItem> ListOpenWithoutWaiting() =>
        cache.TryGetNow(key, ReadListAsync) ?? StoredList?.Invoke() ?? [];

    public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => inner.GetAsync(id, ct);

    public async Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct)
    {
        await inner.RecordTriageAsync(id, result, ct).ConfigureAwait(false);
        cache.Invalidate(key);
    }
}
