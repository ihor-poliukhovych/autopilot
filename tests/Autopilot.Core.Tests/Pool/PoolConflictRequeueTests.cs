using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0227: a published task whose pull request conflicts with main goes back in the pool once per main head; a clean one is left alone.</summary>
public sealed class PoolConflictRequeueTests : IDisposable
{
    private const string HeadA = "aaaaaaaaaaaa1111111111111111111111111111";
    private const string HeadB = "bbbbbbbbbbbb2222222222222222222222222222";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly LocalTaskService _tasks;
    private readonly PoolService _pool;
    private readonly PoolRunEventStore _events;
    private readonly PoolConflictRequeue _requeue;
    private readonly FakePullRequests _source = new();
    private readonly LocalTask _task;

    public PoolConflictRequeueTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _tasks = new LocalTaskService(_workspace, "shop");
        _pool = new PoolService(_workspace, "shop");
        _events = new PoolRunEventStore(_workspace, "shop");
        var runs = new RunStore(_workspace, "shop");
        _task = _tasks.Add("Add the thing");
        runs.Record(new ImplementResult(_task.Id, ImplementOutcome.Published, "ok", $"autopilot/{_task.Number}", null, new GateDecision(GateOutcome.Passed, [])), DateTimeOffset.UtcNow);
        _requeue = new PoolConflictRequeue(_tasks, runs, new PoolStateStore(_workspace, "shop"), _pool, _events,
            new ConflictRequeueStore(_workspace, "shop"), _source, "main");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class FakePullRequests : ITaskPullRequestSource
    {
        public string? Mergeable { get; set; }

        public Task<TaskPullRequestListing> ListAsync(string baseBranch, CancellationToken ct) =>
            Task.FromResult(new TaskPullRequestListing([new TaskPullRequest("#1 Add the thing", "https://github.com/acme/shop/pull/7", "OPEN", Head: "autopilot/1", Mergeable: Mergeable)], null));
    }

    [Fact]
    public async Task A_conflicting_pull_request_puts_the_task_back_once_per_main_head()
    {
        _source.Mergeable = "CONFLICTING";
        var now = DateTimeOffset.UtcNow;

        Assert.Equal([_task.Id], await _requeue.RunAsync("run1", HeadA, now));
        Assert.Contains(_pool.List(), e => e.WorkItemId == _task.Id);
        var signal = Assert.Single(TaskSignal.Since(_events, DateTimeOffset.MinValue));
        Assert.Equal(TaskSignalKinds.PrConflict, signal.Kind);
        Assert.Contains("pull/7", signal.Summary, StringComparison.Ordinal);

        // The same main head: not queued again, even after the task left the pool.
        _pool.Remove(_task.Id);
        Assert.Empty(await _requeue.RunAsync("run1", HeadA, now));
        Assert.Empty(_pool.List());

        // A new main head queues it once more.
        Assert.Equal([_task.Id], await _requeue.RunAsync("run1", HeadB, now));
    }

    [Theory]
    [InlineData("MERGEABLE")]
    [InlineData("UNKNOWN")]
    [InlineData(null)]
    public async Task A_pull_request_that_merges_cleanly_or_is_not_known_yet_is_left_alone(string? mergeable)
    {
        _source.Mergeable = mergeable;

        Assert.Empty(await _requeue.RunAsync("run1", HeadA, DateTimeOffset.UtcNow));
        Assert.Empty(_pool.List());
        Assert.Empty(TaskSignal.Since(_events, DateTimeOffset.MinValue));
    }
}
