using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

public sealed class PoolRunHistoryTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 28, 1, 0, 0, TimeSpan.Zero);
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolRunHistoryStore _history;

    public PoolRunHistoryTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _history = new PoolRunHistoryStore(_workspace);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private PoolRunner Runner(PoolService pool, FakeTimeProvider clock, PoolRunOptions options, Func<string, ImplementResult>? implement = null) =>
        new(pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            (id, _) => Task.FromResult(implement?.Invoke(id) ?? new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id)),
            options);

    private PoolRunOptions Options(FakeTimeProvider clock, Func<PoolConfig>? config = null, PoolStateStore? state = null, Func<double?>? usage = null) => new()
    {
        Config = config ?? (() => new PoolConfig()),
        Unattended = false,
        Tasks = new FakeTasks(),
        State = state,
        History = _history,
        Clock = clock,
        UsagePercent = usage,
        IntegrationBranch = () => "integration/20261128",
        FinalPrUrl = () => "https://example.test/pr/7",
        PollInterval = TimeSpan.FromMilliseconds(20),
    };

    private PoolService Pool(params string[] ids)
    {
        var pool = new PoolService(_workspace, "demo");
        foreach (var id in ids)
        {
            pool.Add(id);
        }

        return pool;
    }

    [Fact]
    public async Task A_finished_run_writes_one_record_with_all_fields()
    {
        var clock = TestClock.At(T0);
        var pool = Pool("1", "2");
        var runner = Runner(pool, clock, Options(clock, usage: () => 12.5),
            id => id == "2" ? new ImplementResult(id, ImplementOutcome.Rejected, "no") : new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id));

        await runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        var record = Assert.Single(_history.List("demo"));
        Assert.Equal("demo", record.ProjectKey);
        Assert.Equal(PoolRunEnd.Done, record.EndState);
        Assert.Equal(T0, record.StartedAt);
        Assert.Equal(T0, record.FinishedAt);
        Assert.Equal("integration/20261128", record.IntegrationBranch);
        Assert.Equal("https://example.test/pr/7", record.FinalPrUrl);
        Assert.Equal((1, 1, 0, 0), (record.Done, record.Rejected, record.Parked, record.NeedsHuman));
        Assert.Equal(2, record.AgentRuns);
        Assert.Equal(12.5, record.WeeklyLimitShare);
        Assert.Contains("# Pool report", record.Report);
        Assert.Equal(record, _history.Get("demo", record.RunId));
    }

    [Fact]
    public async Task Optional_fields_are_null_when_unknown()
    {
        var clock = TestClock.At(T0);
        var options = new PoolRunOptions { Config = () => new PoolConfig(), History = _history, Clock = clock };
        await Runner(Pool("1"), clock, options).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        var record = Assert.Single(_history.List("demo"));
        Assert.Null(record.IntegrationBranch);
        Assert.Null(record.FinalPrUrl);
        Assert.Null(record.WeeklyLimitShare);
    }

    [Fact]
    public async Task A_run_that_finishes_its_queue_ends_Done()
    {
        var clock = TestClock.At(T0);
        await Runner(Pool("1"), clock, Options(clock)).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);
        Assert.Equal(PoolRunEnd.Done, Assert.Single(_history.List("demo")).EndState);
    }

    [Fact]
    public async Task A_run_that_hits_the_budget_ends_Stopped()
    {
        var clock = TestClock.At(T0);
        await Runner(Pool("1"), clock, Options(clock, usage: () => 99)).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);
        var record = Assert.Single(_history.List("demo"));
        Assert.Equal(PoolRunEnd.Stopped, record.EndState);
        Assert.Equal(0, record.Done);
    }

    [Fact]
    public async Task A_run_under_a_pause_ends_Paused()
    {
        var clock = TestClock.At(T0);
        var state = new PoolStateStore(_workspace, "demo");
        state.PauseByPerson(T0);
        await Runner(Pool("1"), clock, Options(clock, state: state)).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);
        Assert.Equal(PoolRunEnd.Paused, Assert.Single(_history.List("demo")).EndState);
    }

    [Fact]
    public async Task A_run_stopped_by_the_budget_while_an_unrelated_pause_is_active_ends_Stopped()
    {
        var clock = TestClock.At(T0);
        var state = new PoolStateStore(_workspace, "demo");
        var used = false;
        var runner = Runner(Pool("1", "2"), clock, Options(clock, state: state, usage: () => used ? 99 : 1), id =>
        {
            used = true;
            state.Pause("some infrastructure trouble", T0.AddHours(1), T0);
            return new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id);
        });

        var result = await runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        Assert.NotNull(result.StoppedBecause);
        Assert.NotNull(state.CurrentPause());
        Assert.Equal(PoolRunEnd.Stopped, Assert.Single(_history.List("demo")).EndState);
    }

    [Fact]
    public async Task A_run_that_dies_on_an_unexpected_error_ends_Failed()
    {
        var clock = TestClock.At(T0);
        await Runner(Pool("1"), clock, Options(clock, config: () => throw new InvalidOperationException("boom")))
            .RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);
        var record = Assert.Single(_history.List("demo"));
        Assert.Equal(PoolRunEnd.Failed, record.EndState);
        Assert.Contains("boom", record.Report);
    }

    [Fact]
    public async Task Two_runs_keep_separate_records_and_reports_and_POOL_REPORT_still_holds_the_latest()
    {
        var clock = TestClock.At(T0);
        var reports = Path.Combine(_temp, "report");
        await Runner(Pool("1"), clock, Options(clock)).RunAsync(null, reports, CancellationToken.None);
        var first = Assert.Single(_history.List("demo"));

        clock.Advance(TimeSpan.FromHours(2));
        await Runner(Pool("2", "3"), clock, Options(clock)).RunAsync(null, reports, CancellationToken.None);

        var all = _history.List("demo");
        Assert.Equal(2, all.Count);
        Assert.Equal(T0.AddHours(2), all[0].FinishedAt); // newest first
        Assert.Equal(first, all[1]); // the first record is unchanged
        Assert.NotEqual(first.RunId, all[0].RunId);
        Assert.Equal(1, all[1].Done);
        Assert.Equal(2, all[0].Done);
        Assert.Contains("- 1:", all[1].Report);
        Assert.DoesNotContain("- 2:", all[1].Report);
        Assert.Contains("- 2:", all[0].Report);
        Assert.Equal(all[0].Report, await File.ReadAllTextAsync(Path.Combine(reports, PoolRunner.ReportFileName)));
    }

    [Fact]
    public void Adding_the_same_run_twice_does_not_change_the_first_record()
    {
        var record = new PoolRunHistoryRecord("r1", "demo", T0, T0, PoolRunEnd.Done, null, null, 1, 0, 0, 0, 1, null, "first");
        _history.Add(record);
        _history.Add(record with { Report = "second", Done = 5 });
        Assert.Equal(record, _history.Get("demo", "r1"));
    }

    [Fact]
    public void Records_are_listed_per_project()
    {
        _history.Add(new PoolRunHistoryRecord("a", "demo", T0, T0, PoolRunEnd.Done, null, null, 0, 0, 0, 0, 0, null, "x"));
        _history.Add(new PoolRunHistoryRecord("b", "other", T0, T0, PoolRunEnd.Done, null, null, 0, 0, 0, 0, 0, null, "y"));
        Assert.Equal(["a"], _history.List("demo").Select(r => r.RunId));
        Assert.Null(_history.Get("demo", "b"));
    }
}
