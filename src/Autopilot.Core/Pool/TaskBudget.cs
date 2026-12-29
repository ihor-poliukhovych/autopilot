using System.Globalization;
using Autopilot.Core.Config;

namespace Autopilot.Core.Pool;

/// <summary>
/// How much of its budget one task has used: its work runs since the budget started, and the hours it was
/// active since the first of them. Only the work runs (implement, retry, research) count against
/// <see cref="MaxRuns"/>; triage and master runs do not, so a task is not punished for its questions.
/// </summary>
public sealed record TaskBudgetUse(int Runs, int? MaxRuns, DateTimeOffset? FirstRun, int? MaxHours, DateTimeOffset Now)
{
    /// <summary>How <see cref="Reason"/> ends when only the time is used up; the re-check reads it from the park.</summary>
    public const string TimeOnlyEnd = "): its time.";

    /// <summary>
    /// The recorded time since the first work run in which the task was not active: a gate waiting for another task's
    /// build and test (ADR 0052), parked, queued, held or paused (ADR 0090).
    /// </summary>
    public TimeSpan Waited { get; init; }

    /// <summary>The time its stored run steps took since the first work run, without the waiting. Null when none is stored.</summary>
    public TimeSpan? StepTime { get; init; }

    /// <summary>The wall clock since the first work run. Null before any run.</summary>
    public TimeSpan? Wall => FirstRun is { } first ? TimeSpan.FromTicks(Math.Max(0, (Now - first).Ticks)) : null;

    /// <summary>
    /// The active time that counts: the wall clock without <see cref="Waited"/>, and never more than <see cref="StepTime"/>.
    /// Null before any run.
    /// </summary>
    public TimeSpan? Used
    {
        get
        {
            if (Wall is not { } wall)
            {
                return null;
            }

            var used = TimeSpan.FromTicks(Math.Max(0, (wall - Waited).Ticks));
            return StepTime is { } steps && steps < used ? steps : used;
        }
    }

    /// <summary>Whole active hours since the first work run; 0 before any.</summary>
    public int Hours => Used is { } used ? (int)Math.Floor(used.TotalHours) : 0;

    public bool RunsUsedUp => MaxRuns is { } max && Runs >= max;

    public bool HoursUsedUp => MaxHours is { } max && Used is { } used && used >= TimeSpan.FromHours(max);

    public bool UsedUp => RunsUsedUp || HoursUsedUp;

    /// <summary>Whether a budget is set at all.</summary>
    public bool Limited => MaxRuns is not null || MaxHours is not null;

    /// <summary>"3 of 8 runs, active 5.2 of 24 h (wall 96 h)": what the task card and the decision show.</summary>
    public string Text
    {
        get
        {
            var parts = new List<string>();
            if (MaxRuns is { } runs)
            {
                parts.Add(string.Create(CultureInfo.InvariantCulture, $"{Runs} of {runs} runs"));
            }

            if (MaxHours is { } hours)
            {
                parts.Add(Used is { } used && Wall is { } wall
                    ? string.Create(CultureInfo.InvariantCulture, $"active {Math.Min(Tenths(used), hours):0.#} of {hours} h (wall {Tenths(wall):0.#} h)")
                    : string.Create(CultureInfo.InvariantCulture, $"{hours} hours from the first run"));
            }

            return string.Join(", ", parts);
        }
    }

    // Rounded down, so a task under its budget never reads as having used all of it.
    private static double Tenths(TimeSpan time) => Math.Floor(time.TotalHours * 10) / 10;

    /// <summary>Why the budget is used up, as the decision and the park say it.</summary>
    public string Reason =>
        "The task's budget is used up (" + Text + (RunsUsedUp && HoursUsedUp ? "): runs and time." : RunsUsedUp ? "): all its runs." : TimeOnlyEnd);
}

/// <summary>Reads the budget use of tasks from <c>pool_agent_runs</c>, the recorded waits and the stored run steps.</summary>
public static class TaskBudget
{
    /// <summary>The kinds of agent run that count against <see cref="PoolBudgetConfig.TaskRuns"/>.</summary>
    public static IReadOnlyList<string> RunKinds { get; } = ["implement", "retry", "research"];

