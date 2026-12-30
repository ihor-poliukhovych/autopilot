using System.Text.RegularExpressions;

namespace Autopilot.Core.Pool;

/// <summary>Whom a waiting task waits for. Only <see cref="You"/> needs a person.</summary>
public enum PoolWaitGroup
{
    /// <summary>A question for a person, an owner-only category, retries used up or a gate finding a person must judge.</summary>
    You,

    /// <summary>Depends on a task that has not merged, or that failed or is parked.</summary>
    OtherTask,

    /// <summary>Queued, or shares a hot file with a running task.</summary>
    Slot,

    /// <summary>The master's decision window, a pause or a triage running elsewhere: it resumes by itself.</summary>
    Pool,
}

/// <summary>The reason codes of <see cref="PoolWaiting.Classify"/>.</summary>
public static class PoolWaitCodes
{
    public const string Question = "question";
    public const string OwnerOnly = "owner-only";
    public const string RetriesUsed = "retries-used";
    public const string GateFinding = "gate-finding";
    public const string DependencyCycle = "dependency-cycle";
    public const string AnswerUndone = "answer-undone";
    public const string Parked = "parked";
    public const string DependsOn = "depends-on";
    public const string DependencyFailed = "dependency-failed";
    public const string Queued = "queued";
    public const string SlotBusy = "slot-busy";
    public const string HotFile = "hot-file";
    public const string NotTriaged = "not-triaged";
    public const string MasterAnswers = "master-answers";
    public const string DecisionLimit = "decision-limit";
    public const string Paused = "paused";
    public const string TriageElsewhere = "triage-elsewhere";
    public const string AgentFailed = "agent-failed";
    public const string BlockedFiles = "blocked-files";
    public const string AlreadyDone = "already-done";
    public const string ResearchFailed = "research-failed";
    public const string ReviewLimit = "review-limit";
    public const string InFlightLimit = "in-flight-limit";
}

/// <summary>Why one task waits: its group, a reason code, the task it waits for (if any) and a short text.</summary>
public sealed record PoolWaitReason(string TaskId, PoolWaitGroup Group, string Code, string? WaitsFor, string Text);

/// <summary>How many waiting tasks are in each group.</summary>
public sealed record PoolWaitCounts(int You, int OtherTask, int Slot, int Pool);

/// <summary>
/// The one place that says whom a parked or waiting task waits for. The Pool page, its stepper counts and the
/// Inbox read it, so "Waiting for you" counts only what needs a person. Pure: no I/O.
/// </summary>
public static partial class PoolWaiting
{
    /// <summary>Categories a person always decides (pool.alwaysAsk can name them).</summary>
    public static readonly IReadOnlySet<string> OwnerOnly = new HashSet<string>(Autopilot.Core.Config.PoolCategories.All, StringComparer.OrdinalIgnoreCase);

    private const int QuestionLength = 80;

    /// <summary>The start of the slot wait text of a task held by <c>pool.maxWaitingForYou</c>.</summary>
    public const string ReviewLimitPrefix = "held: waiting for you";

    /// <summary>The slot wait text of a task held by <c>pool.maxWaitingForYou</c>.</summary>
    public static string ReviewLimitText(int count, int limit) =>
        $"{ReviewLimitPrefix}: {count} task(s) wait for you (limit {limit}); new tasks start when you have cleared some";

    /// <summary>The start of the slot wait text of a task held by <c>pool.maxTasksInFlight</c>.</summary>
    public const string InFlightLimitPrefix = "held: cap on tasks in flight";

    /// <summary>The slot wait text of a task held by <c>pool.maxTasksInFlight</c>.</summary>
    public static string InFlightLimitText(int count, int limit) =>
        $"{InFlightLimitPrefix} reached: {count} of {limit} (pool.maxTasksInFlight); a new task starts when one has merged or left the pool";

