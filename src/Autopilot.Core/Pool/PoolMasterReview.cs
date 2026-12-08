using System.Globalization;
using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pool;

/// <summary>What the review needs to know to tell which Inbox questions it may look at (#843).</summary>
public sealed record MasterReviewScope(
    IReadOnlySet<string> OpenIds,
    IReadOnlySet<string> ParkedIds,
    IReadOnlyDictionary<string, IReadOnlySet<DateTimeOffset>> Dismissed,
    Func<string, bool> IsLocalTask,
    Func<WorkItemListEntry, bool> AskedAgain,
    Func<string, bool> IsBusy)
{
    /// <summary>
    /// Builds the scope of a project from the open items. <paramref name="busy"/> says whether a triage or a run holds the
    /// task right now (the web adds its own triage jobs to it).
    /// </summary>
    public static MasterReviewScope Create(IReadOnlyList<WorkItemListEntry> entries, PoolStateStore state, LocalTaskService? tasks, QuestionDismissals dismissals,
        TaskRunLock? taskLock, string projectKey, Func<string, bool>? busy = null) =>
        new(entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal),
            state.Parked().Select(p => p.WorkItemId).ToHashSet(StringComparer.Ordinal),
            dismissals.All(),
            id => tasks is not null && LocalTaskService.TryParseNumber(id, out var number) && tasks.Get(number) is not null,
            entry => AskedAgainBefore(tasks, entry),
            id => (busy?.Invoke(id) ?? false) || taskLock?.TriageHolder(projectKey, id) is not null || SelfAnsweredAudit.IsRunning(state, id));

    // Triage asks again a question a person answered in the last 7 days (D-069): the person's answer is shown, not the master's.
    private static bool AskedAgainBefore(LocalTaskService? tasks, WorkItemListEntry entry)
    {
        if (tasks is null || entry.Triage is not { Stale: false } triage || !LocalTaskService.TryParseNumber(entry.Id, out var number) || tasks.Show(number) is not { } detail)
        {
            return false;
        }

        var parsed = TriageQuestion.Resolve(triage.Reason, triage.Options, triage.Recommended);
        var answered = EarlierAnswers.Answered(EarlierAnswers.Questions(detail.History, detail.Comments));
        return EarlierAnswers.Match(triage.Reason, parsed.Options, answered, DateTimeOffset.UtcNow - EarlierAnswers.AskedAgainWindow) is not null;
    }
}

/// <summary>Which Inbox questions the pool master may review outside the pool.</summary>
public static class MasterReviewEligibility
{
    /// <summary>The one-line reason a question may not be reviewed, or null when it is eligible.</summary>
    public static string? Refusal(WorkItemListEntry entry, MasterReviewScope scope)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(scope);
        if (entry.Triage is not { Label: "needs-human" } triage)
        {
            return $"Task {entry.Id} has no question waiting for a person.";
        }

        if (!scope.IsLocalTask(entry.Id))
        {
            return $"Task {entry.Id} is not a task of this project's own task list; its question stays with a person.";
        }

        if (entry.InPool)
        {
            return $"Task {entry.Id} is in the pool; the pool's own master answers it.";
        }

        if (scope.ParkedIds.Contains(entry.Id))
        {
            return $"Task {entry.Id} is parked; the pool's own flow handles it.";
        }

        if (triage.Stale)
        {
            return $"The question of task {entry.Id} is out of date; it is triaged again first.";
        }

        if (QuestionDismissals.Hides(entry.Id, triage.TriagedAt, scope.Dismissed))
        {
            return $"The question of task {entry.Id} was dismissed.";
        }

        if (PoolTaskHints.DependenciesFrom(entry.Labels ?? []).Any(scope.OpenIds.Contains))
        {
            return $"Task {entry.Id} waits for another open task.";
        }

        if (scope.AskedAgain(entry))
        {
            return $"Triage asked the question of task {entry.Id} again after a person answered it; a person looks at it.";
        }

        if (scope.IsBusy(entry.Id))
        {
            return $"Task {entry.Id} is being triaged or run now.";
        }

        return null;
    }

    /// <summary>The eligible questions, oldest first (the order of the Inbox).</summary>
    public static IReadOnlyList<WorkItemListEntry> Eligible(IReadOnlyList<WorkItemListEntry> entries, MasterReviewScope scope) =>
        [.. entries.Where(e => Refusal(e, scope) is null).OrderBy(e => e.Triage!.TriagedAt)];
}