    private static bool Counts(string kind) => RunKinds.Contains(kind, StringComparer.Ordinal);

    public static TaskBudgetUse Of(PoolStateStore state, PoolBudgetConfig config, string workItemId, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(config);
        return Use(state.TaskRuns(workItemId).Where(r => Counts(r.Kind)).Select(r => r.StartedAt).ToList(), config, now,
            [.. state.TaskWaits(workItemId).Select(w => (w.StartedAt, w.Waited)), .. state.TaskIdle(workItemId).Select(i => (i.Since, now - i.Since))],
            state.TaskSteps(workItemId), Running(state).Contains(workItemId));
    }

    /// <summary>The use of every task that has a counted run, by id.</summary>
    public static IReadOnlyDictionary<string, TaskBudgetUse> All(PoolStateStore state, PoolBudgetConfig config, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(config);
        var waits = state.TaskWaits().Select(w => (w.WorkItemId, w.StartedAt, w.Waited))
            .Concat(state.TaskIdle().Select(i => (i.WorkItemId, StartedAt: i.Since, Waited: now - i.Since)))
            .ToLookup(w => w.WorkItemId, w => (w.StartedAt, w.Waited), StringComparer.Ordinal);
        var steps = state.TaskSteps().ToLookup(s => s.TaskId, StringComparer.Ordinal);
        var running = Running(state);
        return state.TaskRuns().Where(r => Counts(r.Kind)).GroupBy(r => r.WorkItemId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => Use(g.Select(r => r.StartedAt).ToList(), config, now, [.. waits[g.Key]], [.. steps[g.Key]], running.Contains(g.Key)), StringComparer.Ordinal);
    }

    private static HashSet<string> Running(PoolStateStore state) =>
        state.Slots().Where(s => s.State == "running").Select(s => s.WorkItemId).ToHashSet(StringComparer.Ordinal);

    // Only the waiting after the first counted run is taken off: a fresh budget (ResetTaskBudget) starts without the old waits.
    private static TaskBudgetUse Use(List<DateTimeOffset> starts, PoolBudgetConfig config, DateTimeOffset now,
        IReadOnlyList<(DateTimeOffset StartedAt, TimeSpan Waited)> waits, IReadOnlyList<Runs.AgentRunRecord> steps, bool running)
    {
        if (starts.Count == 0)
        {
            return new(0, config.TaskRuns, null, config.TaskHours, now);
        }

        var first = starts.Min();
        var idle = Merge(waits.Where(w => w.StartedAt >= first).Select(w => (From: w.StartedAt, To: w.StartedAt + w.Waited)), now);

        // A step without an end counts only while the task runs and it is the latest one; a dead run leaves such steps.
        var own = steps.Where(s => s.StartedAt >= first && s.Role != Runs.AgentRunRoles.ApproveWait).OrderBy(s => s.StartedAt).ToList();
        var worked = Merge(own.Select((s, i) => (From: s.StartedAt, To: s.EndedAt ?? (running && i == own.Count - 1 ? now : s.StartedAt))), now);
        var overlap = TimeSpan.FromTicks(worked.Sum(w => idle.Sum(i => Math.Max(0, (Min(w.To, i.To) - Max(w.From, i.From)).Ticks))));
        return new(starts.Count, config.TaskRuns, first, config.TaskHours, now)
        {
            Waited = Length(idle),
            StepTime = own.Count == 0 ? null : Length(worked) - overlap,
        };
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static TimeSpan Length(List<(DateTimeOffset From, DateTimeOffset To)> intervals) => TimeSpan.FromTicks(intervals.Sum(i => (i.To - i.From).Ticks));

    // The intervals up to now, without overlaps, so no time is counted twice.
    private static List<(DateTimeOffset From, DateTimeOffset To)> Merge(IEnumerable<(DateTimeOffset From, DateTimeOffset To)> intervals, DateTimeOffset now)
    {
        var merged = new List<(DateTimeOffset From, DateTimeOffset To)>();
        foreach (var (from, to) in intervals.Select(i => (i.From, To: Min(i.To, now))).Where(i => i.To > i.From).OrderBy(i => i.From))
        {
            if (merged.Count > 0 && from <= merged[^1].To)
            {
                merged[^1] = (merged[^1].From, Max(merged[^1].To, to));
            }
            else
            {
                merged.Add((from, to));
            }
        }

        return merged;
    }
}

/// <summary>The closed list of final outcomes for a task whose budget is used up.</summary>
public static class BudgetOutcomes
{
    public const string Split = "split";
    public const string Rewrite = "rewrite";
    public const string Close = "close";
    public const string Person = "person";

