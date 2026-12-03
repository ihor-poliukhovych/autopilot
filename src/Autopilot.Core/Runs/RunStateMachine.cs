namespace Autopilot.Core.Runs;

/// <summary>The state of one pipeline run (task 576, slice 1). Later slices add the states of their steps.</summary>
public enum RunState
{
    Created,
    Qualifying,
    Qualified,
    NeedsHuman,
    Implementing,
    Implemented,
    Failed,
}

/// <summary>What the pipeline does next for a run in a given state.</summary>
public enum NextStep
{
    /// <summary>Run (or resume) the Qualify stage.</summary>
    Qualify,

    /// <summary>Nothing to run: a person has to answer first.</summary>
    WaitForPerson,

    /// <summary>Run (or resume) the Implement stage.</summary>
    Implement,

    /// <summary>The run is over.</summary>
    None,
}

/// <summary>The thrown error for a move the state machine does not allow.</summary>
public sealed class IllegalTransitionException(RunState from, RunState to)
    : InvalidOperationException($"A run cannot move from {from} to {to}.")
{
    public RunState From { get; } = from;

    public RunState To { get; } = to;
}

/// <summary>The legal moves between run states, and the next step of each state. Pure: no clock, no storage.</summary>
public static class RunStateMachine
{
    private static readonly IReadOnlyDictionary<RunState, RunState[]> Moves = new Dictionary<RunState, RunState[]>
    {
        [RunState.Created] = [RunState.Qualifying, RunState.Failed],
        [RunState.Qualifying] = [RunState.Qualified, RunState.NeedsHuman, RunState.Failed],
        [RunState.Qualified] = [RunState.Implementing, RunState.Failed],
        [RunState.NeedsHuman] = [RunState.Qualifying, RunState.Failed],
        [RunState.Implementing] = [RunState.Implemented, RunState.NeedsHuman, RunState.Failed],
        [RunState.Implemented] = [],
        [RunState.Failed] = [],
    };

    public static IReadOnlyList<RunState> LegalFrom(RunState from) => Moves[from];

    public static bool CanMove(RunState from, RunState to) => Moves[from].Contains(to);

    /// <summary>Returns <paramref name="to"/> when the move is legal, else throws <see cref="IllegalTransitionException"/>.</summary>
    public static RunState Move(RunState from, RunState to) =>
        CanMove(from, to) ? to : throw new IllegalTransitionException(from, to);

    public static bool IsTerminal(RunState state) => Moves[state].Length == 0;

    /// <summary>The same state always gives the same step.</summary>
    public static NextStep NextStepFor(RunState state) => state switch
    {
        RunState.Created or RunState.Qualifying => NextStep.Qualify,
        RunState.NeedsHuman => NextStep.WaitForPerson,
        RunState.Qualified or RunState.Implementing => NextStep.Implement,
        RunState.Implemented or RunState.Failed => NextStep.None,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };
}
