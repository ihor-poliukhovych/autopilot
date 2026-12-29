namespace Autopilot.Core.Runs;

/// <summary>
/// The state of one run of a task (ADR 0202): the steps of the pool and the ways an attempt ends.
/// The names of the first slice stay, because stored runs and other code already use them.
/// </summary>
public enum RunState
{
    Created,
    Triaging,
    Triaged,
    NeedsHuman,
    Building,
    Built,
    Failed,

    /// <summary>The research agent, or the read-only investigation of a question, works.</summary>
    Researching,

    /// <summary>The reviewers and the gate look at the change.</summary>
    Approving,

    /// <summary>The change passed the gate and waits for the merge lock.</summary>
    WaitingToMerge,

    /// <summary>The change is merged into the integration branch and the merge is checked.</summary>
    Merging,

    /// <summary>The attempt ended and the task is left for the re-check or a person; the next pool pick starts a new run.</summary>
    Parked,

    /// <summary>The pool stopped the attempt (a pause, a budget end, an infrastructure error); the work is saved.</summary>
    Stopped,

    /// <summary>The task is finished.</summary>
    Done,
}

/// <summary>What the pipeline does next for a run in a given state.</summary>
public enum NextStep
{
    /// <summary>Run (or resume) the Triage stage.</summary>
    Triage,

    /// <summary>Nothing to run: a person has to answer first.</summary>
    WaitForPerson,

    /// <summary>Run (or resume) the Build stage.</summary>
    Build,

    /// <summary>The run is over.</summary>
    None,

    /// <summary>Run (or resume) the research or the investigation.</summary>
    Research,

    /// <summary>Run (or resume) the review and the gate.</summary>
    Approve,

    /// <summary>Merge the approved change.</summary>
    Merge,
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
    // The four ways an attempt that is still going can end.
    private static readonly RunState[] Endings = [RunState.Parked, RunState.Stopped, RunState.Failed, RunState.Done];

    private static readonly IReadOnlyDictionary<RunState, RunState[]> Moves = new Dictionary<RunState, RunState[]>
    {
        [RunState.Created] = [RunState.Triaging, RunState.Researching, RunState.WaitingToMerge, RunState.Merging, .. Endings],
        [RunState.Triaging] = [RunState.Triaged, RunState.NeedsHuman, .. Endings],
        [RunState.Triaged] = [RunState.Building, RunState.Researching, RunState.NeedsHuman, .. Endings],
        [RunState.NeedsHuman] = [RunState.Triaging, RunState.Failed],
        [RunState.Building] = [RunState.Built, RunState.Approving, RunState.Researching, RunState.NeedsHuman, .. Endings],
        [RunState.Built] = [],
        [RunState.Researching] = [.. Endings],
        [RunState.Approving] = [RunState.Building, RunState.WaitingToMerge, RunState.Merging, RunState.NeedsHuman, .. Endings],
        [RunState.WaitingToMerge] = [RunState.Merging, RunState.Building, .. Endings],
        [RunState.Merging] = [RunState.Building, .. Endings],
        [RunState.Parked] = [],
        [RunState.Stopped] = [],
        [RunState.Failed] = [],
        [RunState.Done] = [],
    };

    public static IReadOnlyList<RunState> LegalFrom(RunState from) => Moves[from];

    public static bool CanMove(RunState from, RunState to) => Moves[from].Contains(to);

    /// <summary>Returns <paramref name="to"/> when the move is legal, else throws <see cref="IllegalTransitionException"/>.</summary>
    public static RunState Move(RunState from, RunState to) =>
        CanMove(from, to) ? to : throw new IllegalTransitionException(from, to);

    /// <summary>
    /// A finished run: it never moves again. <see cref="RunState.Parked"/> has no moves either but ends the attempt
    /// only (see <see cref="EndsAttempt"/>): the next pool pick starts a new run.
    /// </summary>
    public static bool IsTerminal(RunState state) =>
        state is RunState.Built or RunState.Failed or RunState.Stopped or RunState.Done;

    /// <summary>The attempt is over: the run is terminal, or it waits for a person (needs-human) or for the re-check (parked).</summary>
    public static bool EndsAttempt(RunState state) => IsTerminal(state) || state is RunState.NeedsHuman or RunState.Parked;

    /// <summary>The same state always gives the same step.</summary>
    public static NextStep NextStepFor(RunState state) => state switch
    {
        RunState.Created or RunState.Triaging => NextStep.Triage,
        RunState.NeedsHuman or RunState.Parked => NextStep.WaitForPerson,
        RunState.Triaged or RunState.Building => NextStep.Build,
        RunState.Researching => NextStep.Research,
        RunState.Approving => NextStep.Approve,
        RunState.WaitingToMerge or RunState.Merging => NextStep.Merge,
        RunState.Built or RunState.Failed or RunState.Stopped or RunState.Done => NextStep.None,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };
}