    public static IReadOnlyList<string> All { get; } = [Split, Rewrite, Close, Person];
}

/// <summary>
/// One subtask of a split: a title and a text an agent can finish alone. <paramref name="Files"/> are the files it is
/// expected to change; <paramref name="After"/> are the 1-based numbers of earlier subtasks the master says it needs.
/// </summary>
public sealed record BudgetSubtask(string Title, string Body, IReadOnlyList<string>? Files = null, IReadOnlyList<int>? After = null);

/// <summary>Orders the subtasks of a split, so that two of them never change one file at the same time.</summary>
public static class SplitOrder
{
    /// <summary>
    /// For each subtask, the 0-based indexes of the earlier subtasks it waits for: those the master named, and those
    /// that share a file with it (its expected files and any <c>Paths:</c> line of its text). A number that does not
    /// name an earlier subtask is ignored, so the order can never be a cycle.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<int>> Dependencies(IReadOnlyList<BudgetSubtask> subtasks)
    {
        ArgumentNullException.ThrowIfNull(subtasks);
        var files = subtasks.Select(t => (IReadOnlyList<string>)[.. (t.Files ?? []).Concat(PoolTaskHints.PathsFrom(t.Body)).Where(f => !string.IsNullOrWhiteSpace(f))]).ToList();
        return [.. subtasks.Select((t, i) => (IReadOnlyList<int>)[.. Enumerable.Range(0, i)
            .Where(earlier => (t.After?.Contains(earlier + 1) ?? false) || PathOverlap.Overlaps(files[earlier], files[i]))])];
    }
}

/// <summary>What the master is told about a task whose budget is used up.</summary>
public sealed record BudgetEndQuestion(string WorkItemId, string Title, string TaskText, string Budget, string History);

/// <summary>
/// The master's final outcome: one of <see cref="BudgetOutcomes"/>, why, and what the outcome needs (a new title and
/// text for a rewrite, the subtasks of a split). <paramref name="Failure"/> is the error of a master run that did not answer.
/// </summary>
public sealed record BudgetEndAnswer(string Outcome, string Reason, string? Title = null, string? Body = null, IReadOnlyList<BudgetSubtask>? Subtasks = null, string? Failure = null);

/// <summary>Code that checks the master's final outcome. Anything that does not hold leaves the task to a person.</summary>
public static class BudgetEndGuard
{
    public const int MinSubtasks = 2;
    public const int MaxSubtasks = 5;
    public const int MinReason = 20;
    public const int MinBody = 40;
    public const int MaxBody = 20000;

    /// <summary>The checked outcome and a line that says why; a refused answer comes back as <see cref="BudgetOutcomes.Person"/>.</summary>
    public sealed record Outcome(string Kind, string Line, BudgetEndAnswer Answer);

