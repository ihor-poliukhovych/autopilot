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
    [InlineData(RunState.Created, RunState.Building)]
    [InlineData(RunState.Created, RunState.Approving)]
    [InlineData(RunState.Created, RunState.Created)]
    [InlineData(RunState.Triaging, RunState.Building)]
    [InlineData(RunState.NeedsHuman, RunState.Building)]
    [InlineData(RunState.Triaged, RunState.Triaging)]
    [InlineData(RunState.Built, RunState.Triaging)]
    [InlineData(RunState.Failed, RunState.Triaging)]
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
        Assert.True(RunStateMachine.CanMove(RunState.Building, RunState.NeedsHuman));
        Assert.Equal(
            [RunState.Built, RunState.Approving, RunState.Researching, RunState.NeedsHuman, RunState.Parked, RunState.Stopped, RunState.Failed, RunState.Done],
            RunStateMachine.LegalFrom(RunState.Building));
        Assert.Equal([RunState.Triaging, RunState.Failed], RunStateMachine.LegalFrom(RunState.NeedsHuman));
    }

    [Fact]
    public void Terminal_states_have_no_moves()
    {
        Assert.True(RunStateMachine.IsTerminal(RunState.Built));
        Assert.True(RunStateMachine.IsTerminal(RunState.Failed));
        Assert.True(RunStateMachine.IsTerminal(RunState.Stopped));
        Assert.True(RunStateMachine.IsTerminal(RunState.Done));
        Assert.False(RunStateMachine.IsTerminal(RunState.NeedsHuman));
        Assert.False(RunStateMachine.IsTerminal(RunState.Parked));
    }

    [Theory]
    [InlineData(RunState.Created, NextStep.Triage)]
    [InlineData(RunState.Triaging, NextStep.Triage)]
    [InlineData(RunState.Triaged, NextStep.Build)]
    [InlineData(RunState.NeedsHuman, NextStep.WaitForPerson)]
    [InlineData(RunState.Building, NextStep.Build)]
    [InlineData(RunState.Built, NextStep.None)]
    [InlineData(RunState.Failed, NextStep.None)]
    [InlineData(RunState.Researching, NextStep.Research)]
    [InlineData(RunState.Approving, NextStep.Approve)]
    [InlineData(RunState.WaitingToMerge, NextStep.Merge)]
    [InlineData(RunState.Merging, NextStep.Merge)]
    [InlineData(RunState.Parked, NextStep.WaitForPerson)]
    [InlineData(RunState.Stopped, NextStep.None)]
    [InlineData(RunState.Done, NextStep.None)]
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
        Assert.Equal(NextStep.Triage, run.NextStep);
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

        _store.Transition(run.Id, RunState.Triaging, T0.AddMinutes(1));
        _store.Transition(run.Id, RunState.NeedsHuman, T0.AddMinutes(2), "which base?");
        _store.Transition(run.Id, RunState.Triaging, T0.AddMinutes(3));
        var last = _store.Transition(run.Id, RunState.Triaged, T0.AddMinutes(4));

        Assert.Equal(RunState.Triaged, last.State);
        var stored = _store.Get(run.Id)!;
        Assert.Equal(RunState.Triaged, stored.State);
        Assert.Equal(NextStep.Build, stored.NextStep);
        Assert.Equal(T0.AddMinutes(4), stored.UpdatedAt);
        Assert.Equal(
            [
                (null, RunState.Created, null),
                ((RunState?)RunState.Created, RunState.Triaging, null),
                (RunState.Triaging, RunState.NeedsHuman, "which base?"),
                (RunState.NeedsHuman, RunState.Triaging, null),
                (RunState.Triaging, RunState.Triaged, null),
            ],
            _store.Events(run.Id).Select(e => (e.FromState, e.ToState, e.Note)).ToArray());
    }

    [Fact]
    public void An_illegal_transition_throws_and_leaves_state_and_log_unchanged()
    {
        var run = _store.Create("42", T0);

        Assert.Throws<IllegalTransitionException>(() => _store.Transition(run.Id, RunState.Approving, T0.AddMinutes(1)));

        Assert.Equal(RunState.Created, _store.Get(run.Id)!.State);
        Assert.Single(_store.Events(run.Id));
    }

    [Fact]
    public void A_finished_run_accepts_no_more_moves()
    {
        var run = _store.Create("42", T0);
        _store.Transition(run.Id, RunState.Failed, T0.AddMinutes(1), "task not found");

        Assert.Throws<IllegalTransitionException>(() => _store.Transition(run.Id, RunState.Triaging, T0.AddMinutes(2)));
        Assert.Equal(2, _store.Events(run.Id).Count);
    }

    [Fact]
    public void A_run_of_an_attempt_has_the_attempt_number_the_pool_run_and_the_reason_it_ended()
    {
        var first = _store.CreateForAttempt("42", "pool-a", T0);
        _store.Transition(first.Id, RunState.Triaging, T0.AddMinutes(1));
        _store.Transition(first.Id, RunState.Parked, T0.AddMinutes(2), null, "It failed 2 times.");
        var second = _store.CreateForAttempt("42", "pool-b", T0.AddMinutes(10));
        var other = _store.CreateForAttempt("43", "pool-b", T0.AddMinutes(10));

        Assert.Equal([1, 2], _store.ForTask("42").Select(r => r.Attempt).ToArray());
        Assert.Equal(1, other.Attempt);
        var stored = _store.Get(first.Id)!;
        Assert.Equal("pool-a", stored.PoolRunId);
        Assert.Equal("It failed 2 times.", stored.EndedReason);
        Assert.Equal(RunState.Parked, stored.State);
        Assert.Equal(second.Id, _store.Current("42")!.Id);
        Assert.Null(_store.Current("nothing"));
        Assert.Single(_store.Events(second.Id));
    }

    [Fact]
    public void A_move_without_a_reason_keeps_the_reason_already_stored()
    {
        var run = _store.CreateForAttempt("42", null, T0);
        _store.Transition(run.Id, RunState.Triaging, T0.AddMinutes(1), null, "why");
        _store.Transition(run.Id, RunState.Triaged, T0.AddMinutes(2));

        Assert.Equal("why", _store.Get(run.Id)!.EndedReason);
    }

    [Fact]
    public void A_run_made_by_Create_has_no_attempt_and_the_next_attempt_counts_it()
    {
        var plain = _store.Create("42", T0);

        Assert.Null(plain.Attempt);
        Assert.Null(_store.Get(plain.Id)!.Attempt);
        Assert.Equal(2, _store.CreateForAttempt("42", "p", T0.AddMinutes(1)).Attempt);
    }

    [Fact]
    public void A_workspace_at_migration_041_opens_with_the_run_model_columns_and_keeps_its_runs()
    {
        var run = _store.Create("42", T0);
        using (var connection = new Ws(Path.Combine(_temp, "ws")).Open())
        {
            // Back to the shape of 041: no columns, no index, and the version says so.
            Autopilot.Core.Workspace.Db.Execute(connection, "DROP INDEX ix_pipeline_runs_task");
            Autopilot.Core.Workspace.Db.Execute(connection, "ALTER TABLE pipeline_runs DROP COLUMN attempt");
            Autopilot.Core.Workspace.Db.Execute(connection, "ALTER TABLE pipeline_runs DROP COLUMN pool_run_id");
            Autopilot.Core.Workspace.Db.Execute(connection, "ALTER TABLE pipeline_runs DROP COLUMN ended_reason");
            Autopilot.Core.Workspace.Db.Execute(connection, "DELETE FROM schema_version WHERE version > 41");
        }

        var reopened = new PipelineRunStore(new Ws(Path.Combine(_temp, "ws")), "demo");

        Assert.Equal(RunState.Created, reopened.Get(run.Id)!.State);
        var next = reopened.CreateForAttempt("42", "p", T0.AddMinutes(1));
        Assert.Equal(2, next.Attempt);
        Assert.Equal("p", reopened.Get(next.Id)!.PoolRunId);
    }

    [Fact]
    public void Unknown_run_is_reported()
    {
        Assert.Null(_store.Get("nope"));
        Assert.Throws<KeyNotFoundException>(() => _store.Transition("nope", RunState.Triaging, T0));
        Assert.Empty(_store.Events("nope"));
    }

    [Fact]
    public void Logs_of_two_runs_stay_apart()
    {
        var a = _store.Create("1", T0);
        var b = _store.Create("2", T0);
        _store.Transition(a.Id, RunState.Triaging, T0.AddMinutes(1));

        Assert.Equal(2, _store.Events(a.Id).Count);
        Assert.Single(_store.Events(b.Id));
    }

    [Fact]
    public void A_stopped_run_resumes_in_the_state_it_was_stopped_in()
    {
        var run = _store.CreateForAttempt("1", "p", T0);
        _store.Transition(run.Id, RunState.Triaging, T0.AddMinutes(1));
        _store.Transition(run.Id, RunState.Triaged, T0.AddMinutes(2));
        _store.Transition(run.Id, RunState.Building, T0.AddMinutes(3));
        _store.Transition(run.Id, RunState.Stopped, T0.AddMinutes(4), null, "cancelled");

        var back = _store.Resume(run.Id, T0.AddMinutes(5));

        Assert.NotNull(back);
        Assert.Equal(RunState.Building, back.State);
        Assert.Null(back.EndedReason);
        Assert.Equal(RunState.Building, _store.Get(run.Id)!.State);
        Assert.Equal((RunState.Stopped, RunState.Building), (_store.Events(run.Id)[^1].FromState!.Value, _store.Events(run.Id)[^1].ToState));
    }

    [Fact]
    public void Only_a_stopped_run_resumes()
    {
        var run = _store.CreateForAttempt("1", "p", T0);
        Assert.Null(_store.Resume(run.Id, T0));
        _store.Transition(run.Id, RunState.Parked, T0.AddMinutes(1));
        Assert.Null(_store.Resume(run.Id, T0.AddMinutes(2)));
        Assert.Null(_store.Resume("nope", T0));
    }
}
