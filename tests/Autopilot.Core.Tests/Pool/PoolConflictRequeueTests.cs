using Autopilot.Core.Config;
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

        public string State { get; set; } = "OPEN";

        public string? Failure { get; set; }

        public Task<TaskPullRequestListing> ListAsync(string baseBranch, CancellationToken ct) =>
            Task.FromResult(Failure is not null ? TaskPullRequestListing.Failed(Failure)
                : new TaskPullRequestListing([new TaskPullRequest("#1 Add the thing", "https://github.com/acme/shop/pull/7", State, Head: "autopilot/1", Mergeable: Mergeable)], null));
    }

    private PoolMergedPullRequests Merged() => new(_tasks, new RunStore(_workspace, "shop"), _pool, null,
        new Autopilot.Core.PullRequests.AutoMergeStore(_workspace.ProjectFolder("shop")), _source, "main",
        (released, ct) => new MergedTaskCloser(_tasks, new RunStore(_workspace, "shop"), new PoolStateStore(_workspace, "shop"), _pool,
            new Autopilot.Core.Git.GitClient(_temp), "main").CloseAsync(released, ct));

    private async Task<(Task<PoolRunResult> Run, List<string> Starts)> StartPoolAsync(bool concurrencyBusy = false, Func<Task>? whileBusy = null)
    {
        var starts = new List<string>();
        var merged = Merged();
        var release = new TaskCompletionSource();
        if (concurrencyBusy)
        {
            _pool.Add("busy");
        }

        var run = new PoolRunner(_pool, new RunStore(_workspace, "shop"), new ProjectRunLock(_workspace, _ => false, () => 1, TimeProvider.System), "shop",
            async (id, _) =>
            {
                lock (starts)
                {
                    starts.Add(id);
                }

                if (id == "busy")
                {
                    await release.Task;
                }

                return new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id);
            },
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Concurrency = 1 },
                PollInterval = TimeSpan.FromMilliseconds(20),
                HeartbeatInterval = TimeSpan.FromMilliseconds(20),
                MergedCheckInterval = TimeSpan.Zero,
                MergedCheck = (ids, autoOnly, token) => merged.RunAsync(ids, autoOnly, token),
                State = new PoolStateStore(_workspace, "shop"),
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);
        if (concurrencyBusy)
        {
            await Autopilot.TestSupport.Wait.UntilAsync(() => { lock (starts) { return starts.Contains("busy"); } }, "the busy task to start");
            _pool.Add(_task.Id);
            await Autopilot.TestSupport.Wait.UntilAsync(() => _pool.List().All(e => e.WorkItemId != _task.Id), "the merged task to leave the queue");
            if (whileBusy is not null)
            {
                await whileBusy();
            }

            release.SetResult();
        }

        return (run, starts);
    }

    [Fact]
    public async Task A_merged_auto_merge_pull_request_closes_a_queued_task_even_when_every_slot_is_busy()
    {
        _source.State = "MERGED";
        new Autopilot.Core.PullRequests.AutoMergeStore(_workspace.ProjectFolder("shop")).Set(_task.Id, new Autopilot.Core.PullRequests.AutoMergeDecision(true, "no risk path"));

        var (run, starts) = await StartPoolAsync(concurrencyBusy: true, whileBusy: async () =>
        {
            // Put back with a newer time while the run is alive: it is closed again and never started.
            await Autopilot.TestSupport.Wait.UntilAsync(() => _tasks.Get(_task.Number)!.Closed, "the merged task to be closed");
            _tasks.Reopen(_task.Number);
            _pool.Add(_task.Id);
            await Autopilot.TestSupport.Wait.UntilAsync(() => _tasks.Get(_task.Number)!.Closed && _pool.List().All(e => e.WorkItemId != _task.Id), "the put-back merged task to be closed again");
        });
        await run;

        Assert.DoesNotContain(_task.Id, starts);
        Assert.DoesNotContain(_pool.List(), e => e.WorkItemId == _task.Id);
        Assert.True(_tasks.Get(_task.Number)!.Closed);
        Assert.Contains(_tasks.Show(_task.Number)!.History, h => h.Summary == "Merged by auto-merge (#7)");
    }

    [Fact]
    public async Task A_merged_pull_request_of_a_task_without_auto_merge_is_closed_before_it_starts_with_the_released_path()
    {
        _source.State = "MERGED";
        _pool.Add(_task.Id);

        var (run, starts) = await StartPoolAsync();
        await run;

        Assert.Empty(starts);
        Assert.True(_tasks.Get(_task.Number)!.Closed);
        Assert.Contains(_tasks.Show(_task.Number)!.History, h => h.Summary.Contains("pull/7", StringComparison.Ordinal));
        Assert.DoesNotContain(_tasks.Show(_task.Number)!.History, h => h.Summary.StartsWith("Merged by auto-merge", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("OPEN", null)]
    [InlineData("MERGED", "gh is not available")]
    public async Task An_open_pull_request_or_a_failed_lookup_leaves_the_task_queued_and_it_starts(string state, string? failure)
    {
        _source.State = state;
        _source.Failure = failure;
        _pool.Add(_task.Id);

        var (run, starts) = await StartPoolAsync();
        await run;

        Assert.Equal([_task.Id], starts);
        Assert.False(_tasks.Get(_task.Number)!.Closed);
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
