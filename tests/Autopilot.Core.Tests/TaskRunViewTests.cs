using Autopilot.Core.Runs;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>The read model the pages use for the current run of a task (ADR 0202).</summary>
public sealed class TaskRunViewTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly PipelineRunStore _store;
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    public TaskRunViewTests() => _store = new PipelineRunStore(new Ws(Path.Combine(_temp, "ws")), "demo");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private PipelineRun Run(string task, params RunState[] path)
    {
        var run = _store.CreateForAttempt(task, "pool-1", T0);
        return path.Aggregate(run, (r, s) => _store.Transition(r.Id, s, T0.AddMinutes(1)));
    }

    [Fact]
    public void A_task_with_no_run_has_no_view()
    {
        Assert.Null(TaskRunView.Read(_store, "9", isLive: true));
    }

    [Fact]
    public void The_current_run_is_the_newest_of_the_task_and_CurrentByTask_gives_one_per_task()
    {
        Run("1", RunState.Parked);
        var second = Run("1", RunState.Triaging);
        var other = Run("2");

        var current = _store.CurrentByTask();

        Assert.Equal(second.Id, current["1"].Id);
        Assert.Equal(2, current["1"].Attempt);
        Assert.Equal(other.Id, current["2"].Id);
        Assert.Equal(second.Id, TaskRunView.Read(_store, "1", true)!.Run.Id);
    }

    [Fact]
    public void A_run_at_a_step_with_no_live_worker_shows_as_stopped_at_that_step()
    {
        Run("1", RunState.Triaging, RunState.Triaged, RunState.Building);

        var live = TaskRunView.Read(_store, "1", isLive: true)!;
        var dead = TaskRunView.Read(_store, "1", isLive: false)!;

        Assert.Equal(RunState.Building, live.Shown);
        Assert.False(live.Stale);
        Assert.Equal(RunState.Stopped, dead.Shown);
        Assert.True(dead.Stale);
        Assert.Equal(RunState.Building, dead.Step);
        Assert.NotNull(dead.Reason);
    }

    [Fact]
    public void A_stopped_run_remembers_the_step_it_stopped_at()
    {
        var run = Run("1", RunState.Triaging, RunState.Triaged, RunState.Building, RunState.Approving);
        _store.Transition(run.Id, RunState.Stopped, T0.AddMinutes(9), null, "paused");

        var view = TaskRunView.Read(_store, "1", isLive: false)!;

        Assert.Equal(RunState.Stopped, view.Shown);
        Assert.False(view.Stale);
        Assert.Equal(RunState.Approving, view.Step);
        Assert.Equal("paused", view.Reason);
    }

    [Theory]
    [InlineData(RunState.Parked)]
    [InlineData(RunState.NeedsHuman)]
    public void A_run_that_ended_its_attempt_is_not_stale_without_a_worker(RunState end)
    {
        Run("1", RunState.Triaging, end);

        var view = TaskRunView.Read(_store, "1", isLive: false)!;

        Assert.False(view.Stale);
        Assert.Equal(end, view.Shown);
    }
}
