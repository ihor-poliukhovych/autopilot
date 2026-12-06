using Autopilot.Core.Config;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pool;

/// <summary>An open process-improvement task outside the pool, with the question the Inbox asks a person about it.</summary>
public sealed record ProcessImprovementItem(string Id, string Title, string Body, string Question);

/// <summary>
/// Autopilot mode: the master decides the Inbox question "Should this process improvement go into the pool?" (ADR 0057)
/// so it does not reach the owner. One master run per task, once: the answer is a <see cref="DecisionKinds.ProcessImprovement"/>
/// decision with a reason, and a person can undo it (the question then comes back to the person, and the master does not
/// decide it again). Tasks of a person, secrets and paid work, and anything the master does not decide, stay in the Inbox.
/// Does nothing unless Autopilot mode answers questions. Every run counts against the master's decision window and the budget.
/// </summary>
public sealed class ProcessImprovementReview(PoolStateStore state, PoolService pool, IPoolTasks tasks, Func<PoolConfig> config, TimeProvider clock, IPoolMaster master)
{
    /// <summary>The two answers the master picks from (option 1 or 2).</summary>
    public static readonly IReadOnlyList<string> Options = ["Add the task to the pool.", "Leave the task out of the pool."];

    /// <summary>The label of the Inbox rule's task (kept here so the rule and the review read one definition).</summary>
    public const string PersonLabel = "person";

    /// <summary>A task a person builds: it has the <c>person</c> label, or its text says not to add it to the pool.</summary>
    public static bool IsPersonLed(IEnumerable<string>? labels, string body) =>
        (labels ?? []).Contains(PersonLabel, StringComparer.OrdinalIgnoreCase)
        || (body ?? string.Empty).Contains("do not add this task to the pool", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the master decided this task's question already, or a person undid that decision.</summary>
    public static bool Decided(IEnumerable<PoolDecision> decisions, string id, bool includeUndone) =>
        decisions.Any(d => d.Kind == DecisionKinds.ProcessImprovement && d.WorkItemId == id && (includeUndone || d.RevertedAt is null));

    /// <summary>Decides the open questions, in task order. Returns the decisions made. <paramref name="reserve"/> counts a master run against the budget (null when allowed).</summary>
    public async Task<IReadOnlyList<PoolDecision>> RunAsync(Func<string?, string, string?> reserve, PoolDecisionLimit decisionLimit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reserve);
        ArgumentNullException.ThrowIfNull(decisionLimit);
        var settings = config();
        var resolved = PoolSettingsResolver.Resolve(settings, state.Override(), state.AutopilotMode());
        if (resolved.AnswerHumanQuestions?.Value != true)
        {
            return [];
        }

        IReadOnlyList<string> stayHuman = resolved.StayHuman?.Value ?? settings.Master.StayHuman;
        var made = new List<PoolDecision>();
        var open = await tasks.ProcessImprovementsAsync(ct).ConfigureAwait(false);
        foreach (var item in open)
        {
            ct.ThrowIfCancellationRequested();
            var queued = pool.List().Any(p => p.WorkItemId == item.Id);
            if (queued || state.Parked().Any(p => p.WorkItemId == item.Id) || Decided(state.Decisions(), item.Id, includeUndone: true))
            {
                continue;
            }

            // Secrets and paid work stay for a person, as in every other answer of the master.
            if (MasterGuard.SafetyNet($"{item.Title}\n{item.Body}", [], stayHuman) is not null)
            {
                continue;
            }

            if (!decisionLimit.TryReserve())
            {
                break;
            }

            if (reserve(item.Id, "master") is not null)
            {
                decisionLimit.Unused();
                break;
            }

            var answer = await master.DecideAsync(new MasterQuestion(item.Id, item.Title, item.Body, item.Question, Options), ct).ConfigureAwait(false);
            if (answer.NoAnswer || answer.Failure is not null)
            {
                decisionLimit.Unused();
                break;
            }

            decisionLimit.Made(item.Id);
            if (MasterGuard.ParkReason(answer, stayHuman, Options) is not null || answer.Option is not { } option)
            {
                continue;
            }

            var add = option == 1;
            var decision = state.AddDecision(item.Id, DecisionKinds.ProcessImprovement, item.Question, Options[option - 1], answer.Reason, answer.Category, clock.GetUtcNow());
            if (add)
            {
                pool.Add(item.Id);
            }

            made.Add(decision);
        }

        return made;
    }

    /// <summary>Undoes a decision: an added task leaves the pool, and the question is the person's again. A task that runs now is left alone (false).</summary>
    public static bool Undo(PoolStateStore state, PoolService pool, PoolDecision decision, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(decision);
        if (SelfAnsweredAudit.IsRunning(state, decision.WorkItemId))
        {
            return false;
        }

        if (decision.Answer == Options[0])
        {
            pool.Remove(decision.WorkItemId);
        }

        return state.Revert(decision.Id, at);
    }
}
