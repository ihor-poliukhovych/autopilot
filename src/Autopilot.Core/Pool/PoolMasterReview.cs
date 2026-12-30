using System.Globalization;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Local;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pool;

/// <summary>What the review needs to know to tell which Inbox questions it may look at.</summary>
public sealed record MasterReviewScope(
    IReadOnlySet<string> OpenIds,
    IReadOnlySet<string> ParkedIds,
    IReadOnlyDictionary<string, IReadOnlySet<DateTimeOffset>> Dismissed,
    Func<string, bool> IsLocalTask,
    Func<WorkItemListEntry, bool> AskedAgain,
    Func<string, bool> IsBusy)
{
    /// <summary>Autopilot mode answers questions: tasks labelled <c>person</c> are reviewed too (ADR 0207).</summary>
    public bool ByRule { get; init; }

    /// <summary>A pool run is alive; it answers the questions of the tasks in the pool.</summary>
    public bool PoolRunAlive { get; init; } = true;

    /// <summary>
    /// The time of the latest change after the given time that is not the master's own: the task text (other than its answer
    /// lines), a comment by a person or a label. Null when nothing else changed (ADR 0332).
    /// </summary>
    public Func<WorkItemListEntry, DateTimeOffset, DateTimeOffset?> ChangedAfter { get; init; } = static (_, _) => null;

    /// <summary>This scope with what Autopilot mode adds, read from the settings and the pool state.</summary>
    public MasterReviewScope ForMode(PoolConfig config, PoolStateStore state, Func<int, bool>? isProcessAlive, DateTimeOffset now) =>
        IntakePoolReview.Active(config, state)
            ? this with { ByRule = true, PoolRunAlive = state.IsRunAlive(now, PoolStateStore.DefaultStaleAfter, isProcessAlive ?? ProjectRunLock.IsAlive, Environment.ProcessId) }
            : this;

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
            id => (busy?.Invoke(id) ?? false) || taskLock?.TriageHolder(projectKey, id) is not null || SelfAnsweredAudit.IsRunning(state, id))
        {
            ChangedAfter = (entry, after) => ChangeAfter(tasks, entry, after),
        };

    private static readonly string[] SystemAuthors = [PersonNotes.PoolMasterAuthor, "autopilot"];

    // Something other than the master changed the task after `after`: a comment by a person, a label, the text.
    private static DateTimeOffset? ChangeAfter(LocalTaskService? tasks, WorkItemListEntry entry, DateTimeOffset after)
    {
        if (tasks is null || !LocalTaskService.TryParseNumber(entry.Id, out var number) || tasks.Show(number) is not { } detail)
        {
            return null;
        }

        var times = new List<DateTimeOffset>();
        times.AddRange(detail.Comments.Where(c => c.CreatedAt > after && !SystemAuthors.Contains(c.Author, StringComparer.OrdinalIgnoreCase)).Select(c => c.CreatedAt));
        times.AddRange(detail.History
            .Where(h => h.CreatedAt > after
                && (h.Kind == LocalTaskService.HistoryKind.Labels
                    || (h.Kind is LocalTaskService.HistoryKind.Updated or LocalTaskService.HistoryKind.Imported
                        && !h.Summary.Contains("pool master", StringComparison.OrdinalIgnoreCase))))
            .Select(h => h.CreatedAt));
        return times.Count == 0 ? null : times.Max();
    }

    // Triage asks again a question a person answered in the last 7 days (D-069): the person's answer is shown, not the master's.
    private static bool AskedAgainBefore(LocalTaskService? tasks, WorkItemListEntry entry)
    {
        if (tasks is null || entry.Triage is not { Stale: false } triage || !LocalTaskService.TryParseNumber(entry.Id, out var number) || tasks.Show(number) is not { } detail)
        {
            return false;
        }

        var parsed = TriageQuestion.Resolve(triage.Reason, triage.Options, triage.Recommended);
        var answered = EarlierAnswers.Answered(EarlierAnswers.Questions(detail.History, detail.Comments));
        return EarlierAnswers.Match(triage.Reason, parsed.Options, answered, TimeProvider.System.GetUtcNow() - EarlierAnswers.AskedAgainWindow) is not null;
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
        var person = scope.ByRule && PersonTasks.HasLabel(entry.Labels);
        var triage = entry.Triage;
        if (!person && triage is not { Label: "needs-human" })
        {
            return $"Task {entry.Id} has no question waiting for a person.";
        }

        if (!scope.IsLocalTask(entry.Id))
        {
            return $"Task {entry.Id} is not a task of this project's own task list; its question stays with a person.";
        }

        if (entry.InPool && (!scope.ByRule || scope.PoolRunAlive || person))
        {
            return $"Task {entry.Id} is in the pool; the pool's own master answers it.";
        }

        if (scope.ParkedIds.Contains(entry.Id))
        {
            return $"Task {entry.Id} is parked; the pool's own flow handles it.";
        }

        if (!person && triage!.Stale)
        {
            return $"The question of task {entry.Id} is out of date; it is triaged again first.";
        }

        if (triage is not null && QuestionDismissals.Hides(entry.Id, triage.TriagedAt, scope.Dismissed))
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
        [.. entries.Where(e => Refusal(e, scope) is null).OrderBy(e => e.Triage?.TriagedAt ?? DateTimeOffset.MinValue)];
}