    /// <param name="id">The task.</param>
    /// <param name="readiness">The queue's readiness word: ready, needs an answer, not triaged, waits for &lt;id&gt;, parked.</param>
    /// <param name="parked">The parked record when the task is parked.</param>
    /// <param name="slot">The pool slot of the task when it has one in state "waiting".</param>
    /// <param name="pause">The pool's current pause, if any.</param>
    /// <param name="masterAnswers">True when the pool master answers triage questions (unattended with the master on).</param>
    /// <param name="agentFailure">The reason the agent of this task ended in an error in the last run, if it did.</param>
    /// <param name="decisionWindow">
    /// When the master's decision limit is reached, the wait text of <see cref="PoolDecisionLimit.Text"/>; a
    /// question the master answers then waits for the window, in the Pool group. Null when the window has room.
    /// </param>
    public static PoolWaitReason Classify(string id, string? readiness, ParkedTask? parked, PoolSlot? slot, PoolPause? pause, bool masterAnswers, string? agentFailure = null, TimeZoneInfo? zone = null, string? decisionWindow = null)
    {
        if (parked is not null)
        {
            return OfParked(id, parked);
        }

        // A failure the running pool will try again (its slot says "waiting") is not a person's matter: the record stays until
        // the task starts, so the queue showed "Needs a person" for tasks only waiting for a free slot (769-771, 5 Dec).
        if (agentFailure is not null && slot is not { State: "waiting" })
        {
            return new(id, PoolWaitGroup.You, PoolWaitCodes.AgentFailed, null, "failed to start");
        }

        var word = readiness?.Trim() ?? string.Empty;
        if (word.StartsWith("waits for", StringComparison.Ordinal))
        {
            var other = word["waits for".Length..].Trim();
            return new(id, PoolWaitGroup.OtherTask, PoolWaitCodes.DependsOn, other, $"waits for #{other}");
        }

        if (slot is { State: "waiting", Detail: { } detail } && DependsOnSlot().Match(detail) is { Success: true } dep)
        {
            var other = dep.Groups[1].Value;
            return new(id, PoolWaitGroup.OtherTask, PoolWaitCodes.DependsOn, other, $"waits for #{other}");
        }

        // The run holds the task in the queue until the master's decision window has room.
        if (slot is { State: "waiting", Detail: { } limited } && limited.StartsWith(PoolDecisionLimit.WaitPrefix, StringComparison.Ordinal))
        {
            return new(id, PoolWaitGroup.Pool, PoolWaitCodes.DecisionLimit, null, limited);
        }

        // pool.maxWaitingForYou: the run holds the task in the queue while too many tasks wait for a person. It is a
        // Pool wait so that the held task does not count itself.
        if (slot is { State: "waiting", Detail: { } review } && review.StartsWith(ReviewLimitPrefix, StringComparison.Ordinal))
        {
            return new(id, PoolWaitGroup.Pool, PoolWaitCodes.ReviewLimit, null, review);
        }

        if (slot is { State: "waiting", Detail: { } flight } && flight.StartsWith(InFlightLimitPrefix, StringComparison.Ordinal))
        {
            return new(id, PoolWaitGroup.Pool, PoolWaitCodes.InFlightLimit, null, flight);
        }

        if (word == "needs an answer")
        {
            return !masterAnswers ? new(id, PoolWaitGroup.You, PoolWaitCodes.Question, null, "your answer needed: triage asked a question")
                : decisionWindow is not null ? new(id, PoolWaitGroup.Pool, PoolWaitCodes.DecisionLimit, null, decisionWindow)
                : new(id, PoolWaitGroup.Slot, PoolWaitCodes.MasterAnswers, null, "the pool master answers its question when its turn comes");
        }

        if (pause is not null)
        {
            return new(id, PoolWaitGroup.Pool, PoolWaitCodes.Paused, null, PauseText(pause, zone));
        }

        if (slot is { State: "waiting", Detail: { } held } && SharesFiles().Match(held) is { Success: true } files)
        {
            var other = files.Groups[1].Value;
            var why = files.Groups[2].Success ? $" ({files.Groups[2].Value})" : string.Empty;
            return new(id, PoolWaitGroup.Slot, PoolWaitCodes.HotFile, other, $"shares files with #{other}{why}");
        }

        if (slot is { State: "waiting" })
        {
            return new(id, PoolWaitGroup.Slot, PoolWaitCodes.SlotBusy, null, "waits for a free slot");
        }

        return word == "not triaged"
            ? new(id, PoolWaitGroup.Slot, PoolWaitCodes.NotTriaged, null, "the pool triages it when its turn comes")
            : new(id, PoolWaitGroup.Slot, PoolWaitCodes.Queued, null, "queued");
    }

