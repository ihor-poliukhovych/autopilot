namespace Autopilot.Core.Pool;

/// <summary>
/// Autopilot mode: the master closes a task that is already done (ADR 0113). Triage said the work exists, the master read
/// the base branch and made one claim per acceptance criterion, and code proved every claim
/// (<see cref="DoneProof.AllProven"/>). Only then is the task closed, with the proof in a comment and one
/// <see cref="DecisionKinds.AlreadyDone"/> decision that holds the same proof. A person can undo it: the task is reopened and
/// waits for a person again, with the proof in its park reason. A task labelled <c>person</c> or <c>security</c>, or one that
/// writes on a risk path, is never closed here. Without proof nothing is closed and the question stays.
/// </summary>
public static class AlreadyDoneClose
{
    /// <summary>The answer of the decision.</summary>
    public const string ClosedAnswer = "Closed the task: the work is already in the base branch.";

    public const string SecurityLabel = "security";

    /// <summary>
    /// Closes the task when the rules allow. Returns the decision, or null with <paramref name="Held"/> saying why the task
    /// stays (null when the close itself did not happen, for example a task of a tracker the pool cannot close).
    /// </summary>
    public static async Task<(PoolDecision? Decision, string? Held)> TryCloseAsync(
        PoolStateStore state, IPoolTasks tasks, IReadOnlyList<string> riskPaths, TimeProvider clock, ParkedTask parked, DoneQuestion question, DoneProof proof, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(tasks);
        ArgumentNullException.ThrowIfNull(parked);
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(proof);
        if (!proof.AllProven)
        {
            return (null, null);
        }

        var info = await tasks.DescribeAsync(parked.WorkItemId, ct).ConfigureAwait(false);
        var held = HeldFor(info, riskPaths);
        if (held is not null)
        {
            return (null, held);
        }

        var evidence = string.Join('\n', proof.Lines);
        if (!await tasks.CloseDoneAsync(parked.WorkItemId, evidence, ct).ConfigureAwait(false))
        {
            return (null, null);
        }

        var decision = state.AddDecision(parked.WorkItemId, DecisionKinds.AlreadyDone, $"Already done: {question.Title}", ClosedAnswer, evidence, null, clock.GetUtcNow());
        return (decision, null);
    }

    /// <summary>Why a task is left to a person even with every criterion proven; null when the master may close it.</summary>
    public static string? HeldFor(PoolTaskInfo? info, IReadOnlyList<string> riskPaths)
    {
        ArgumentNullException.ThrowIfNull(riskPaths);
        var labels = info?.Labels ?? [];
        if (labels.Contains(ProcessImprovementReview.PersonLabel, StringComparer.OrdinalIgnoreCase) || labels.Contains(SecurityLabel, StringComparer.OrdinalIgnoreCase))
        {
            return $"The task is labelled {ProcessImprovementReview.PersonLabel} or {SecurityLabel}, so a person closes it.";
        }

        // Paths the project stands in for (nothing narrower is known) would match any risk path: only paths of the task count.
        if (info is { PathSource: not PathSource.Project } && MasterGuard.TouchesRiskPath(info.Paths, riskPaths))
        {
            return "The task writes on a risk path, so a person closes it.";
        }

        return null;
    }

    /// <summary>Undoes the close: the task is reopened and parked for a person with the proof. False when the decision is already undone.</summary>
    public static bool Undo(PoolStateStore state, Tasks.LocalTaskService? tasks, PoolDecision decision, string author, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(decision);
        if (tasks is not null && Tasks.LocalTaskService.TryParseNumber(decision.WorkItemId, out var number))
        {
            tasks.Reopen(number, author);
        }

        if (!state.Revert(decision.Id, at))
        {
            return false;
        }

        // Back to waiting for a person, not to the pool, and not checked again: the proof is already in the reason.
        state.Park(decision.WorkItemId, null,
            $"{ParkTexts.AlreadyDonePrefix}, and every criterion was proven. The close was undone. Close the task, or say what is missing.\n{decision.Reason}", at, ParkCode.AlreadyDone);
        state.SetParkReview(decision.WorkItemId, ParkReviewState.None with { ReviewedParkedAt = at, DoneProven = true });
        return true;
    }
}