/// <summary>Autopilot mode: the questions the master has not looked at yet, so a review starts when one arrives (ADR 0207).</summary>
public static class MasterArrival
{
    /// <summary>A question a limit or a failed run kept from the master is tried again after this long.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(30);

    /// <summary>The eligible questions the master has not looked at in their current version.</summary>
    public static IReadOnlyList<WorkItemListEntry> New(IReadOnlyList<WorkItemListEntry> entries, MasterReviewScope scope, PoolStateStore state, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(state);
        var notes = state.Review().Notes().ToDictionary(n => n.WorkItemId, StringComparer.Ordinal);
        var decisions = state.Decisions(1000);
        var limitReset = state.CurrentPause() is { IsUsageLimit: true, RetryAt: { } at } ? at : (DateTimeOffset?)null;
        var fresh = new List<WorkItemListEntry>();
        foreach (var entry in MasterReviewEligibility.Eligible(entries, scope))
        {
            var (isNew, stop) = Judge(entry, notes, decisions, now, limitReset, scope);
            if (isNew)
            {
                fresh.Add(entry);
            }
            else if (stop is not null && MasterReviewStore.Live(notes, entry.Id, entry.Triage!.TriagedAt) is not { Outcome: MasterReviewOutcomes.LeftToYou })
            {
                // The Inbox says the master stopped and what the person must do (ADR 0332).
                state.Review().SetNote(entry.Id, MasterReviewOutcomes.LeftToYou, stop, now);
            }
        }

        return fresh;
    }

    /// <summary>The most answers the master gives to one question, whatever changes between them (ADR 0332).</summary>
    public const int MaxAnswersPerQuestion = 3;

    /// <summary>The note the Inbox shows when the master stopped: that it stopped and what the person must do.</summary>
    public static string StopText(int answers, bool limit) =>
        $"The master answered {answers.ToString(CultureInfo.InvariantCulture)} time(s) and stopped: "
        + (limit ? $"it answers a question at most {MaxAnswersPerQuestion.ToString(CultureInfo.InvariantCulture)} times. " : "triage still says needs-human after its answer. ")
        + "You: answer the question in a comment, or change the task text, then the master looks again; or take the task yourself.";

    /// <summary>
    /// A <c>not-run</c> note is not a review (ADR 0214): after a usage limit the question is looked at again once the
    /// limit has reset (the time in the note, else the pool's pause), never before; after any other failure after
    /// <see cref="RetryAfter"/>.
    /// </summary>
    public static bool NotRunMayRetry(MasterReviewNote note, DateTimeOffset now, DateTimeOffset? poolLimitReset)
    {
        if (UsageLimit.IsUsageLimit(note.Reason))
        {
            var reset = UsageLimit.ResetTimeAt(note.Reason, note.At, TimeZoneInfo.Local)
                ?? (poolLimitReset is { } pool && pool > note.At ? pool : null);
            if (reset is { } at)
            {
                return now >= at;
            }
        }

        return now - note.At >= RetryAfter;
    }