    /// <summary>
    /// The waiting reasons of the queued tasks (id, readiness word). The last parked record and the last slot of an id
    /// count; a task whose slot is running is left out unless it is also parked. Pure: no I/O.
    /// </summary>
    public static List<PoolWaitReason> ClassifyQueue(
        IEnumerable<(string Id, string? Readiness)> queue,
        IEnumerable<ParkedTask> parked,
        IEnumerable<PoolSlot> slots,
        PoolPause? pause,
        bool masterAnswers,
        IReadOnlyDictionary<string, string> agentFailures,
        string? decisionWindow = null)
    {
        var parkedById = parked.GroupBy(p => p.WorkItemId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        var slotById = slots.GroupBy(s => s.WorkItemId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        return queue
            .Where(q => slotById.GetValueOrDefault(q.Id)?.State != "running" || parkedById.ContainsKey(q.Id))
            .Select(q => Classify(q.Id, q.Readiness, parkedById.GetValueOrDefault(q.Id), slotById.GetValueOrDefault(q.Id), pause, masterAnswers, agentFailures.GetValueOrDefault(q.Id), decisionWindow: decisionWindow))
            .ToList();
    }

    /// <summary>The counts per group.</summary>
    public static PoolWaitCounts Count(IEnumerable<PoolWaitReason> reasons)
    {
        int you = 0, other = 0, slot = 0, pool = 0;
        foreach (var r in reasons)
        {
            switch (r.Group)
            {
                case PoolWaitGroup.You: you++; break;
                case PoolWaitGroup.OtherTask: other++; break;
                case PoolWaitGroup.Slot: slot++; break;
                default: pool++; break;
            }
        }

        return new(you, other, slot, pool);
    }

    private static PoolWaitReason OfParked(string id, ParkedTask parked)
    {
        var reason = parked.Reason ?? string.Empty;

        // The group and the wait code come from the park's code and the property table. The category (data, not the
        // reason text) only turns "parked" into "owner-only" for a park a person always decides. The reason is read
        // below only to build the display string.
        var code = ParkCodes.CodeOf(parked);
        if (parked.Category is { } category && OwnerOnly.Contains(category) && code is not (ParkCode.BlockedFiles or ParkCode.BlockedFilesStays or ParkCode.StaysForYou
            or ParkCode.AlreadyDone or ParkCode.DependencyParked or ParkCode.DecisionLimit or ParkCode.TriageElsewhere or ParkCode.ResearchFailed))
        {
            return new(id, PoolWaitGroup.You, PoolWaitCodes.OwnerOnly, null, "parked: " + category);
        }

        if (code is not { } known)
        {
            return new(id, PoolWaitGroup.You, PoolWaitCodes.Parked, null, "parked: " + Short(reason));
        }

        var props = ParkCodes.Of(known);
        var waitsFor = known == ParkCode.DependencyParked ? ParkCodes.DependencyOf(reason) : null;
        return new(id, props.Group, props.WaitCode, waitsFor, DisplayOf(known, reason, waitsFor));
    }

    // The display string of a parked task: the text of the code, with a piece of the reason where it helps a person.
    private static string DisplayOf(ParkCode code, string reason, string? waitsFor)
    {
        switch (code)
        {
            case ParkCode.ResearchFailed:
                return "research failed: " + Short(reason);
            case ParkCode.BlockedFiles:
            case ParkCode.BlockedFilesStays:
                var end = reason.IndexOf(". Allow it", StringComparison.Ordinal);
                var what = end < 0 ? reason : "agents cannot " + reason[ParkTexts.BlockedPrefix.Length..end];
                return Short(what) + ": allow it or edit it yourself";
            case ParkCode.StaysForYou:
                return "stays for you: " + Short(reason.StartsWith(ParkTexts.StaysPrefix, StringComparison.Ordinal) ? reason[ParkTexts.StaysPrefix.Length..] : reason);
            case ParkCode.AlreadyDone:
                return "already done? check the evidence, then close it";
            case ParkCode.DependencyParked:
                return waitsFor is null ? "waits for another task, which did not finish" : $"waits for #{waitsFor}, which did not finish";
            case ParkCode.DecisionLimit:
                // Written only by an older build: the next pool run puts it back into the queue.
                return "held by the old decision limit: the next pool run puts it back in the queue";
            case ParkCode.TriageElsewhere:
                return "held: its triage runs in another process";
            case ParkCode.RetriesUsedUp:
            case ParkCode.RetriesUsedUpStays:
                return "failed and the retries are used up";
            case ParkCode.MergeUndone:
            case ParkCode.MergeUndoneInfrastructure:
            case ParkCode.MergeUndoneNotReady:
                return "a gate finding for you to judge";
            case ParkCode.DependencyCycle:
                return "its dependencies form a cycle";
            case ParkCode.AnswerUndone:
                return "your answer needed: the Autopilot answer was undone";
            case ParkCode.Budget:
                return "its budget is used up: you decide what happens to it";
            case ParkCode.BudgetPending:
                return "its budget is used up: the pool master chooses its outcome when it has room";
            case ParkCode.FindingStands:
                return "a review finding the agents could not fix: you decide";
            case ParkCode.Rejected:
                return "rejected, left for you: " + Short(reason);
            case ParkCode.AssertionChanges:
                return "assertion changes of existing tests wait for your approval";
            case ParkCode.NeedsPersonReview:
                return "waiting for your review: " + Short(reason);
            case ParkCode.PublishRefused:
                return "the pull request text holds a secret: " + Short(reason);
            case ParkCode.BaseRed:
                return "the base branch is red: the same tests fail without this task";
            case ParkCode.BudgetSplit:
                return "split into subtasks when its budget was used up: close it when they are done";
            case ParkCode.CannotFix:
            case ParkCode.NotReady:
            case ParkCode.NotReadyStays:
            case ParkCode.AlreadyDoneLegacy:
            case ParkCode.MasterStopped:
                return "your answer needed: " + Short(AfterColon(reason));
            default:
                return "parked: " + Short(reason);
        }
    }

    /// <summary>"Paused: &lt;short reason&gt; · resumes at &lt;time&gt;", or "until you resume" when only a person ends it.</summary>
    public static string PauseText(PoolPause pause, TimeZoneInfo? zone = null)
    {
        var reason = Short(pause.Reason).TrimEnd('.');
        var ends = pause.RetryAt is { } at
            ? $"resumes at {PoolPause.ResetTime(at, zone ?? TimeZoneInfo.Local)}"
            : "until you resume";
        return $"Paused: {reason} · {ends}";
    }

    private static string AfterColon(string reason)
    {
        var at = reason.IndexOf(": ", StringComparison.Ordinal);
        return at >= 0 && at < reason.Length - 2 ? reason[(at + 2)..] : reason;
    }

    private static string Short(string text)
    {
        var line = text.Trim().Split('\n')[0].Trim();
        return line.Length <= QuestionLength ? line : line[..(QuestionLength - 1)].TrimEnd() + "…";
    }

    [GeneratedRegex(@"^waits for task (\S+) \(depends-on\)")]
    private static partial Regex DependsOnSlot();

    [GeneratedRegex(@"^shares files with task (\S+)(?: \(([^)]*)\))?")]
    private static partial Regex SharesFiles();

}
