using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;

namespace Autopilot.Core.Pool;

/// <summary>
/// Autopilot mode: the pool master looks at the parked tasks again (after a merge into the integration branch and
/// at each self-check) and puts back a task whose cause is gone. It is plain code over the park reason and the
/// pool's facts; only the triage of a task it puts back is an agent run, counted against the same budget.
/// <list type="bullet">
/// <item>Not ready, or waiting for a task: a depends-on task or a task named in the reason merged since the park,
/// so the task is triaged again and goes back to the pool.</item>
/// <item>An infrastructure error (worktree setup, git lock, usage limit): put back once, after the pool pause has ended.</item>
/// <item>Everything else (stayHuman and always-ask categories, secrets, paid work, a master that was unsure, a
/// defect in Autopilot, used-up retries) stays for a person.</item>
/// </list>
/// Each put-back is a <see cref="DecisionKinds.PutBack"/> decision, and a task is put back at most
/// <see cref="MaxPutBacksPerDay"/> times in one (local) day.
/// </summary>
public sealed partial class PoolParkedRecheck(
    PoolStateStore state,
    PoolService pool,
    IPoolTasks tasks,
    Func<PoolConfig> config,
    TimeProvider clock)
{
    /// <summary>A task is put back at most this many times in one day.</summary>
    public const int MaxPutBacksPerDay = 2;

    /// <summary>The answer of a put-back after a dependency merged.</summary>
    public const string DependencyAnswer = "Put back and triaged again: the task it waited for has merged.";

    /// <summary>The answer of a put-back after an infrastructure error.</summary>
    public const string InfrastructureAnswer = "Put back once: the infrastructure error is over and the pool is not paused.";

    private readonly SemaphoreSlim _gate = new(1, 1);

    // Park reasons that mean a person must decide, whatever else the reason says.
    private static readonly string[] StayMarkers =
    [
        "did not decide",
        "irreversible",
        "always left to a person",
        "a person decides",
        "gave no answer",
        "defect in Autopilot",
        "retries are used up",
        "decisions in this run",
    ];

    /// <summary>
    /// How long an infrastructure park waits before its one extra try when no pool pause came with it.
    /// </summary>
    public static readonly TimeSpan MinInfrastructureWait = TimeSpan.FromMinutes(30);

    // Only the messages of a failed worktree setup or a held lock: a reason that merely mentions the worktree (an
    // integration merge conflict, for example) is not an infrastructure error.
    private static readonly string[] InfrastructureMarkers =
    [
        "creating worktree",
        "worktree add",
        "could not create the worktree",
        "could not set up the worktree",
        "worktree setup failed",
        "could not create work tree",
        "worktree is locked",
        "is already checked out",
        "in use by another process",
        "index.lock",
        ".lock': file exists",
        "git lock",
        "usage limit",
    ];

    private static readonly string[] NotReadyMarkers =
    [
        "not ready",
        "could not be triaged",
        "needs-human",
        "waiting",
        "waits for",
        "wait for",
        "depends on",
        "dependency",
    ];

    /// <summary>Why a parked task may come back, or null when it stays for a person.</summary>
    public enum Cause
    {
        NotReady,
        Infrastructure,
    }

    /// <summary>
    /// What kind of park this is, from its category and reason. Null when the task stays for a person.
    /// <paramref name="stayHuman"/> and <paramref name="alwaysAsk"/> are the categories a person decides.
    /// </summary>
    public static Cause? Classify(ParkedTask parked, IReadOnlyList<string> stayHuman, IReadOnlyList<string> alwaysAsk)
    {
        ArgumentNullException.ThrowIfNull(parked);
        if (parked.Category is { } category && !string.Equals(category, PoolCategories.Other, StringComparison.OrdinalIgnoreCase)
            && (stayHuman.Contains(category, StringComparer.OrdinalIgnoreCase) || alwaysAsk.Contains(category, StringComparer.OrdinalIgnoreCase)))
        {
            return null;
        }

        var reason = parked.Reason;
        if (StayMarkers.Any(m => reason.Contains(m, StringComparison.OrdinalIgnoreCase))
            || MasterGuard.SafetyNet(reason, [], PoolCategories.All) is not null)
        {
            return null;
        }

        if (InfrastructureErrors.Classify(reason) is not null || InfrastructureMarkers.Any(m => reason.Contains(m, StringComparison.OrdinalIgnoreCase)))
        {
            return Cause.Infrastructure;
        }

        return NotReadyMarkers.Any(m => reason.Contains(m, StringComparison.OrdinalIgnoreCase)) ? Cause.NotReady : null;
    }

    /// <summary>Task ids a park reason names: "task 565", "tasks 12 and 13", "#565".</summary>
    public static IReadOnlyList<string> NamedTasks(string reason)
    {
        var ids = new List<string>();
        foreach (Match match in NamedTask().Matches(reason ?? string.Empty))
        {
            foreach (Capture capture in match.Groups["id"].Captures)
            {
                if (!ids.Contains(capture.Value, StringComparer.Ordinal))
                {
                    ids.Add(capture.Value);
                }
            }
        }

        return ids;
    }

    /// <summary>
    /// Looks at the parked tasks one at a time and puts back the ones whose cause is gone. Does nothing unless
    /// Autopilot mode answers questions. <paramref name="mergedSince"/> tells whether a task merged after a time;
    /// <paramref name="reserve"/> counts an agent run against the budget (null when allowed, else why not);
    /// <paramref name="nextDecision"/> counts a decision against <c>pool.master.maxDecisionsPerRun</c>.
    /// <paramref name="putBack"/>, when given, hears of each put-back at once, just before the task is added to the pool.
    /// Returns the decisions made, in order; their tasks are back in the pool.
    /// </summary>
    public async Task<IReadOnlyList<PoolDecision>> RunAsync(
        Func<string, DateTimeOffset, bool> mergedSince,
        Func<string?, string, string?> reserve,
        Func<int> nextDecision,
        CancellationToken ct,
        Action<PoolDecision>? putBack = null)
    {
        ArgumentNullException.ThrowIfNull(mergedSince);
        ArgumentNullException.ThrowIfNull(reserve);
        ArgumentNullException.ThrowIfNull(nextDecision);
        var settings = config();
        var resolved = PoolSettingsResolver.Resolve(settings, state.Override(), state.AutopilotMode());
        if (resolved.AnswerHumanQuestions?.Value != true)
        {
            return [];
        }

        IReadOnlyList<string> stayHuman = resolved.StayHuman?.Value ?? settings.Master.StayHuman;
        var made = new List<PoolDecision>();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var parked in state.Parked())
            {
                ct.ThrowIfCancellationRequested();
                if (Classify(parked, stayHuman, settings.AlwaysAsk) is not { } cause || PutBacksToday(parked.WorkItemId) >= MaxPutBacksPerDay)
                {
                    continue;
                }

                string? why = cause switch
                {
                    Cause.Infrastructure => InfrastructureGone(parked),
                    _ => await DependencyGoneAsync(parked, mergedSince, ct).ConfigureAwait(false),
                };
                if (why is null)
                {
                    continue;
                }

                if (nextDecision() > settings.Master.MaxDecisionsPerRun)
                {
                    break;
                }

                if (cause == Cause.NotReady)
                {
                    if (reserve(parked.WorkItemId, "triage") is not null)
                    {
                        break;
                    }

                    try
                    {
                        await tasks.RetriageAsync(parked.WorkItemId, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // The task's own run triages it and reports what is wrong.
                    }
                }

                state.Unpark(parked.WorkItemId);
                var answer = cause == Cause.Infrastructure ? InfrastructureAnswer : DependencyAnswer;
                var decision = state.AddDecision(parked.WorkItemId, DecisionKinds.PutBack, "Parked: " + parked.Reason, answer, why, null, clock.GetUtcNow());
                made.Add(decision);

                // The caller hears of the put-back before the task is in the queue, so it never sees the task run first.
                putBack?.Invoke(decision);
                pool.Add(parked.WorkItemId);
            }
        }
        finally
        {
            _gate.Release();
        }

        return made;
    }

    private int PutBacksToday(string id)
    {
        var zone = clock.LocalTimeZone;
        var today = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).Date;
        return state.Decisions().Count(d => d.Kind == DecisionKinds.PutBack && d.WorkItemId == id && TimeZoneInfo.ConvertTime(d.CreatedAt, zone).Date == today);
    }

    private string? InfrastructureGone(ParkedTask parked)
    {
        var now = clock.GetUtcNow();
        var pause = state.CurrentPause();
        if (pause is not null && (PoolStateStore.IsPersonPause(pause) || pause.RetryAt is null || pause.RetryAt > now))
        {
            return null;
        }

        // The pause the park came with has ended; without one (a lock never pauses the pool) wait a while first, so
        // the one extra try is not spent while the cause is still there.
        var pauseEnded = pause?.RetryAt is { } retryAt && retryAt >= parked.ParkedAt;
        if (!pauseEnded && now - parked.ParkedAt < MinInfrastructureWait)
        {
            return null;
        }

        // Once: a task that was already put back after an infrastructure error waits for a person the next time.
        if (state.Decisions().Any(d => d.Kind == DecisionKinds.PutBack && d.WorkItemId == parked.WorkItemId && d.Answer == InfrastructureAnswer))
        {
            return null;
        }

        return $"It was parked for an infrastructure error ({Short(parked.Reason)}); the pool is not paused any more, so it gets one more try.";
    }

    private async Task<string?> DependencyGoneAsync(ParkedTask parked, Func<string, DateTimeOffset, bool> mergedSince, CancellationToken ct)
    {
        IReadOnlyList<string> dependsOn;
        try
        {
            dependsOn = (await tasks.DescribeAsync(parked.WorkItemId, ct).ConfigureAwait(false))?.DependsOn ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            dependsOn = [];
        }

        var merged = dependsOn.Concat(NamedTasks(parked.Reason))
            .Where(id => !string.Equals(id, parked.WorkItemId, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Where(id => mergedSince(id, parked.ParkedAt))
            .ToList();
        if (merged.Count == 0)
        {
            return null;
        }

        var named = merged.Count == 1 ? $"task {merged[0]} has" : $"tasks {string.Join(", ", merged)} have";
        return $"It was parked as not ready or waiting ({Short(parked.Reason)}); {named} merged since, so it is triaged again.";
    }

    private static string Short(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= 200 ? line : line[..200] + "...";
    }

    [GeneratedRegex(@"(?:\btasks?\s+#?(?<id>\d+)(?:(?:\s*,\s*|\s+and\s+)#?(?<id>\d+))*)|(?:#(?<id>\d+)\b)", RegexOptions.IgnoreCase)]
    private static partial Regex NamedTask();
}