    private static (bool New, string? Stop) Judge(WorkItemListEntry entry, IReadOnlyDictionary<string, MasterReviewNote> notes, IReadOnlyList<PoolDecision> decisions,
        DateTimeOffset now, DateTimeOffset? limitReset, MasterReviewScope scope)
    {
        var person = PersonTasks.HasLabel(entry.Labels);
        // A person task is decided once; a question once per triage (an undone answer too: a person looks at it).
        var since = person ? DateTimeOffset.MinValue : entry.Triage!.TriagedAt;
        if (person)
        {
            if (decisions.Any(d => d.WorkItemId == entry.Id && d.Kind == DecisionKinds.PersonTask))
            {
                return (false, null);
            }
        }
        else if (decisions.Where(d => d.WorkItemId == entry.Id && d.OutsidePool && d.Kind == DecisionKinds.Answer).ToList() is { Count: > 0 } own)
        {
            // The master's own answer starts a new triage; a question that triage still marks needs-human after it is not new
            // unless something other than the master changed (ADR 0332).
            var last = own.Max(d => d.CreatedAt);
            if (own.Count >= MaxAnswersPerQuestion)
            {
                return (false, StopText(own.Count, true));
            }

            if (last >= since)
            {
                return (false, null);
            }

            if (scope.ChangedAfter(entry, last) is not { } changed)
            {
                return (false, StopText(own.Count, false));
            }

            since = changed > since ? changed : since;
        }

        var isNew = MasterReviewStore.Live(notes, entry.Id, since) is not { } note
            || (note.Outcome == MasterReviewOutcomes.Held && now - note.At >= RetryAfter)
            || (note.Outcome == MasterReviewOutcomes.NotRun && NotRunMayRetry(note, now, limitReset));
        return (isNew, null);
    }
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
/// person's click. It uses the same code as the pool for each question (<see cref="MasterAnswering"/>): the same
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
    public async Task<MasterReviewResult> RunAsync(string? id, string? token, Action<MasterReviewLine>? report, CancellationToken ct, bool arrivals = false, IReadOnlySet<string>? only = null)
    {
        var state = options.State ?? throw new InvalidOperationException("The review needs the pool state.");
        var clock = options.Clock;
        var config = options.Config();
        if (!MasterOn(config, state) || options.Master is not { } master || options.Tasks is not { } tasks)
        {
            throw new MasterReviewRefusedException("The pool master is off in the pool settings.");
        }

        var entries = await list(ct).ConfigureAwait(false);
        var known = scope(entries).ForMode(config, state, options.IsProcessAlive, clock.GetUtcNow());
        IReadOnlyList<WorkItemListEntry> candidates;
        if (id is not null)
        {
            var one = entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.Ordinal))
                ?? throw new MasterReviewRefusedException($"Task {id} is not in the Inbox.");
            candidates = MasterReviewEligibility.Refusal(one, known) is { } why ? throw new MasterReviewRefusedException(why) : [one];
        }
        else
        {
            candidates = arrivals ? MasterArrival.New(entries, known, state, clock.GetUtcNow()) : MasterReviewEligibility.Eligible(entries, known);
            if (only is not null)
            {
                // The GitHub intake reviews the tasks it names, not every question of the project.
                candidates = [.. candidates.Where(e => only.Contains(e.Id))];
            }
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
                var person = known.ByRule && PersonTasks.HasLabel(item.Labels);
                if (!person && question.State != PoolTriageState.NeedsHuman)
                {
                    continue;
                }

                var info = await tasks.DescribeAsync(taskId, ct).ConfigureAwait(false);
                var json = File.Exists(triage.JsonPath(taskId)) ? await File.ReadAllTextAsync(triage.JsonPath(taskId), ct).ConfigureAwait(false) : null;
                if (known.ByRule && !person && question.AlreadyDone
                    && await triage.LoadRecordAsync(taskId, ct).ConfigureAwait(false) is { Result.AlreadyDone: true } record)
                {
                    var done = await CloseDoneAsync(tasks, taskId, info, record.Result, config, limit, Reserve, ct).ConfigureAwait(false);
                    if (done.Outcome == "answered")
                    {
                        store.ClearNote(taskId);
                        answered++;
                    }
                    else
                    {
                        store.SetNote(taskId, done.Outcome, done.Text, clock.GetUtcNow());
                        if (done.Outcome == MasterReviewOutcomes.LeftToYou)
                        {
                            store.AddDeferral(taskId, question.Detail, done.Rule ?? DeferRules.DoneCheck, clock.GetUtcNow());
                            left++;
                        }
                    }

                    Add(new MasterReviewLine(taskId, done.Outcome, done.Text));
                    continue;
                }

                MasterAnswering.AnswerVerdict verdict;
                try
                {
                    var (asked, choices, recommended) = Ask(question, person);
                    verdict = await answering.AnswerAsync(taskId, info, asked, choices, recommended, master, config,
                        Reserve, decisions, limit, tasks, ct, new ReviewAnswer(json, person)).ConfigureAwait(false);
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
                if (person)
                {
                    await tasks.RemovePersonLabelAsync(taskId, ct).ConfigureAwait(false);
                }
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

    public const string PersonQuestion = "This task is labelled person: it was set aside for a person. Decide it if it is an ordinary design choice; "
        + "leave it to a person if it needs a person's own hands, accounts or one of your rules.";

    public const string PersonDecide = "Decide the choice and let the agents build it.";

    public const string PersonLeave = "Leave it to a person: only a person can do this.";

    // The question, its options and the 1-based recommended one. A person task keeps triage's question when it has one.
    private static (string Question, IReadOnlyList<string> Options, int? Recommended) Ask(PoolTriage triaged, bool person)
    {
        if (triaged.State != PoolTriageState.NeedsHuman)
        {
            return (PersonQuestion, [PersonDecide, PersonLeave], null);
        }

        var parsed = TriageQuestion.Resolve(triaged.Detail, triaged.Options, triaged.Recommended);
        var recommended = parsed.Recommended is { } zero ? zero + 1 : (int?)null;
        if (!person)
        {
            return (triaged.Detail, parsed.Options, recommended);
        }

        IReadOnlyList<string> options = parsed.Options.Count > 0 ? [.. parsed.Options, PersonLeave] : [PersonDecide, PersonLeave];
        return ($"{PersonQuestion}\n{triaged.Detail}", options, recommended);
    }

    // "Already done" (ADR 0207): closed when the cited commit is on the base and the cited tests exist; else triaged again,
    // once, and after that left to a person.
    private async Task<(string Outcome, string Text, string? Rule)> CloseDoneAsync(IPoolTasks tasks, string id, PoolTaskInfo? info, TriageResult said,
        PoolConfig config, PoolDecisionLimit limit, Func<string?, string, string?> reserve, CancellationToken ct)
    {
        var state = options.State!;
        if (AlreadyDoneClose.HeldFor(info, options.RiskPaths?.Invoke() ?? []) is { } held)
        {
            return (MasterReviewOutcomes.LeftToYou, held, DeferRules.Security);
        }

        var cited = await tasks.CheckCitedWorkAsync(said.Reason, ct).ConfigureAwait(false);
        if (cited is { Holds: true })
        {
            if (!limit.TryReserve())
            {
                return (MasterReviewOutcomes.Held, limit.WaitText(), null);
            }

            var now = options.Clock.GetUtcNow();
            var title = info?.Title ?? id;
            var (decision, why) = await AlreadyDoneClose.TryCloseAsync(state, tasks, options.RiskPaths?.Invoke() ?? [], options.Clock,
                new ParkedTask(id, null, said.Reason, now), new DoneQuestion(id, title, info?.Body ?? string.Empty, said.Reason, []), new DoneProof(true, cited.Lines), ct).ConfigureAwait(false);
            if (decision is null)
            {
                limit.Unused();
                return (MasterReviewOutcomes.LeftToYou, why ?? "The task could not be closed.", DeferRules.DoneCheck);
            }

            limit.Made(id);
            return ("answered", AlreadyDoneClose.ClosedAnswer, null);
        }

        var missing = cited is null ? "The cited work cannot be checked here." : string.Join(' ', cited.Lines);
        if (cited is null || state.Review().Notes().Any(n => n.WorkItemId == id && n.Outcome == MasterReviewOutcomes.Rechecked))
        {
            return (MasterReviewOutcomes.LeftToYou, $"Already done could not be checked: {missing}", DeferRules.DoneCheck);
        }

        if (reserve(id, "triage") is { } budget)
        {
            return (MasterReviewOutcomes.NotRun, budget, null);
        }

        await tasks.RetriageAsync(id, ct).ConfigureAwait(false);
        return (MasterReviewOutcomes.Rechecked, $"Triaged again: {missing}", null);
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
