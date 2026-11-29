using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pool;

/// <summary>
/// The audit of answers the master gave in Autopilot mode to questions that normally wait for a person
/// (<see cref="PoolDecision.SelfAnsweredForHuman"/>), and the one-click undo of such an answer.
/// </summary>
public static class SelfAnsweredAudit
{
    /// <summary>The self-answered decisions that were not undone, newest first.</summary>
    public static IReadOnlyList<PoolDecision> List(PoolStateStore state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return [.. state.Decisions().Where(d => d.SelfAnsweredForHuman && d.RevertedAt is null)];
    }

    /// <summary>
    /// Undoes a decision like the existing master-decision revert (the master's answer blocks leave the task, the
    /// decision gets RevertedAt, the task goes back in the pool). A self-answered decision also parks the task
    /// again, so the master does not answer the reopened question a second time. False for an unknown or
    /// already undone decision; nothing changes then.
    /// </summary>
    public static bool Undo(PoolStateStore state, PoolService pool, LocalTaskService? tasks, long id, string author, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(pool);
        var decision = state.Decision(id);
        if (decision is null || decision.RevertedAt is not null)
        {
            return false;
        }

        if (decision.Kind == DecisionKinds.Answer && tasks is not null && LocalTaskService.TryParseNumber(decision.WorkItemId, out var number) && tasks.Get(number) is { } task)
        {
            tasks.Update(number, null, MasterGuard.RetractAnswers(task.Body), author);
        }

        state.Revert(id, at);
        state.Unpark(decision.WorkItemId);
        pool.Add(decision.WorkItemId);
        if (decision.SelfAnsweredForHuman)
        {
            state.Park(decision.WorkItemId, decision.Category, "The answer given in Autopilot mode was undone; a person answers this question.", at);
        }

        return true;
    }
}
