using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Sync;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Sync;

/// <summary>The pool tells the sync publisher about queued, started, done and failed, and a broken publisher never fails the pool.</summary>
public sealed class PoolSyncHookTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero));

    public PoolSyncHookTests() => _workspace = new Ws(Path.Combine(_temp, "ws"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class RecordingPublisher : ITaskSyncPublisher
    {
        public System.Collections.Concurrent.ConcurrentBag<TaskSyncEvent> Events { get; } = [];

        public Task PublishAsync(TaskSyncEvent syncEvent, CancellationToken ct)
        {
            Events.Add(syncEvent);
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingPublisher : ITaskSyncPublisher
    {
        public Task PublishAsync(TaskSyncEvent syncEvent, CancellationToken ct) => throw new InvalidOperationException("boom");
    }

    private async Task<PoolRunResult> RunAsync(ITaskSyncPublisher publisher)
    {
        var pool = new PoolService(_workspace, "demo");
        pool.Add("1");
        pool.Add("2");
        pool.Add("3");
        var runner = new PoolRunner(pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false, () => 1, _clock), "demo",
            (id, _) => Task.FromResult(id switch
            {
                "1" => new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/1", "https://example.test/pr/1"),
                "3" => new ImplementResult(id, ImplementOutcome.NotReady, "Which database should it use?", "autopilot/3"),
                _ => new ImplementResult(id, ImplementOutcome.Rejected, "the gate said no", "autopilot/2"),
            }),
            new PoolRunOptions
            {
                Config = () => new PoolConfig(),
                State = new PoolStateStore(_workspace, "demo"),
                Events = new PoolRunEventStore(_workspace),
                Tasks = new FakeTasks(),
                TaskLock = new TaskRunLock(_workspace, _ => false, () => 1, _clock),
                Clock = _clock,
                IsProcessAlive = _ => false,
                CurrentPid = () => 1,
                PollInterval = TimeSpan.FromMilliseconds(20),
                HeartbeatInterval = TimeSpan.FromMilliseconds(20),
                Sync = publisher,
            });
        return await runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);
    }

    [Fact]
    public async Task The_pool_publishes_queued_started_and_the_final_event_of_each_task()
    {
        var publisher = new RecordingPublisher();

        await RunAsync(publisher);

        var seen = publisher.Events.Select(e => (e.TaskId, e.Event)).Order().ToArray();
        Assert.Equal(
            [("1", "done"), ("1", "merged"), ("1", "pull-request"), ("1", "queued"), ("1", "started"),
             ("2", "failed"), ("2", "queued"), ("2", "started"),
             ("3", "needs-human"), ("3", "queued"), ("3", "started")],
            seen);
        var failed = publisher.Events.Single(e => e.Event == SyncEvents.Failed);
        Assert.Equal("failed", failed.State);
        Assert.Contains("gate said no", failed.Reason);
        var done = publisher.Events.Single(e => e.Event == SyncEvents.Done);
        Assert.Equal("autopilot/1", done.Branch);
        var pullRequest = publisher.Events.Single(e => e.Event == SyncEvents.PullRequest);
        Assert.Equal("https://example.test/pr/1", pullRequest.PullRequest);
        Assert.Equal("autopilot/1", pullRequest.Branch);
        Assert.Equal("merged", publisher.Events.Single(e => e.Event == SyncEvents.Merged).State);
        var needsHuman = publisher.Events.Single(e => e.Event == SyncEvents.NeedsHuman);
        Assert.Equal("3", needsHuman.TaskId);
        Assert.Equal("needs-human", needsHuman.State);
        Assert.Contains("Which database", needsHuman.Reason);
    }

    [Fact]
    public async Task A_publisher_that_throws_does_not_fail_the_pool()
    {
        var result = await RunAsync(new ThrowingPublisher());

        Assert.Single(result.Done);
        Assert.Single(result.Rejected);
        Assert.Null(result.StoppedBecause);
    }
}
