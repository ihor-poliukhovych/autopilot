using Autopilot.Core.Runs;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

public sealed class PipelineRunLeaseTests : IDisposable
{
    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly PipelineRunStore _store;
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));

    public PipelineRunLeaseTests()
    {
        _store = new PipelineRunStore(new Ws(Path.Combine(_temp, "ws")), "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private PipelineRun NewRun() => _store.Create("42", _clock.GetUtcNow());

    [Fact]
    public void The_first_taker_gets_the_lease()
    {
        var run = NewRun();

        var lease = _store.TryTakeLease(run.Id, "worker-a", _clock.GetUtcNow(), Lease);

        Assert.NotNull(lease);
        Assert.Equal("worker-a", lease.Owner);
        Assert.Equal(_clock.GetUtcNow() + Lease, lease.ExpiresAt);
        Assert.Equal(lease, _store.GetLease(run.Id));
    }

    [Fact]
    public void A_second_taker_is_refused_while_the_lease_is_valid()
    {
        var run = NewRun();
        _store.TryTakeLease(run.Id, "worker-a", _clock.GetUtcNow(), Lease);
        _clock.Advance(TimeSpan.FromSeconds(59));

        Assert.Null(_store.TryTakeLease(run.Id, "worker-b", _clock.GetUtcNow(), Lease));
        Assert.Equal("worker-a", _store.GetLease(run.Id)!.Owner);
    }

    [Fact]
    public void An_expired_lease_can_be_taken_by_another_owner()
    {
        var run = NewRun();
        _store.TryTakeLease(run.Id, "worker-a", _clock.GetUtcNow(), Lease);
        _clock.Advance(Lease);

        var taken = _store.TryTakeLease(run.Id, "worker-b", _clock.GetUtcNow(), Lease);

        Assert.Equal("worker-b", taken?.Owner);
        Assert.Null(_store.Heartbeat(run.Id, "worker-a", _clock.GetUtcNow(), Lease));
    }

    [Fact]
    public void The_owner_taking_again_keeps_the_lease_and_extends_it()
    {
        var run = NewRun();
        var first = _store.TryTakeLease(run.Id, "worker-a", _clock.GetUtcNow(), Lease)!;
        _clock.Advance(TimeSpan.FromSeconds(30));

        var again = _store.TryTakeLease(run.Id, "worker-a", _clock.GetUtcNow(), Lease);

        Assert.NotNull(again);
        Assert.Equal(first.TakenAt, again.TakenAt);
        Assert.Equal(_clock.GetUtcNow() + Lease, again.ExpiresAt);
    }

    [Fact]
    public void A_heartbeat_extends_the_lease()
    {
        var run = NewRun();
        _store.TryTakeLease(run.Id, "worker-a", _clock.GetUtcNow(), Lease);
        _clock.Advance(TimeSpan.FromSeconds(50));

        var beat = _store.Heartbeat(run.Id, "worker-a", _clock.GetUtcNow(), Lease);

        Assert.NotNull(beat);
        Assert.Equal(_clock.GetUtcNow(), beat.HeartbeatAt);
        Assert.Equal(_clock.GetUtcNow() + Lease, beat.ExpiresAt);

        // 50 s after the start the first lease would end at 60 s; at 100 s the extended one is still valid.
        _clock.Advance(TimeSpan.FromSeconds(50));
        Assert.Null(_store.TryTakeLease(run.Id, "worker-b", _clock.GetUtcNow(), Lease));
    }

    [Fact]
    public void A_heartbeat_from_a_stranger_or_for_a_run_without_lease_is_refused()
    {
        var run = NewRun();
        Assert.Null(_store.Heartbeat(run.Id, "worker-a", _clock.GetUtcNow(), Lease));

        _store.TryTakeLease(run.Id, "worker-a", _clock.GetUtcNow(), Lease);
        Assert.Null(_store.Heartbeat(run.Id, "worker-b", _clock.GetUtcNow(), Lease));
    }

    [Fact]
    public void A_released_lease_can_be_taken_at_once_and_only_the_owner_releases()
    {
        var run = NewRun();
        _store.TryTakeLease(run.Id, "worker-a", _clock.GetUtcNow(), Lease);

        Assert.False(_store.ReleaseLease(run.Id, "worker-b"));
        Assert.True(_store.ReleaseLease(run.Id, "worker-a"));
        Assert.Null(_store.GetLease(run.Id));
        Assert.NotNull(_store.TryTakeLease(run.Id, "worker-b", _clock.GetUtcNow(), Lease));
    }

    [Fact]
    public void No_lease_for_a_finished_or_unknown_run()
    {
        var run = NewRun();
        _store.Transition(run.Id, RunState.Failed, _clock.GetUtcNow(), "task not found");

        Assert.Null(_store.TryTakeLease(run.Id, "worker-a", _clock.GetUtcNow(), Lease));
        Assert.Null(_store.TryTakeLease("nope", "worker-a", _clock.GetUtcNow(), Lease));
    }

    [Fact]
    public void A_fresh_run_is_not_stalled()
    {
        var run = NewRun();
        Assert.False(_store.IsStalled(run.Id, _clock.GetUtcNow(), Timeout));

        // Nobody started it: even a long wait is not a stall.
        _clock.Advance(TimeSpan.FromHours(5));
        Assert.False(_store.IsStalled(run.Id, _clock.GetUtcNow(), Timeout));

        var started = NewRun();
        _store.TryTakeLease(started.Id, "worker-a", _clock.GetUtcNow(), Lease);
        Assert.False(_store.IsStalled(started.Id, _clock.GetUtcNow(), Timeout));
    }

    [Fact]
    public void A_run_with_no_heartbeat_past_the_timeout_is_stalled()
    {
        var run = NewRun();
        _store.Transition(run.Id, RunState.Qualifying, _clock.GetUtcNow());
        _store.TryTakeLease(run.Id, "worker-a", _clock.GetUtcNow(), Lease);

        _clock.Advance(Timeout);
        Assert.False(_store.IsStalled(run.Id, _clock.GetUtcNow(), Timeout));

        _clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(_store.IsStalled(run.Id, _clock.GetUtcNow(), Timeout));
        Assert.Equal([run.Id], _store.StalledRuns(_clock.GetUtcNow(), Timeout).Select(r => r.Id));
    }

    [Fact]
    public void A_heartbeat_keeps_a_run_from_stalling()
    {
        var run = NewRun();
        _store.TryTakeLease(run.Id, "worker-a", _clock.GetUtcNow(), Lease);

        for (var i = 0; i < 5; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(45));
            Assert.NotNull(_store.Heartbeat(run.Id, "worker-a", _clock.GetUtcNow(), Lease));
        }

        Assert.False(_store.IsStalled(run.Id, _clock.GetUtcNow(), Timeout));
        _clock.Advance(TimeSpan.FromSeconds(91));
        Assert.True(_store.IsStalled(run.Id, _clock.GetUtcNow(), Timeout));
    }

    [Fact]
    public void Finished_waiting_and_released_runs_are_not_stalled()
    {
        var done = NewRun();
        _store.TryTakeLease(done.Id, "worker-a", _clock.GetUtcNow(), Lease);
        _store.Transition(done.Id, RunState.Failed, _clock.GetUtcNow());

        var waiting = NewRun();
        _store.Transition(waiting.Id, RunState.Qualifying, _clock.GetUtcNow());
        _store.TryTakeLease(waiting.Id, "worker-a", _clock.GetUtcNow(), Lease);
        _store.Transition(waiting.Id, RunState.NeedsHuman, _clock.GetUtcNow());

        var released = NewRun();
        _store.TryTakeLease(released.Id, "worker-a", _clock.GetUtcNow(), Lease);
        _store.ReleaseLease(released.Id, "worker-a");

        _clock.Advance(TimeSpan.FromHours(1));

        Assert.Empty(_store.StalledRuns(_clock.GetUtcNow(), Timeout));
    }

    [Fact]
    public void A_stalled_run_can_be_taken_over_and_is_then_not_stalled()
    {
        var run = NewRun();
        _store.TryTakeLease(run.Id, "worker-a", _clock.GetUtcNow(), Lease);
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.True(_store.IsStalled(run.Id, _clock.GetUtcNow(), Timeout));

        Assert.NotNull(_store.TryTakeLease(run.Id, "worker-b", _clock.GetUtcNow(), Lease));

        Assert.False(_store.IsStalled(run.Id, _clock.GetUtcNow(), Timeout));
    }

    [Fact]
    public void A_zero_length_lease_is_rejected()
    {
        var run = NewRun();
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.TryTakeLease(run.Id, "worker-a", _clock.GetUtcNow(), TimeSpan.Zero));
    }
}
