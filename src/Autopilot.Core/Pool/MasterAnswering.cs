using System.Globalization;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Pool;

/// <summary>
/// Set when the master answers a question of a task outside the pool (#843): the decision is stored with the
/// <c>OutsidePool</c> flag and the triage verdict as it was, so that Undo restores the question.
/// </summary>
/// <param name="PersonTask">The task is labelled <c>person</c>; the last option leaves it to a person.</param>
internal sealed record ReviewAnswer(string? TriageJson, bool PersonTask = false);

/// <summary>
/// How the pool master answers one needs-human question: the always-ask categories, the safety net, the decision limit,
/// the master run with its retries, the guard on its answer, and the stored decision. The pool (<see cref="PoolRunner"/>)
/// and the review of Inbox questions outside the pool (<see cref="PoolMasterReview"/>) both call it, so their rules
/// cannot drift apart.
/// </summary>
internal sealed class MasterAnswering(PoolRunOptions options)
{
    private readonly PoolRunOptions _options = options;

    /// <summary><c>Park</c>: leave the task for a person. <c>Stop</c>: the budget is used up, the task stays queued and the pool stops.</summary>
    /// <summary><c>HelperDown</c>: the master gave no answer on any try (task 745), so the pool pauses instead of parking.</summary>
    /// <summary><c>Held</c>: the master's decision limit is reached (task 747), so the task stays queued and waits; the text says until when.</summary>
    /// <summary><c>Rule</c>: in Autopilot mode, the <see cref="DeferRules"/> category of a park, for the weekly counts.</summary>
    internal sealed record AnswerVerdict(string? Park, string? Category, string? Stop = null, string? Down = null, ParkCode? Code = null, string? HelperDown = null, string? Held = null, string? Rule = null);

    internal async Task<AnswerVerdict> AnswerAsync(
        string id, PoolTaskInfo? info, string question, IReadOnlyList<string> options, int? recommended, IPoolMaster master, PoolConfig config,
        Func<string?, string, string?> reserve, List<PoolDecision> decisions, PoolDecisionLimit decisionLimit, IPoolTasks tasks, CancellationToken ct, ReviewAnswer? review = null)
    {
        var verdict = await AnswerCoreAsync(id, info, question, options, recommended, master, config, reserve, decisions, decisionLimit, tasks, ct, review).ConfigureAwait(false);
        if (verdict is { Park: not null, Rule: { } rule })
        {
            _options.State?.Review().AddDeferral(id, question, rule, _options.Clock.GetUtcNow());
        }

        return verdict;
    }

