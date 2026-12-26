using Autopilot.Core.Config;

namespace Autopilot.Core.Pool;

/// <summary>An agent-ready task the GitHub intake imported, with the question the pool master answers about it.</summary>
public sealed record IntakePoolItem(string Id, string Title, string Body);

/// <summary>
/// Autopilot mode: the master decides whether a task the GitHub intake imported, and triage called agent-ready, goes into
/// the pool (ADR 0101). One master run per task, once: the answer is a <see cref="DecisionKinds.IntakeEntry"/> decision with a
/// reason, shown in the Inbox, and a person can undo it (the task leaves the pool and the master does not decide it again).
/// It runs under the same rules as every other master decision: only with Autopilot mode answering questions, never for a task
/// of a person, secrets or paid work, within the decision limit and the agent-run budget. Without Autopilot mode nothing is
/// added to the pool: the task waits in the Inbox for a person.
/// </summary>
public sealed class IntakePoolReview(PoolStateStore state, PoolService pool, Func<PoolConfig> config, TimeProvider clock, IPoolMaster master)
{
    public static readonly IReadOnlyList<string> Options = ["Add the task to the pool.", "Leave the task out of the pool."];

    public const string Question = "This task came from a GitHub issue and triage found it agent-ready. Should it go into the pool?";

    /// <summary>True when Autopilot mode answers questions, so the master may decide at all.</summary>
    public static bool Active(PoolConfig settings, PoolStateStore state) =>
        PoolSettingsResolver.Resolve(settings, state.Override(), state.AutopilotMode()).AnswerHumanQuestions?.Value == true;

    /// <summary>The intake lets the master review its needs-human tasks only with Autopilot mode and the pool master on (#901).</summary>
    public static bool ReviewsNeedsHuman(PoolConfig settings, PoolStateStore state) => Active(settings, state) && PoolMasterReview.MasterOn(settings, state);

    public static bool Decided(IEnumerable<PoolDecision> decisions, string id) =>
        decisions.Any(d => d.Kind == DecisionKinds.IntakeEntry && d.WorkItemId == id);

    public async Task<IReadOnlyList<PoolDecision>> RunAsync(IReadOnlyList<IntakePoolItem> items, Func<string?, string, string?> reserve, PoolDecisionLimit decisionLimit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);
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
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            if (pool.List().Any(p => p.WorkItemId == item.Id) || state.Parked().Any(p => p.WorkItemId == item.Id)
                || Decided(state.Decisions(), item.Id) || ProcessImprovementReview.IsPersonLed(null, item.Body))
            {
                continue;
            }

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

            var answer = await master.DecideAsync(new MasterQuestion(item.Id, item.Title, item.Body, Question, Options), ct).ConfigureAwait(false);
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

            var decision = state.AddDecision(item.Id, DecisionKinds.IntakeEntry, Question, Options[option - 1], answer.Reason, answer.Category, clock.GetUtcNow());
            if (option == 1)
            {
                pool.Add(item.Id);
            }

            made.Add(decision);
        }

        return made;
    }

    /// <summary>Undoes a decision: an added task leaves the pool. A task that runs now is left alone (false).</summary>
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
