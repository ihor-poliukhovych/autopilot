using Autopilot.Core.Runs;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

public sealed class PipelineRunStoreTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly PipelineRunStore _store;
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    public PipelineRunStoreTests()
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

    public static TheoryData<RunState, RunState> LegalMoves()
    {
        var data = new TheoryData<RunState, RunState>();
        foreach (var from in Enum.GetValues<RunState>())
        {
            foreach (var to in RunStateMachine.LegalFrom(from))
            {
                data.Add(from, to);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(LegalMoves))]
    public void Every_listed_move_is_legal(RunState from, RunState to)
    {
        Assert.True(RunStateMachine.CanMove(from, to));
        Assert.Equal(to, RunStateMachine.Move(from, to));
    }

    [Theory]
    [InlineData(RunState.Created, RunState.Implementing)]
    [InlineData(RunState.Created, RunState.Created)]
    [InlineData(RunState.Qualifying, RunState.Implementing)]
    [InlineData(RunState.NeedsHuman, RunState.Implementing)]
    [InlineData(RunState.Qualified, RunState.Qualifying)]
    [InlineData(RunState.Implemented, RunState.Qualifying)]
    [InlineData(RunState.Failed, RunState.Qualifying)]
    [InlineData(RunState.Failed, RunState.Created)]
    public void Illegal_moves_are_rejected(RunState from, RunState to)
    {
        Assert.False(RunStateMachine.CanMove(from, to));
        var error = Assert.Throws<IllegalTransitionException>(() => RunStateMachine.Move(from, to));
        Assert.Equal(from, error.From);
        Assert.Equal(to, error.To);
    }

    [Fact]
    public void Implementing_can_wait_for_a_person_and_the_other_moves_stay()
    {
        Assert.True(RunStateMachine.CanMove(RunState.Implementing, RunState.NeedsHuman));
        Assert.Equal(
            [RunState.Implemented, RunState.NeedsHuman, RunState.Failed],
            RunStateMachine.LegalFrom(RunState.Implementing));
        Assert.Equal([RunState.Qualifying, RunState.Failed], RunStateMachine.LegalFrom(RunState.NeedsHuman));
    }

    [Fact]
    public void Terminal_states_have_no_moves()
    {
        Assert.True(RunStateMachine.IsTerminal(RunState.Implemented));
        Assert.True(RunStateMachine.IsTerminal(RunState.Failed));
        Assert.False(RunStateMachine.IsTerminal(RunState.NeedsHuman));
    }

    [Theory]
    [InlineData(RunState.Created, NextStep.Qualify)]
    [InlineData(RunState.Qualifying, NextStep.Qualify)]
    [InlineData(RunState.Qualified, NextStep.Implement)]
    [InlineData(RunState.NeedsHuman, NextStep.WaitForPerson)]
    [InlineData(RunState.Implementing, NextStep.Implement)]
    [InlineData(RunState.Implemented, NextStep.None)]
    [InlineData(RunState.Failed, NextStep.None)]
    public void Next_step_is_fixed_per_state(RunState state, NextStep expected)
    {
        Assert.Equal(expected, RunStateMachine.NextStepFor(state));
        Assert.Equal(expected, RunStateMachine.NextStepFor(state));
    }

    [Fact]
    public void Next_step_is_defined_for_every_state()
    {
        foreach (var state in Enum.GetValues<RunState>())
        {
            _ = RunStateMachine.NextStepFor(state);
        }
    }

    [Fact]
    public void A_new_run_starts_created_and_logs_its_creation()
    {
        var run = _store.Create("42", T0);

        Assert.Equal(RunState.Created, run.State);
        Assert.Equal(NextStep.Qualify, run.NextStep);
        var events = _store.Events(run.Id);
        var created = Assert.Single(events);
        Assert.Null(created.FromState);
        Assert.Equal(RunState.Created, created.ToState);
        Assert.Equal(T0, created.At);
    }

    [Fact]
    public void Transitions_are_stored_and_read_back_in_order()
    {
        var run = _store.Create("42", T0);

        _store.Transition(run.Id, RunState.Qualifying, T0.AddMinutes(1));
        _store.Transition(run.Id, RunState.NeedsHuman, T0.AddMinutes(2), "which base?");
        _store.Transition(run.Id, RunState.Qualifying, T0.AddMinutes(3));
        var last = _store.Transition(run.Id, RunState.Qualified, T0.AddMinutes(4));

        Assert.Equal(RunState.Qualified, last.State);
        var stored = _store.Get(run.Id)!;
        Assert.Equal(RunState.Qualified, stored.State);
        Assert.Equal(NextStep.Implement, stored.NextStep);
        Assert.Equal(T0.AddMinutes(4), stored.UpdatedAt);
        Assert.Equal(
            [
                (null, RunState.Created, null),
                ((RunState?)RunState.Created, RunState.Qualifying, null),
                (RunState.Qualifying, RunState.NeedsHuman, "which base?"),
                (RunState.NeedsHuman, RunState.Qualifying, null),
                (RunState.Qualifying, RunState.Qualified, null),
            ],
            _store.Events(run.Id).Select(e => (e.FromState, e.ToState, e.Note)).ToArray());
    }

    [Fact]
    public void An_illegal_transition_throws_and_leaves_state_and_log_unchanged()
    {
        var run = _store.Create("42", T0);

        Assert.Throws<IllegalTransitionException>(() => _store.Transition(run.Id, RunState.Implementing, T0.AddMinutes(1)));

        Assert.Equal(RunState.Created, _store.Get(run.Id)!.State);
        Assert.Single(_store.Events(run.Id));
    }

    [Fact]
    public void A_finished_run_accepts_no_more_moves()
    {
        var run = _store.Create("42", T0);
        _store.Transition(run.Id, RunState.Failed, T0.AddMinutes(1), "task not found");

        Assert.Throws<IllegalTransitionException>(() => _store.Transition(run.Id, RunState.Qualifying, T0.AddMinutes(2)));
        Assert.Equal(2, _store.Events(run.Id).Count);
    }

    [Fact]
    public void Unknown_run_is_reported()
    {
        Assert.Null(_store.Get("nope"));
        Assert.Throws<KeyNotFoundException>(() => _store.Transition("nope", RunState.Qualifying, T0));
        Assert.Empty(_store.Events("nope"));
    }

    [Fact]
    public void Logs_of_two_runs_stay_apart()
    {
        var a = _store.Create("1", T0);
        var b = _store.Create("2", T0);
        _store.Transition(a.Id, RunState.Qualifying, T0.AddMinutes(1));

        Assert.Equal(2, _store.Events(a.Id).Count);
        Assert.Single(_store.Events(b.Id));
    }
}