/// <summary>The review cannot start: the master is off or the task is not eligible. The message is the reason.</summary>
public sealed class MasterReviewRefusedException(string message) : InvalidOperationException(message);

/// <summary>Another review of this project runs.</summary>
public sealed class MasterReviewRunningException() : InvalidOperationException("A review of this project already runs.");

/// <summary>One line of the result: <c>answered</c>, <c>left-to-you</c>, <c>held</c> or <c>not-run</c>.</summary>
public sealed record MasterReviewLine(string Id, string Outcome, string Text)
{
    public override string ToString() => Outcome switch
    {
        "answered" => $"#{Id} answered: {Text}",
        MasterReviewOutcomes.LeftToYou => $"#{Id} left to you: {Text}",
        _ => $"#{Id} not reviewed: {Text}",
    };
}

public sealed record MasterReviewResult(IReadOnlyList<MasterReviewLine> Lines, int Answered, int Left, int Held, string Summary);

/// <summary>
/// The pool master answers the needs-human Inbox questions of tasks outside the pool, one at a time, oldest first, on a
/// person's click (#843). It uses the same code as the pool for each question (<see cref="MasterAnswering"/>): the same
/// always-ask categories, stayHuman, safety net, decision limit and agent-run budget. It never adds a task to the pool,
/// removes one or parks one.
/// </summary>
public sealed class PoolMasterReview(PoolRunOptions options, Func<CancellationToken, Task<IReadOnlyList<WorkItemListEntry>>> list,
    Func<IReadOnlyList<WorkItemListEntry>, MasterReviewScope> scope, TriageStore triage)
{
    /// <summary>True when the pool master is on (the pool settings, as the pool reads them).</summary>
    public static bool MasterOn(PoolConfig config, PoolStateStore state) =>
        PoolSettingsResolver.Resolve(config, state.Override(), state.AutopilotMode()).MasterEnabled.Value;

    /// <summary>Reviews all eligible questions, or the one of <paramref name="id"/>. <paramref name="token"/> is a claim a web start made.</summary>
    public async Task<MasterReviewResult> RunAsync(string? id, string? token, Action<MasterReviewLine>? report, CancellationToken ct)
    {
        var state = options.State ?? throw new InvalidOperationException("The review needs the pool state.");
        var clock = options.Clock;
        var config = options.Config();
        if (!MasterOn(config, state) || options.Master is not { } master || options.Tasks is not { } tasks)
        {
            throw new MasterReviewRefusedException("The pool master is off in the pool settings.");
        }

        var entries = await list(ct).ConfigureAwait(false);
        var known = scope(entries);
        IReadOnlyList<WorkItemListEntry> candidates;
        if (id is not null)
        {
            var one = entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal))
                ?? throw new MasterReviewRefusedException($"Task {id} is not in the Inbox.");
            candidates = MasterReviewEligibility.Refusal(one, known) is { } why ? throw new MasterReviewRefusedException(why) : [one];
        }
        else
        {
            candidates = MasterReviewEligibility.Eligible(entries, known);
        }

        var store = state.Review(options.IsProcessAlive);
        token ??= Guid.NewGuid().ToString("N");
        if (!store.TryBegin(token, Environment.ProcessId, candidates.Count, clock.GetUtcNow()))
        {
            throw new MasterReviewRunningException();
        }

        var lines = new List<MasterReviewLine>();
        var answered = 0;
        var left = 0;
        var held = 0;
        string? endedBecause = null;
        try
        {
            var decisions = new List<PoolDecision>();
            var limit = new PoolDecisionLimit(() => options.Config().Master, state, clock);
            var answering = new MasterAnswering(options);
            string? Reserve(string? taskId, string kind)
            {
                var now = clock.GetUtcNow();
                var current = options.Config();
                if (current.Budget.MaxAgentRuns is { } max && state.AgentRunsInLastDay(now) >= max)
                {
                    return $"The budget of {max} agent runs in 24 hours is used up.";
                }

                if (options.UsagePercent?.Invoke() is { } percent && percent >= current.Budget.StopAtUsagePercent)
                {
                    return $"Subscription usage is {percent:0}%, at or above the limit of {current.Budget.StopAtUsagePercent}%.";
                }

                state.CountAgentRun(taskId, kind, now);
                return null;
            }

            void Add(MasterReviewLine line)
            {
                lines.Add(line);
                report?.Invoke(line);
            }

            var index = 0;
            for (; index < candidates.Count && endedBecause is null; index++)
            {
                var item = candidates[index];
                var taskId = item.Id;
                store.Progress(token, index, taskId, clock.GetUtcNow());
                var now = clock.GetUtcNow();
                var question = await tasks.TriageStateAsync(taskId, ct).ConfigureAwait(false);
                if (question.State != PoolTriageState.NeedsHuman)
                {
                    continue;
                }

                var info = await tasks.DescribeAsync(taskId, ct).ConfigureAwait(false);
                var json = File.Exists(triage.JsonPath(taskId)) ? await File.ReadAllTextAsync(triage.JsonPath(taskId), ct).ConfigureAwait(false) : null;
                MasterAnswering.AnswerVerdict verdict;
                try
                {
                    var parsed = TriageQuestion.Resolve(question.Detail, question.Options, question.Recommended);
                    verdict = await answering.AnswerAsync(taskId, info, question.Detail, parsed.Options, parsed.Recommended is { } zero ? zero + 1 : null, master, config,
                        Reserve, decisions, limit, tasks, ct, new ReviewAnswer(json)).ConfigureAwait(false);
                }
                catch (InvalidOperationException ex)
                {
                    store.SetNote(taskId, MasterReviewOutcomes.NotRun, ex.Message, now);
                    Add(new MasterReviewLine(taskId, MasterReviewOutcomes.NotRun, ex.Message));
                    continue;
                }

                string? stop = verdict.Stop ?? verdict.Down ?? verdict.HelperDown;
                if (verdict.Held is { } wait)
                {
                    // The decision limit: this question and every one after it wait.
                    for (var rest = index; rest < candidates.Count; rest++, held++)
                    {
                        store.SetNote(candidates[rest].Id, MasterReviewOutcomes.Held, wait, now);
                        Add(new MasterReviewLine(candidates[rest].Id, MasterReviewOutcomes.Held, wait));
                    }

                    endedBecause = "the decision limit is reached";
                    break;
                }

                if (stop is not null)
                {
                    store.SetNote(taskId, MasterReviewOutcomes.NotRun, stop, now);
                    Add(new MasterReviewLine(taskId, MasterReviewOutcomes.NotRun, stop));
                    endedBecause = stop;
                    break;
                }

                if (verdict.Park is { } park)
                {
                    store.SetNote(taskId, MasterReviewOutcomes.LeftToYou, park, now);
                    Add(new MasterReviewLine(taskId, MasterReviewOutcomes.LeftToYou, park));
                    left++;
                    continue;
                }

                answered++;
                store.ClearNote(taskId);
                var made = decisions.LastOrDefault(d => d.WorkItemId == taskId);
                Add(new MasterReviewLine(taskId, "answered", made?.Answer ?? "(answered)"));
                if (Reserve(taskId, "triage") is { } budget)
                {
                    // The answer and its decision stay; the task waits for triage like any answered question.
                    endedBecause = budget;
                    break;
                }

                try
                {
                    await tasks.RetriageAsync(taskId, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The task is triaged again by whoever looks at it next; the answer stays.
                }
            }

            if (endedBecause is not null && !endedBecause.StartsWith("the decision limit", StringComparison.Ordinal))
            {
                // The questions after the one that stopped the review were not looked at.
                for (var rest = index + 1; rest < candidates.Count; rest++)
                {
                    store.SetNote(candidates[rest].Id, MasterReviewOutcomes.NotRun, endedBecause, clock.GetUtcNow());
                    Add(new MasterReviewLine(candidates[rest].Id, MasterReviewOutcomes.NotRun, endedBecause));
                }
            }

            var summary = Summary(answered, left, held, endedBecause);
            store.End(token, summary, clock.GetUtcNow());
            return new MasterReviewResult(lines, answered, left, held, summary);
        }
        catch
        {
            store.End(token, Summary(answered, left, held, "the review stopped on an error"), clock.GetUtcNow());
            throw;
        }
    }

    /// <summary>The sentence the page shows: parts with 0 are left out.</summary>
    public static string Summary(int answered, int left, int held, string? endedBecause)
    {
        var parts = new List<string>();
        if (answered > 0) { parts.Add($"answered {answered.ToString(CultureInfo.InvariantCulture)}"); }
        if (left > 0) { parts.Add($"left {left.ToString(CultureInfo.InvariantCulture)} to you"); }
        if (held > 0) { parts.Add($"{held.ToString(CultureInfo.InvariantCulture)} wait for the decision limit"); }
        var text = parts.Count == 0 ? "The master reviewed no question." : "The master " + string.Join(", ", parts) + ".";
        return endedBecause is not null && held == 0 ? $"{text} It stopped: {endedBecause}" : text;
    }
}
