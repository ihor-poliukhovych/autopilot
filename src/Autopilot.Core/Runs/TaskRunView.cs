namespace Autopilot.Core.Runs;

/// <summary>
/// What the pages show of the current run of a task (ADR 0202): the newest <c>pipeline_runs</c> row of the task, and whether
/// the pool still works on it. <see cref="Live"/> is decided by the caller from the pool's heartbeat and the task's slot;
/// a run that has not ended but has no live worker (a killed pool leaves such a run, ADR 0202 "Bad") is shown as
/// <see cref="RunState.Stopped"/>, never as running.
/// </summary>
public sealed record TaskRunView(PipelineRun Run, bool Live, RunState? EndedAt = null)
{
    /// <summary>The state the run has in the table.</summary>
    public RunState Stored => Run.State;

    /// <summary>The run has not ended its attempt: it is at a step of the pool.</summary>
    public bool InFlight => !RunStateMachine.EndsAttempt(Stored);

    /// <summary>A run that has not ended and has no live worker.</summary>
    public bool Stale => InFlight && !Live;

    /// <summary>The state the pages show: the stored one, except a stale run, which shows as stopped.</summary>
    public RunState Shown => Stale ? RunState.Stopped : Stored;

    /// <summary>The step the run is at, or was at when it stopped or failed.</summary>
    public RunState Step => InFlight ? Stored : EndedAt ?? Stored;

    /// <summary>Why the attempt ended, in the words the pool stored; a stale run says that the pool went away.</summary>
    public string? Reason => Run.EndedReason ?? (Stale ? "The pool stopped before the run ended." : null);

    /// <summary>
    /// The current run of one task, or null when the task has none (work done before the run model: the pages then derive the state
    /// as they did). <paramref name="isLive"/> says whether a live pool works on the task now.
    /// </summary>
    public static TaskRunView? Read(PipelineRunStore store, string taskId, bool isLive) =>
        Of(store, store.Current(taskId), isLive);

    /// <summary>Wraps a run; for a stopped or failed run it reads the step it ended at from the event log.</summary>
    public static TaskRunView? Of(PipelineRunStore store, PipelineRun? run, bool isLive)
    {
        if (run is null)
        {
            return null;
        }

        RunState? endedAt = null;
        if (run.State is RunState.Stopped or RunState.Failed)
        {
            endedAt = store.Events(run.Id).LastOrDefault(e => e.ToState == run.State && e.FromState is not null)?.FromState;
        }

        return new TaskRunView(run, isLive, endedAt);
    }
}
