using Autopilot.Core.Tasks;

namespace Autopilot.Core.Intake;

/// <summary>
/// What the claim keeper needs from the pool and the triage, which live outside the core library (ADR 0261): whether a step of a
/// task runs now (an edit waits), whether the task waits for a person's answer, what to do after the answer is recorded.
/// </summary>
public sealed class HttpClaimHooks
{
    /// <summary>True while a step of the task runs: an edit from the source waits until it ends.</summary>
    public Func<LocalTask, bool>? IsRunning { get; init; }

    /// <summary>True when the task waits for a person's answer (its triage is needs-human).</summary>
    public Func<LocalTask, CancellationToken, Task<bool>>? AwaitsAnswer { get; init; }

    /// <summary>The open "Do you trust this site?" question of the task (ADR 0275), or null when it waits for something else.</summary>
    public Func<LocalTask, CancellationToken, Task<TriageResult?>>? LinkQuestion { get; init; }

    /// <summary>Called after an answer was recorded: triages the task again, as <c>task answer</c> does.</summary>
    public Func<LocalTask, CancellationToken, Task>? Answered { get; init; }

    /// <summary>Which tasks of the source this keeper renews and reads; null means every open one.</summary>
    public Func<LocalTask, CancellationToken, Task<bool>>? Keeps { get; init; }

    /// <summary>How often the leases are renewed while <see cref="Answered"/> runs; null means not at all.</summary>
    public TimeSpan? RenewEvery { get; init; }
}
