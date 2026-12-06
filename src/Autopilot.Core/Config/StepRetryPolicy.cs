namespace Autopilot.Core.Config;

/// <summary>
/// The kinds of failure a step of a task's run can end in. Each kind has its own retry policy
/// (<see cref="PoolFailureConfig.PolicyFor"/>), because they fail for different reasons and cost differently to try again.
/// </summary>
public enum StepFailureKind
{
    /// <summary>The network or the machine: the pool pauses and the task stays queued. Only the wait applies.</summary>
    Network,

    /// <summary>The subscription's usage limit: the pool pauses until the reset time, or for the wait when none is known.</summary>
    UsageLimit,

    /// <summary>The build or the tests failed on the change (the gate, the green-test step or a slice).</summary>
    TestFailure,

    /// <summary>The goal check of the task failed within its own caps (D-071).</summary>
    GoalCheck,

    /// <summary>The implementer ended in an error, or the gate rejected the change for another reason.</summary>
    AgentFailure,

    /// <summary>The merge conflicts with the integration branch. The first conflict is free.</summary>
    MergeConflict,

    /// <summary>An implementer run ran out of its time: this many times the next attempt continues the unfinished work for free.</summary>
    Timeout,

    /// <summary>
    /// A helper run (the pool master or triage) failed without a structured answer (task 745). The helper call itself is
    /// tried again this many times with a pause; the task's retries are untouched. <see cref="StepRetryPolicy.WaitMinutes"/>
    /// is how long the pool pauses when every try failed.
    /// </summary>
    HelperFailure,

    /// <summary>
    /// A file of the task is in use by another process, or a git lock is held (task 745). The same task is tried again
    /// this many times after a pause, without using a retry; then it is parked and the re-check puts it back.
    /// </summary>
    TransientLock,
}

/// <summary>
/// One row of the retry table in <c>pool.onFailure.steps</c>. A field that is not set keeps the default of its kind.
/// <see cref="Retries"/> applies to the kinds that run again; <see cref="WaitMinutes"/> to the kinds that pause the pool.
/// </summary>
public sealed record StepRetryPolicy
{
    /// <summary>How many times a step of this kind is tried again, 0 to <see cref="PoolFailureConfig.MaxRetries"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? Retries { get; init; }

    /// <summary>How long the pool waits when no reset time is known, in minutes, at least 1.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? WaitMinutes { get; init; }
}

/// <summary>The numbers the pool uses for one failure kind.</summary>
public readonly record struct ResolvedStepPolicy(int Retries, int WaitMinutes);