    private async Task<AnswerVerdict> AnswerCoreAsync(
        string id, PoolTaskInfo? info, string question, IReadOnlyList<string> options, int? recommended, IPoolMaster master, PoolConfig config,
        Func<string?, string, string?> reserve, List<PoolDecision> decisions, PoolDecisionLimit decisionLimit, IPoolTasks tasks, CancellationToken ct, ReviewAnswer? review)
    {
        // Autopilot mode (off by default): the categories in stayHuman stay parked, the other always-ask ones may be answered.
        var settings = PoolSettingsResolver.Resolve(config, _options.State?.Override(), _options.State?.AutopilotMode());
        var selfAnswer = settings.AnswerHumanQuestions?.Value == true;
        IReadOnlyList<string> alwaysAsk = selfAnswer
            ? [.. config.AlwaysAsk.Where(c => (settings.StayHuman?.Value ?? config.Master.StayHuman).Contains(c, StringComparer.OrdinalIgnoreCase))]
            : config.AlwaysAsk;
        string? selfCategory = null;
        string? ByRule(string rule) => selfAnswer ? rule : null;

        // ADR 0275: only a person can trust a site, in every mode, whatever stayHuman says and whatever the master would answer.
        if (string.Equals(info?.Topic, Autopilot.Core.Net.LinkTrust.Topic, StringComparison.Ordinal))
        {
            return new AnswerVerdict("The question is whether to trust a site, which only a person can decide.", Autopilot.Core.Net.LinkTrust.Topic,
                Code: ParkCode.AlwaysHuman, Rule: ByRule(DeferRules.AlwaysAsk));
        }

        // What the question is about comes from triage (and, below, from the master) as a structured field.
        if (info?.Topic is { } topic)
        {
            if (alwaysAsk.Contains(topic, StringComparer.OrdinalIgnoreCase))
            {
                return new AnswerVerdict($"Triage says the question is about {topic}, which is always left to a person.", topic, Code: ParkCode.AlwaysHuman, Rule: ByRule(DeferRules.AlwaysAsk));
            }

            if (selfAnswer && config.AlwaysAsk.Contains(topic, StringComparer.OrdinalIgnoreCase))
            {
                selfCategory = topic;
            }
        }

        // Only a real signal stops the task without asking: a secret value in the text, or a sensitive file to change.
        var text = $"{info?.Title}\n{info?.Body}\n{question}";
        var writePaths = info is { PathSource: not PathSource.Project } ? info.Paths : [];
        if (MasterGuard.SafetyNet(text, writePaths, alwaysAsk) is { } hit)
        {
            return new AnswerVerdict(hit.Reason, hit.Category, Code: ParkCode.AlwaysHuman, Rule: ByRule(DeferRules.Security));
        }

        // Autopilot mode: security stays with a person by code too, not only by what the master says.
        if (selfAnswer)
        {
            var labelled = info?.Labels?.Contains(AlreadyDoneClose.SecurityLabel, StringComparer.OrdinalIgnoreCase) == true;
            if (labelled || DeferRules.LoosensACheck($"{info?.Title}\n{question}\n{string.Join('\n', options)}"))
            {
                // ADR 0226: a person answered this task's question and the text is unchanged: the person decided, the task runs.
                if (info?.PersonDecidedAt is { } decidedAt)
                {
                    return await PersonDecidedAsync(id, decidedAt, tasks, ct).ConfigureAwait(false);
                }

                var why = labelled ? "The task is labelled security, so a person decides." : "The question is about loosening a check, so a person decides.";
                return new AnswerVerdict(why, null, Code: ParkCode.AlwaysHuman, Rule: DeferRules.Security);
            }
        }

        if (selfAnswer && selfCategory is null && MasterGuard.SafetyNet(text, writePaths, config.AlwaysAsk) is { } skipped)
        {
            selfCategory = skipped.Category;
        }

        // Task 844: triage asks again what the master decided, worded or ordered differently: carry the decision over by the
        // meaning of its option, with no master run and no place in the decision window.
        if (review?.PersonTask != true && CarryOver(id, question, options) is { } carry)
        {
            var carriedOption = options[carry.Option - 1].Trim().ReplaceLineEndings(" ");
            var line = MasterGuard.AnswerLine(
                new MasterAnswer(true, carry.Option, string.Empty, string.Empty, carry.Decision.Category ?? PoolCategories.Other, true),
                $"Decided earlier (decision {carry.Decision.Id}), carried over without asking the master again: {carry.Decision.Reason}", options);
            await tasks.AnswerAsync(id, line, ct).ConfigureAwait(false);
            lock (decisions)
            {
                decisions.Add(Store(id, DecisionKinds.Answer, question, $"option {carry.Option} — {carriedOption}",
                    $"Carried over from decision {carry.Decision.Id}: {carry.Decision.Reason}", carry.Decision.Category ?? selfCategory,
                    carry.Decision.SelfAnsweredForHuman || selfCategory is not null, carriedOption, options, carry.Decision.Id, review));
            }

            return new AnswerVerdict(null, carry.Decision.Category ?? selfCategory);
        }

        // Task 747: at the decision limit the task is not parked; it stays queued until the window frees a place.
        if (!decisionLimit.TryReserve())
        {
            return new AnswerVerdict(null, null, Held: decisionLimit.WaitText());
        }

        var decided = false;
        try
        {
            return await DecideAsync().ConfigureAwait(false);
        }
        finally
        {
            // Only a decision the master really made counts against the window.
            if (decided)
            {
                decisionLimit.Made(id);
            }
            else
            {
                decisionLimit.Unused();
            }
        }

        async Task<AnswerVerdict> DecideAsync()
        {
            if (reserve(id, "master") is { } problem)
            {
                return new AnswerVerdict(null, null, problem);
            }

            var asked = new MasterQuestion(id, info?.Title ?? id, info?.Body ?? string.Empty, question, options, recommended, selfAnswer);
            var answer = await master.DecideAsync(asked, ct).ConfigureAwait(false);

            // Task 745: a master run that gave no answer is asked again after a pause; the task's retries are not touched.
            for (var retry = 0; answer.NoAnswer && !IsInfrastructure(answer.Failure) && retry < config.OnFailure.PolicyFor(StepFailureKind.HelperFailure).Retries; retry++)
            {
                await WaitAsync(FreeWait(StepFailureKind.HelperFailure, retry), ct).ConfigureAwait(false);
                if (reserve(id, "master") is { } again)
                {
                    return new AnswerVerdict(null, null, again);
                }

                answer = await master.DecideAsync(asked, ct).ConfigureAwait(false);
            }

            if (answer.Failure is { } failure && IsInfrastructure(failure))
            {
                // The master could not run (usage limit, sign-in): the question was not answered, so nothing is parked.
                return new AnswerVerdict(null, null, Down: failure);
            }

            if (answer.NoAnswer)
            {
                return new AnswerVerdict(null, null, HelperDown: string.IsNullOrWhiteSpace(answer.Failure) ? answer.Reason : $"{answer.Reason} {answer.Failure}");
            }

            _options.State?.ClearHelperPauses(id);
            decided = true;

            if (selfAnswer)
            {
                var (held, rule, used) = MasterGuard.ByRule(answer, alwaysAsk, options);
                if (held is not null && rule == DeferRules.Security && info?.PersonDecidedAt is { } personDecided)
                {
                    return await PersonDecidedAsync(id, personDecided, tasks, ct).ConfigureAwait(false);
                }

                if (held is not null)
                {
                    return new AnswerVerdict(held, answer.Category, Code: ParkCode.AlwaysHuman, Rule: rule);
                }

                answer = used;
                if (review?.PersonTask == true && answer.Option == options.Count)
                {
                    return new AnswerVerdict($"The pool master says only a person can do this: {answer.Reason}", answer.Category, Code: ParkCode.AlwaysHuman, Rule: DeferRules.PersonOnly);
                }
            }
            else if (MasterGuard.ParkReason(answer, alwaysAsk, options) is { } park)
            {
                return new AnswerVerdict(park, answer.Category, Code: ParkCode.AlwaysHuman);
            }

            if (selfAnswer && selfCategory is null && config.AlwaysAsk.Contains(answer.Category, StringComparer.OrdinalIgnoreCase))
            {
                selfCategory = answer.Category;
            }

            var line = MasterGuard.AnswerLine(answer, answer.Reason, options);
            await tasks.AnswerAsync(id, line, ct).ConfigureAwait(false);
            var chosenText = answer.Option is { } picked && picked >= 1 && picked <= options.Count ? options[picked - 1].Trim().ReplaceLineEndings(" ") : null;
            lock (decisions)
            {
                decisions.Add(Store(id, review?.PersonTask == true ? DecisionKinds.PersonTask : DecisionKinds.Answer, question, string.IsNullOrWhiteSpace(answer.Answer) ? $"option {answer.Option}" : answer.Answer, answer.Reason,
                    selfCategory ?? answer.Category, selfCategory is not null, chosenText, options, null, review));
            }

            return new AnswerVerdict(null, selfCategory ?? answer.Category);
        }
    }

