using Autopilot.Core.Runs;

namespace Autopilot.Core.Tests;

/// <summary>The move table of the run model (ADR 0202), pinned as written.</summary>
public sealed class RunStateMachineTests
{
    private static readonly RunState[] Endings = [RunState.Parked, RunState.Stopped, RunState.Failed, RunState.Done];

    private static RunState[] With(params RunState[] states) => [.. states, .. Endings];

    public static TheoryData<RunState, RunState[]> Table() => new()
    {
        { RunState.Created, With(RunState.Triaging, RunState.Researching, RunState.WaitingToMerge, RunState.Merging) },
        { RunState.Triaging, With(RunState.Triaged, RunState.NeedsHuman) },
        { RunState.Triaged, With(RunState.Building, RunState.Researching, RunState.NeedsHuman) },
        { RunState.NeedsHuman, [RunState.Triaging, RunState.Failed] },
        { RunState.Building, With(RunState.Built, RunState.Approving, RunState.Researching, RunState.NeedsHuman) },
        { RunState.Built, [] },
        { RunState.Researching, Endings },
        { RunState.Approving, With(RunState.Building, RunState.WaitingToMerge, RunState.Merging, RunState.NeedsHuman) },
        { RunState.WaitingToMerge, With(RunState.Merging, RunState.Building) },
        { RunState.Merging, With(RunState.Building) },
        { RunState.Parked, [] },
        { RunState.Stopped, [] },
        { RunState.Failed, [] },
        { RunState.Done, [] },
    };

    [Theory]
    [MemberData(nameof(Table))]
    public void Every_state_allows_exactly_the_moves_of_the_table(RunState from, RunState[] allowed)
    {
        foreach (var to in Enum.GetValues<RunState>())
        {
            if (allowed.Contains(to))
            {
                Assert.Equal(to, RunStateMachine.Move(from, to));
            }
            else
            {
                var error = Assert.Throws<IllegalTransitionException>(() => RunStateMachine.Move(from, to));
                Assert.Equal(from, error.From);
                Assert.Equal(to, error.To);
            }
        }

        Assert.Equal(allowed.Order(), RunStateMachine.LegalFrom(from).Order());
    }

    [Fact]
    public void The_table_covers_every_state()
    {
        Assert.Equal(Enum.GetValues<RunState>().Length, Table().Count);
    }

    [Fact]
    public void Stopped_failed_done_and_built_are_terminal_and_parked_and_needs_human_only_end_the_attempt()
    {
        foreach (var state in Enum.GetValues<RunState>())
        {
            var terminal = state is RunState.Stopped or RunState.Failed or RunState.Done or RunState.Built;
            Assert.Equal(terminal, RunStateMachine.IsTerminal(state));
            Assert.Equal(terminal || state is RunState.Parked or RunState.NeedsHuman, RunStateMachine.EndsAttempt(state));
        }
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
    public void Next_step_of_every_state(RunState state, NextStep expected) =>
        Assert.Equal(expected, RunStateMachine.NextStepFor(state));

    [Fact]
    public void Every_state_has_a_next_step_and_a_terminal_state_has_none_to_run()
    {
        foreach (var state in Enum.GetValues<RunState>())
        {
            var step = RunStateMachine.NextStepFor(state);
            if (RunStateMachine.IsTerminal(state))
            {
                Assert.Equal(NextStep.None, step);
            }
        }
    }
}