    public static Outcome Check(BudgetEndAnswer answer, PoolTaskInfo? task, IReadOnlyList<string> alwaysAsk)
    {
        ArgumentNullException.ThrowIfNull(answer);
        var reason = ParkReviewGuard.OneLine(answer.Reason);
        if (answer.Failure is not null)
        {
            return Person("The master gave no answer: " + ParkReviewGuard.OneLine(answer.Failure));
        }

        if (!BudgetOutcomes.All.Contains(answer.Outcome, StringComparer.Ordinal))
        {
            return Person($"The master answered \"{ParkReviewGuard.OneLine(answer.Outcome)}\", which is not on the list.");
        }

        if (answer.Outcome == BudgetOutcomes.Person)
        {
            return Person(reason.Length > 0 ? reason : "The pool master left it to a person.");
        }

        if (reason.Length < MinReason)
        {
            return Person($"The master chose {answer.Outcome} without a reason a person can check.");
        }

        if (task is null)
        {
            return Person("The task could not be read, so its outcome is left to a person.");
        }

        switch (answer.Outcome)
        {
            case BudgetOutcomes.Split:
                var subtasks = answer.Subtasks ?? [];
                if (subtasks.Count is < MinSubtasks or > MaxSubtasks)
                {
                    return Person($"The master split the task into {subtasks.Count} subtask(s); {MinSubtasks} to {MaxSubtasks} are allowed.");
                }

                if (subtasks.Any(t => t.Title.Trim().Length < 3 || t.Title.Trim().Length > 300 || t.Body.Trim().Length < MinBody || t.Body.Length > MaxBody))
                {
                    return Person($"A subtask has no real title or a text shorter than {MinBody} characters.");
                }

                if (subtasks.Select(t => t.Title.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != subtasks.Count
                    || subtasks.Any(t => string.Equals(t.Title.Trim(), task.Title.Trim(), StringComparison.OrdinalIgnoreCase)))
                {
                    return Person("Two subtasks have the same title, or a subtask repeats the task's title.");
                }

                if (subtasks.Select(t => MasterGuard.SafetyNet(t.Title + "\n" + t.Body, [], alwaysAsk)).FirstOrDefault(h => h is not null) is { } splitHit)
                {
                    return Person(splitHit.Reason);
                }

                return new Outcome(BudgetOutcomes.Split, reason, answer);

            case BudgetOutcomes.Rewrite:
                var title = answer.Title?.Trim() is { Length: > 0 } t ? t : task.Title;
                var body = answer.Body?.Trim() ?? string.Empty;
                if (body.Length < MinBody || body.Length > MaxBody || title.Length > 300)
                {
                    return Person($"The rewritten text is shorter than {MinBody} characters or too long.");
                }

                if (string.Equals(body, task.Body.Trim(), StringComparison.Ordinal))
                {
                    return Person("The rewritten text is the same as the task's text.");
                }

                if (MasterGuard.SafetyNet(title + "\n" + body, [], alwaysAsk) is { } rewriteHit)
                {
                    return Person(rewriteHit.Reason);
                }

                return new Outcome(BudgetOutcomes.Rewrite, reason, answer with { Title = title, Body = body });

            default:
                return new Outcome(BudgetOutcomes.Close, reason, answer);
        }

        Outcome Person(string line) => new(BudgetOutcomes.Person, line, answer);
    }
}

/// <summary>What <see cref="TaskBudgetEnd.DecideAsync"/> did: the outcome (<see cref="Pending"/> when the master could not be asked yet), what to say, and the decision.</summary>
public sealed record BudgetEndResult(string Outcome, string Message, PoolDecision? Decision)
{
    /// <summary>The master could not be asked yet: the task is parked with <see cref="ParkCode.BudgetPending"/>.</summary>
    public const string Pending = "pending";
}

/// <summary>
/// The final outcome of a task whose budget is used up, without a person. The master chooses once from
/// <see cref="BudgetOutcomes"/>; <see cref="BudgetEndGuard"/> checks the answer; the work branch is cleaned up
/// (<see cref="RunLeftovers"/>, through <see cref="IPoolTasks.ReleaseLeftoversAsync"/>); and the outcome is a
/// <see cref="DecisionKinds.BudgetEnd"/> decision a person can undo, which gives the task a fresh budget. A task whose
/// master already chose once is left to a person without a new master run.
/// </summary>
public sealed class TaskBudgetEnd(PoolStateStore state, PoolService pool, IPoolTasks tasks, IPoolMaster? master, Func<PoolConfig> config, TimeProvider clock)
{
    /// <summary>
    /// Decides the final outcome of a task whose budget <paramref name="use"/> is used up. <paramref name="mayAskMaster"/>
    /// counts the master run (false parks the task as <see cref="ParkCode.BudgetPending"/>); <paramref name="asked"/>
    /// hears whether the master really answered. The task is never left in the pool as it was.
    /// </summary>
    public async Task<BudgetEndResult> DecideAsync(string id, TaskBudgetUse use, string? category, Func<string, bool> mayAskMaster, Action<string, bool> asked, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(use);
        ArgumentNullException.ThrowIfNull(mayAskMaster);
        ArgumentNullException.ThrowIfNull(asked);
        var settings = config();
        var now = clock.GetUtcNow();
        var budget = use.Reason;
        // The master is a model that may split or rewrite the task, so a task waiting for a person is not put to it (ADR 0312).
        // It is only parked: a recorded outcome would count as the master's one choice, which is still due after the answer.
        string? held;
        try
        {
            held = await tasks.SecurityHoldAsync(id, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            held = "Whether the task waits for a person could not be read, so a person decides.";
        }

        if (held is not null)
        {
            var waits = $"{budget} {held}";
            pool.Remove(id);
            state.Park(id, category, waits, now, ParkCode.Budget);
            return new BudgetEndResult(BudgetOutcomes.Person, waits, null);
        }

        if (state.Decisions().Any(d => d.Kind == DecisionKinds.BudgetEnd && d.WorkItemId == id && d.RevertedAt is null))
        {
            return await ApplyAsync(id, category, budget, PersonOutcome("The master already chose a final outcome for this task once; a person decides now."), null, ct).ConfigureAwait(false);
        }

        if (master is null)
        {
            return await ApplyAsync(id, category, budget, PersonOutcome("No pool master can choose a final outcome."), null, ct).ConfigureAwait(false);
        }

        if (!mayAskMaster(id))
        {
            var waits = $"{budget} The master chooses its final outcome when it has room for a decision.";
            pool.Remove(id);
            state.Park(id, category, waits, now, ParkCode.BudgetPending);
            return new BudgetEndResult(BudgetEndResult.Pending, waits, null);
        }

        PoolTaskInfo? info;
        try
        {
            info = await tasks.DescribeAsync(id, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            info = null;
        }

        BudgetEndAnswer answer;
        try
        {
            answer = await master.DecideBudgetEndAsync(new BudgetEndQuestion(id, info?.Title ?? "Task " + id, info?.Body ?? string.Empty, budget, History(id)), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            answer = new BudgetEndAnswer(BudgetOutcomes.Person, string.Empty, Failure: ex.Message);
        }

        asked(id, answer.Failure is null);
        var checkedAnswer = BudgetEndGuard.Check(answer, info, settings.AlwaysAsk);
        if (checkedAnswer.Kind == BudgetOutcomes.Split && IsSplitChild(id))
        {
            // A subtask of a split is not split again, so a split can never go on without end.
            checkedAnswer = PersonOutcome("The master split the task again, but it is itself a subtask of a split; a person decides.");
        }

        return await ApplyAsync(id, category, budget, checkedAnswer, info, ct).ConfigureAwait(false);
    }

    // Whether a split that still stands created this task.
    private bool IsSplitChild(string id) =>
        state.Decisions().Where(d => d.Kind == DecisionKinds.BudgetEnd && d.RevertedAt is null)
            .Any(d => state.BudgetEndUndoOf(d.Id) is { Outcome: BudgetOutcomes.Split } undo && undo.Created.Any(c => string.Equals(c.TrimStart('#'), id.TrimStart('#'), StringComparison.Ordinal)));

    private static BudgetEndGuard.Outcome PersonOutcome(string line) => new(BudgetOutcomes.Person, line, new BudgetEndAnswer(BudgetOutcomes.Person, line));

    // What the task's failed runs said, newest last, for the master: the failure decisions and the current park.
    private string History(string id)
    {
        var lines = state.Decisions(200).Where(d => d.WorkItemId == id && d.Kind is DecisionKinds.Failure or DecisionKinds.PutBack)
            .Take(5).Reverse().Select(d => "- " + ParkReviewGuard.OneLine(d.Kind == DecisionKinds.PutBack ? d.Question : d.Question + " -> " + d.Reason)).ToList();
        if (state.Parked().FirstOrDefault(p => p.WorkItemId == id) is { } parked)
        {
            lines.Add("- parked: " + ParkReviewGuard.OneLine(parked.Reason));
        }

        return string.Join('\n', lines);
    }

    private async Task<BudgetEndResult> ApplyAsync(string id, string? category, string budget, BudgetEndGuard.Outcome outcome, PoolTaskInfo? info, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var failures = state.Failures(id);
        var line = outcome.Line;

        // The work branch goes first: no outcome keeps a half-done attempt around. Work is never lost (RunLeftovers keeps it as -attempt-N).
        try
        {
            if (await tasks.ReleaseLeftoversAsync(id, ct).ConfigureAwait(false) is { } cleaned)
            {
                line += " " + cleaned;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            line += $" The work branch could not be cleaned up: {ex.Message}";
        }

        var kind = outcome.Kind;
        IReadOnlyList<string> created = [];
        string answerText;
        switch (kind)
        {
            case BudgetOutcomes.Split when await TryAsync(() => tasks.SplitAsync(id, outcome.Answer.Subtasks!, ct)).ConfigureAwait(false) is { Count: > 0 } ids:
                created = ids;
                pool.Remove(id);
                foreach (var child in ids)
                {
                    pool.Add(child);
                }

                answerText = $"Split into {string.Join(", ", ids.Select(c => "#" + c.TrimStart('#')))}.";
                state.Park(id, category, $"{budget} {answerText} {line}", now, ParkCode.BudgetSplit);
                break;

            case BudgetOutcomes.Rewrite when await TryAsync(() => tasks.RewriteAsync(id, outcome.Answer.Title!, outcome.Answer.Body!, ct)).ConfigureAwait(false):
                answerText = "Rewritten as a simpler task, back in the pool with a fresh budget.";
                state.Unpark(id);
                state.ClearFailures(id);
                state.ResetTaskBudget(id, now);
                pool.Add(id);
                break;

            case BudgetOutcomes.Close when await TryAsync(() => tasks.CloseAsync(id, outcome.Line, ct)).ConfigureAwait(false):
                answerText = "Closed as won't-do.";
                pool.Remove(id);
                state.Unpark(id);
                break;

            default:
                if (kind != BudgetOutcomes.Person)
                {
                    line = $"The master chose {kind}, but the task source could not do it, so a person decides. {line}";
                    kind = BudgetOutcomes.Person;
                }

                answerText = "Left to a person.";
                pool.Remove(id);
                state.Park(id, category, $"{budget} {line}", now, ParkCode.Budget);
                break;
        }

        var decision = state.AddDecision(id, DecisionKinds.BudgetEnd, budget, answerText, line, null, now);
        state.SetBudgetEndUndo(decision.Id, new BudgetEndUndo(kind, kind == BudgetOutcomes.Rewrite ? info?.Title : null, kind == BudgetOutcomes.Rewrite ? info?.Body : null, created, failures));
        return new BudgetEndResult(kind, $"{budget} {answerText} {line}", decision);
    }

    private static async Task<T?> TryAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return default;
        }
    }

    /// <summary>
    /// Undoes a final outcome: a rewritten text is restored, the subtasks of a split are closed, a closed task is
    /// reopened, a park is lifted; the task gets a fresh budget and goes back in the pool. A running task is left alone.
    /// </summary>
    public static bool Undo(PoolStateStore state, PoolService pool, Tasks.LocalTaskService? tasks, PoolDecision decision, string author, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentNullException.ThrowIfNull(decision);
        var id = decision.WorkItemId;
        if (SelfAnsweredAudit.IsRunning(state, id))
        {
            return false;
        }

        var before = state.BudgetEndUndoOf(decision.Id) ?? new BudgetEndUndo(BudgetOutcomes.Person, null, null, [], 0);
        var number = Tasks.LocalTaskService.TryParseNumber(id, out var n) ? n : (int?)null;
        switch (before.Outcome)
        {
            case BudgetOutcomes.Rewrite when tasks is not null && number is { } rewritten && before.Body is not null:
                tasks.Update(rewritten, before.Title, before.Body, author);
                break;
            case BudgetOutcomes.Split:
                foreach (var child in before.Created)
                {
                    pool.Remove(child);
                    state.Unpark(child);
                    if (tasks is not null && Tasks.LocalTaskService.TryParseNumber(child.TrimStart('#'), out var c))
                    {
                        tasks.Close(c, author);
                    }
                }

                break;
            case BudgetOutcomes.Close when tasks is not null && number is { } closed:
                tasks.Reopen(closed, author);
                break;
        }

        state.Revert(decision.Id, at);
        state.Unpark(id);
        state.SetFailures(id, 0, at);
        state.ResetTaskBudget(id, at);
        pool.Add(id);
        return true;
    }
}
