using System.Text.RegularExpressions;

namespace Autopilot.Core.Pool;

/// <summary>Whom a waiting task waits for (#523). Only <see cref="You"/> needs a person.</summary>
public enum PoolWaitGroup
{
    /// <summary>A question for a person, an owner-only category, retries used up or a gate finding a person must judge.</summary>
    You,

    /// <summary>Depends on a task that has not merged, or that failed or is parked.</summary>
    OtherTask,

    /// <summary>Queued, or shares a hot file with a running task.</summary>
    Slot,

    /// <summary>The master decision limit, a pause or a triage running elsewhere: it resumes by itself.</summary>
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
}

/// <summary>Why one task waits: its group, a reason code, the task it waits for (if any) and a short text.</summary>
public sealed record PoolWaitReason(string TaskId, PoolWaitGroup Group, string Code, string? WaitsFor, string Text);

/// <summary>How many waiting tasks are in each group.</summary>
public sealed record PoolWaitCounts(int You, int OtherTask, int Slot, int Pool);

/// <summary>
/// The one place that says whom a parked or waiting task waits for (#523). The Pool page, its stepper counts and the
/// Inbox read it, so "Waiting for you" counts only what needs a person. Pure: no I/O.
/// </summary>
public static partial class PoolWaiting
{
    /// <summary>Categories a person always decides (pool.alwaysAsk can name them).</summary>
    public static readonly IReadOnlySet<string> OwnerOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "contracts", "stored-data", "rules", "settings", "secrets", "paid",
    };

    private const int QuestionLength = 80;

    /// <param name="id">The task.</param>
    /// <param name="readiness">The queue's readiness word: ready, needs an answer, not triaged, waits for &lt;id&gt;, parked.</param>
    /// <param name="parked">The parked record when the task is parked.</param>
    /// <param name="slot">The pool slot of the task when it has one in state "waiting".</param>
    /// <param name="pause">The pool's current pause, if any.</param>
    /// <param name="masterAnswers">True when the pool master answers triage questions (unattended with the master on).</param>
    /// <param name="agentFailure">The reason the agent of this task ended in an error in the last run, if it did.</param>
    public static PoolWaitReason Classify(string id, string? readiness, ParkedTask? parked, PoolSlot? slot, PoolPause? pause, bool masterAnswers, string? agentFailure = null, TimeZoneInfo? zone = null)
    {
        if (parked is not null)
        {
            return OfParked(id, parked);
        }

        if (agentFailure is not null)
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

        if (word == "needs an answer")
        {
            return masterAnswers
                ? new(id, PoolWaitGroup.Slot, PoolWaitCodes.MasterAnswers, null, "the pool master answers its question when its turn comes")
                : new(id, PoolWaitGroup.You, PoolWaitCodes.Question, null, "your answer needed: triage asked a question");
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
        // What the re-check says about a park comes first: the older words behind it must not decide the text.
        if (reason.StartsWith(ParkTexts.BlockedPrefix, StringComparison.Ordinal))
        {
            var end = reason.IndexOf(". Allow it", StringComparison.Ordinal);
            var what = end < 0 ? reason : "agents cannot " + reason[ParkTexts.BlockedPrefix.Length..end];
            return new(id, PoolWaitGroup.You, PoolWaitCodes.BlockedFiles, null, Short(what) + ": allow it or edit it yourself");
        }

        if (reason.StartsWith(ParkTexts.StaysPrefix, StringComparison.Ordinal))
        {
            return new(id, PoolWaitGroup.You, PoolWaitCodes.Parked, null, "stays for you: " + Short(reason[ParkTexts.StaysPrefix.Length..]));
        }

        if (reason.StartsWith(ParkTexts.AlreadyDonePrefix, StringComparison.Ordinal))
        {
            return new(id, PoolWaitGroup.You, PoolWaitCodes.AlreadyDone, null, "already done? check the evidence, then close it");
        }

        if (DependencyFailedPark().Match(reason) is { Success: true } failed)
        {
            var other = failed.Groups[1].Value;
            return new(id, PoolWaitGroup.OtherTask, PoolWaitCodes.DependencyFailed, other, $"waits for #{other}, which did not finish");
        }

        if (reason.StartsWith("The master already made", StringComparison.Ordinal))
        {
            return new(id, PoolWaitGroup.Pool, PoolWaitCodes.DecisionLimit, null, "held: the pool master reached its decision limit for this run");
        }

        if (reason.StartsWith("Waiting: the triage of this task is running", StringComparison.Ordinal))
        {
            return new(id, PoolWaitGroup.Pool, PoolWaitCodes.TriageElsewhere, null, "held: its triage runs in another process");
        }

        if (parked.Category is { } category && OwnerOnly.Contains(category))
        {
            return new(id, PoolWaitGroup.You, PoolWaitCodes.OwnerOnly, null, "parked: " + category);
        }

        if (reason.Contains("retries are used up", StringComparison.OrdinalIgnoreCase))
        {
            return new(id, PoolWaitGroup.You, PoolWaitCodes.RetriesUsed, null, "failed and the retries are used up");
        }

        if (reason.Contains("merge was undone", StringComparison.OrdinalIgnoreCase) || reason.Contains("gate rejected", StringComparison.OrdinalIgnoreCase))
        {
            return new(id, PoolWaitGroup.You, PoolWaitCodes.GateFinding, null, "a gate finding for you to judge");
        }

        if (reason.Contains("dependency cycle", StringComparison.OrdinalIgnoreCase))
        {
            return new(id, PoolWaitGroup.You, PoolWaitCodes.DependencyCycle, null, "its dependencies form a cycle");
        }

        if (reason.Contains("answer given in Autopilot mode was undone", StringComparison.OrdinalIgnoreCase))
        {
            return new(id, PoolWaitGroup.You, PoolWaitCodes.AnswerUndone, null, "your answer needed: the Autopilot answer was undone");
        }

        if (reason.Contains("needs-human", StringComparison.OrdinalIgnoreCase) || reason.Contains("not ready", StringComparison.OrdinalIgnoreCase)
            || reason.Contains("could not be triaged", StringComparison.OrdinalIgnoreCase))
        {
            return new(id, PoolWaitGroup.You, PoolWaitCodes.Question, null, "your answer needed: " + Short(AfterColon(reason)));
        }

        return new(id, PoolWaitGroup.You, PoolWaitCodes.Parked, null, "parked: " + Short(reason));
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

    [GeneratedRegex(@"depends on a task that did not finish \(task (\S+) ")]
    private static partial Regex DependencyFailedPark();
}