    // The security deferral is lifted: the task's history records who decided, and the task goes on (no park, no master answer).
    private static async Task<AnswerVerdict> PersonDecidedAsync(string id, DateTimeOffset decidedAt, IPoolTasks tasks, CancellationToken ct)
    {
        await tasks.AddHistoryAsync(id, $"decided by a person on {decidedAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}", ct).ConfigureAwait(false);
        return new AnswerVerdict(null, null);
    }

    internal static bool IsInfrastructure(string? failure) => InfrastructureErrors.Classify(failure) is not null;

    // The pause before free try number retry + 1 of a kind, with up to a fifth more as jitter, so tries do not line up.
    internal TimeSpan FreeWait(StepFailureKind kind, int retry)
    {
        var waits = PoolFailureConfig.FreeRetryWaits(kind);
        var wait = waits[Math.Min(retry, waits.Count - 1)];
        var jitter = Math.Clamp(_options.Jitter?.Invoke() ?? Random.Shared.NextDouble(), 0, 1);
        return wait + TimeSpan.FromTicks((long)(wait.Ticks * 0.2 * jitter));
    }

    internal Task WaitAsync(TimeSpan wait, CancellationToken ct) =>
        _options.Wait is { } custom ? custom(wait, ct) : Task.Delay(wait, _options.Clock, ct);

    internal PoolDecision Store(string id, string kind, string question, string answer, string reason, string? category, bool selfAnsweredForHuman = false,
        string? chosenOption = null, IReadOnlyList<string>? options = null, long? carriedFrom = null, ReviewAnswer? review = null)
    {
        var decision = _options.State?.AddDecision(id, kind, question, answer, reason, category, _options.Clock.GetUtcNow(), selfAnsweredForHuman, chosenOption, options, carriedFrom, review is not null)
            ?? new PoolDecision(0, id, kind, question, answer, reason, category, _options.Clock.GetUtcNow(), null, selfAnsweredForHuman, chosenOption, options, carriedFrom, review is not null);
        if (review?.TriageJson is { } json && _options.State is not null)
        {
            _options.State.Review().SaveTriage(decision.Id, json);
        }

        return decision;
    }

    // The earlier decision a new question repeats by the meaning of its options (task 844); the stored ones, else this run's.
    internal TriageRepeat.Carry? CarryOver(string id, string question, IReadOnlyList<string> options)
    {
        if (options.Count == 0)
        {
            return null;
        }

        return _options.State is { } known ? TriageRepeat.Match(id, question, options, known.Decisions()) : null;
    }
}
