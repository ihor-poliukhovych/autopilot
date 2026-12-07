using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>A lock on the workspace database held by another connection must not stop the pool at once (task 696).</summary>
public sealed class PoolDatabaseBusyTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly SignalClock _clock = new(new DateTimeOffset(2026, 12, 5, 1, 0, 0, TimeSpan.Zero));

    /// <summary>A fake clock that says when it is next read after <see cref="NextRead"/> was called.</summary>
    private sealed class SignalClock(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private TaskCompletionSource? _read;

        public Task NextRead()
        {
            var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _read, read);
            return read.Task;
        }

        public override DateTimeOffset GetUtcNow()
        {
            Volatile.Read(ref _read)?.TrySetResult();
            return base.GetUtcNow();
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            // The -wal and -shm side files go with the folder.
            Directory.Delete(_temp, recursive: true);
        }
    }

    private static SqliteConnection HoldWriteLock(Ws workspace)
    {
        var holder = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = workspace.DatabasePath, Pooling = false }.ToString());
        holder.Open();
        using var begin = holder.CreateCommand();
        begin.CommandText = "BEGIN IMMEDIATE";
        begin.ExecuteNonQuery();
        return holder;
    }

    private static void Release(SqliteConnection holder)
    {
        using (var end = holder.CreateCommand())
        {
            end.CommandText = "ROLLBACK";
            end.ExecuteNonQuery();
        }

        holder.Dispose();
    }

    /// <summary>
    /// Adds the item first and starts the run on its own task. Once the task's work has started, the write lock is
    /// taken; the task finishes after that, so the pool's next writes meet the lock.
    /// </summary>
    private async Task<(Task<PoolRunResult> Run, SqliteConnection Holder, Task AfterTheTask)> StartLockedAsync(Ws workspace)
    {
        var pool = new PoolService(workspace, "demo");
        pool.Add("1");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var afterTheTask = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = new PoolRunner(pool, new RunStore(workspace, "demo"), new ProjectRunLock(workspace, _ => false), "demo",
            async (id, _) =>
            {
                started.TrySetResult();
                await proceed.Task;
                afterTheTask.TrySetResult(_clock.NextRead());
                return new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id);
            },
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Unattended = true, Concurrency = 1 },
                Master = new FakeMaster(),
                Tasks = new FakeTasks(),
                State = new PoolStateStore(workspace, "demo"),
                TaskLock = new TaskRunLock(workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
            });
        var report = Path.Combine(_temp, "report");
        var run = Task.Run(() => runner.RunAsync(null, report, CancellationToken.None));
        await Wait.ForAsync(started.Task, "the task to start");
        var holder = HoldWriteLock(workspace);
        proceed.SetResult();
        return (run, holder, afterTheTask.Task.Unwrap());
    }

    [Fact]
    public void The_workspace_database_runs_in_wal_mode_with_a_busy_timeout()
    {
        // The test projects keep journals in memory (D-099); this test checks what production uses.
        var was = Autopilot.Core.Workspace.SqliteJournal.InMemory;
        Autopilot.Core.Workspace.SqliteJournal.InMemory = false;
        try
        {
            AssertWalAndBusyTimeout();
        }
        finally
        {
            Autopilot.Core.Workspace.SqliteJournal.InMemory = was;
        }
    }

    private void AssertWalAndBusyTimeout()
    {
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        using var connection = workspace.Open();
        using var mode = connection.CreateCommand();
        mode.CommandText = "PRAGMA journal_mode";
        Assert.Equal("wal", mode.ExecuteScalar());
        using var timeout = connection.CreateCommand();
        timeout.CommandText = "PRAGMA busy_timeout";
        Assert.Equal(30000L, timeout.ExecuteScalar());
        Assert.Equal(30, connection.DefaultTimeout);
    }

    [Fact]
    public async Task A_write_lock_held_for_a_few_seconds_does_not_stop_the_pool()
    {
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        var (run, holder, afterTheTask) = await StartLockedAsync(workspace);
        try
        {
            // The pool reads the time for what it stores about the finished task: it has reached its writes.
            await Wait.ForAsync(afterTheTask, "the pool to go on after the task");
            Assert.False(run.IsCompleted, "the pool should be waiting for the lock");
        }
        finally
        {
            Release(holder);
        }

        var result = await Wait.ForAsync(run, "the run to end");

        Assert.DoesNotContain("locked", result.StoppedBecause ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unexpected error", result.StoppedBecause ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Contains(result.Done, d => d.WorkItemId == "1");
    }

    [Fact]
    public async Task A_lock_that_outlasts_the_wait_is_an_infrastructure_stop_that_names_the_store()
    {
        var workspace = new Ws(Path.Combine(_temp, "ws")) { BusyTimeout = TimeSpan.FromMilliseconds(100) };
        // The configured wait applies (rounded up to one second), not the 30 s default of the SQLite provider.
        using (var connection = workspace.Open())
        {
            Assert.Equal(1, connection.DefaultTimeout);
            using var timeout = connection.CreateCommand();
            timeout.CommandText = "PRAGMA busy_timeout";
            Assert.Equal(100L, timeout.ExecuteScalar());
        }

        var (run, holder, _) = await StartLockedAsync(workspace);
        PoolRunResult result;
        try
        {
            result = await Wait.ForAsync(run, "the run to stop on the lock");
        }
        finally
        {
            Release(holder);
        }

        Assert.NotNull(result.StoppedBecause);
        Assert.Contains("database busy in ", result.StoppedBecause, StringComparison.Ordinal);
        Assert.Matches("database busy in \\w*(Store|Service|Index)", result.StoppedBecause);
        Assert.DoesNotContain("unexpected error", result.StoppedBecause, StringComparison.Ordinal);
    }
}
