using System.Globalization;
using System.Text;
using AnswerVerdict = Autopilot.Core.Pool.MasterAnswering.AnswerVerdict;
using Autopilot.Core.Config;
using Autopilot.Core.Evals;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;
using Autopilot.Core.Triage;

namespace Autopilot.Core.Pool;

/// <summary>
/// Runs the pool. Up to <c>pool.concurrency</c> agents work at once; tasks whose write paths overlap, or that
/// wait for another task, are started one after the other. It stops on an infrastructure error (Claude Code
/// signed out, a usage limit, a program that cannot start): every later item would fail the same way. Items
/// that were tried leave the pool; items not reached and the item that hit the error stay. Takes the project's
/// run lock first and one lock per task.
/// In unattended mode the pool master answers needs-human questions and classifies failures; what it must
/// not decide is parked for a person and the pool goes on.
/// </summary>
public sealed partial class PoolRunner(
    PoolService pool,
    RunStore runs,
    ProjectRunLock runLock,
    string projectKey,
    Func<string, CancellationToken, Task<ImplementResult>> implement,
    PoolRunOptions? options = null)
{
    public const string ReportFileName = "POOL-REPORT.md";

    /// <summary>A pool pause that only says the budget is used up. It starts the pause reason the Pool page shows.</summary>
    public const string BudgetPausePrefix = "Budget used up";

    /// <summary>ADR 0309: the end of a report whose unattended pool paused itself for a fixed time and ended; the pool does not wait inside the run.</summary>
    public const string NothingRestartsText = "Nothing will start the pool again after this pause unless a schedule or a person does.";

    private const string StaleRetriageKind = "stale-retriage";

    // How often one pass over a task triages it again because the branch moved while the triage ran.
    private const int MaxMovedBranchRetriages = 3;
    private const string SetupRefusalPrefix = "setup warning:";
    private const string PersonPauseNowStop = "The pool is paused by a person. The running tasks were stopped and their work is saved.";
    private const string PersonPauseStop = "The pool is paused by a person. No new task starts; tasks already started finish.";

    private readonly PoolRunOptions _options = options ?? new PoolRunOptions();

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _attempts = new(StringComparer.Ordinal);
    // ADR 0070: when each task last met a host failure, and how often the pool paused for one task alone.
    private readonly Dictionary<string, DateTimeOffset> _hostFailures = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _hostPauses = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _signInRetries = new(StringComparer.Ordinal);

    /// <summary>
    /// Writes the stage of a running task's slot (see <see cref="PoolStages"/>) with the task's current attempt.
    /// The implement step calls it for the reviewer rounds and the gate; the runner itself writes triage,
    /// implementer and merging. A failing state write never stops the task.
    /// </summary>
    public void ReportStage(string workItemId, string stage)
    {
        try
        {
            int? attempt = _attempts.TryGetValue(workItemId, out var number) ? number : null;
            _options.State?.SetStage(workItemId, stage, attempt, _options.Clock.GetUtcNow());
            MoveTaskRun(workItemId, stage);
            NoteGate(workItemId, stage);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The stage is shown to people only; a failed state write must not stop the task.
        }
    }

    // pool.maxTasksInFlight (ADR 0272): agent slots count agent steps only. A task in the gate holds no slot; any other stage takes it back.
    internal GateSlotLedger GateSlots { get; } = new();

    private void NoteGate(string workItemId, string stage)
    {
        if (stage == PoolStages.Approve)
        {
            if (_options.Config().MaxTasksInFlight > 0 && GateSlots.Enter(workItemId))
            {
                _options.State?.SetSlotDetail(workItemId, PoolSlot.GateDetail);
            }
        }
        else
        {
            GateSlots.Leave(workItemId);
        }
    }

    /// <summary>
    /// Waits until the pool gives a task that is in the gate a slot again, for the agent step of a fix round. Such a task is served
    /// before any new task. Returns at once for a task that holds its slot.
    /// </summary>
    public Task ResumeSlotAsync(string workItemId, CancellationToken ct) => GateSlots.WantSlotAsync(workItemId, ct);

    /// <summary>Writes the command the gate of a running task executes now; null when it ended. A failing state write never stops the task.</summary>
    public void ReportStep(string workItemId, Facts.GateStepNote? step)
    {
        try
        {
            _options.State?.SetStep(workItemId, step);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The gate command is shown to people only; a failed state write must not stop the task.
        }
    }

    /// <summary>The id of the pool run in progress (or the last one). Steps of task runs are stored under it.</summary>
    public string? CurrentRunId { get; private set; }

    // Paused: the task just put the pool into an infrastructure or budget pause. The loop learns it from the outcome, not from
    // the stored pause, which a person may already have removed by the time the loop reads the outcome.
    // Why a dependency holds a task back. Root: the task is parked behind that root (left for a person).
    // ParkedRoot: it waits for a parked root the re-check may still put back.
    private readonly record struct DependencyHold(string Text, string? Root, bool ParkedRoot, bool Unmerged = false);

    internal sealed record Processed(string Bucket, ImplementResult? Result, string? StopBecause, bool Keep, string? Message = null, bool Paused = false, bool Unmerged = false);

    internal const string BucketDone = "done";
    internal const string BucketReport = "report-ready";
    internal const string BucketRejected = "rejected";
    internal const string BucketNeedsHuman = "needs-human";
    internal const string BucketParked = "parked";

    /// <summary>How often the master is asked about one task signal when it has no room or gives no answer.</summary>
    private const int MaxSignalTries = 3;
    internal const string BucketStopped = "stopped";
    internal const string BucketSkipped = "skipped";
    // The master's decision limit holds the task; it stays queued and waits for the window, it is not parked.
    internal const string BucketHeld = "held";

    /// <param name="limit">At most this many items are tried; the rest are listed as not reached.</param>
    /// <param name="reportFolder">Where <c>POOL-REPORT.md</c> is written (the project's workspace folder).</param>
    internal static bool IsDatabaseBusy(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException!)
        {
            if (e is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 5 or 6 })
            {
                return true;
            }

            if (e.InnerException is null)
            {
                break;
            }
        }

        return false;
    }

    /// <summary>The store (or service) class that was running when the database was busy, from the stack trace.</summary>
    internal static string StoreNameOf(Exception ex)
    {
        var trace = ex.ToString();
        var match = System.Text.RegularExpressions.Regex.Match(trace, @"Autopilot\.Core\.(?:\w+\.)*(\w*(?:Store|Service|Index)|LocalTaskService)\b[^\s(]*\.");
        return match.Success ? match.Groups[1].Value : "the workspace database";
    }

    public async Task<PoolRunResult> RunAsync(int? limit, string reportFolder, CancellationToken ct)
    {
        if (limit is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), "The limit must be greater than 0.");
        }

        return await new RunContext(this, pool, runs, runLock, projectKey, limit, reportFolder, ct).RunAsync().ConfigureAwait(false);
    }

    private Processed Integrated(ImplementResult result, IntegrationResult? merged)
    {
        if (merged is null || merged.Merged)
        {
            // Issue 726: no merge by the pool (IntegrateAsync gave null): the result is published and waits for a person to merge it.
            return new Processed(BucketDone, result, null, false, merged?.Message,
                Unmerged: merged is null && _options.Tasks is not null && result.BranchName is not null);
        }

        var code = ParkCodes.ForText(merged.Message, ParkCode.Interrupted);
        _options.State?.Park(result.WorkItemId, null, merged.Message, _options.Clock.GetUtcNow(), code);
        if (code is ParkCode.MergeUndone or ParkCode.MergeUndoneInfrastructure or ParkCode.MergeUndoneNotReady)
        {
            // A regression link only; the park and the re-check are not changed by it.
            _options.State?.RecordRegression(result.WorkItemId, merged.Message.StartsWith(IntegrationService.VerifyFailedPrefix, StringComparison.Ordinal)
                ? Runs.RegressionKinds.VerifyFailed
                : Runs.RegressionKinds.MergeUndone);
        }

        return new Processed(BucketParked, result, null, false, merged.Message);
    }

    // The rules of answering a question are in MasterAnswering, which the review of Inbox questions outside the pool uses too.
    private MasterAnswering? _answering;

    private MasterAnswering Answering => _answering ??= new MasterAnswering(_options);

    private Task<AnswerVerdict> AnswerAsync(
        string id, PoolTaskInfo? info, string question, IReadOnlyList<string> options, int? recommended, IPoolMaster master, PoolConfig config,
        Func<string?, string, string?> reserve, List<PoolDecision> decisions, PoolDecisionLimit decisionLimit, IPoolTasks tasks, CancellationToken ct) =>
        Answering.AnswerAsync(id, info, question, options, recommended, master, config, reserve, decisions, decisionLimit, tasks, ct);

    private async Task<FailureVerdict> ClassifyAsync(string id, ImplementResult result, IPoolMaster master, PoolConfig config, Func<string?, string, string?> reserve, CancellationToken ct)
    {
        if (reserve(id, "master") is { } problem)
        {
            return new FailureVerdict(FailureKind.Budget, string.Empty, problem, null);
        }

        var info = _options.Tasks is { } tasks ? await tasks.DescribeAsync(id, ct).ConfigureAwait(false) : null;
        var failure = new FailureInfo(id, info?.Title ?? id, result.Outcome.ToString(), result.Message, Excerpt(result.Message));
        var verdict = await master.ClassifyFailureAsync(failure, ct).ConfigureAwait(false);

        // A master run that gave no answer is asked again after a pause; the task's retries are not touched.
        for (var retry = 0; verdict.Kind == FailureKind.Helper && retry < config.OnFailure.PolicyFor(StepFailureKind.HelperFailure).Retries; retry++)
        {
            await WaitAsync(FreeWait(StepFailureKind.HelperFailure, retry), ct).ConfigureAwait(false);
            if (reserve(id, "master") is { } again)
            {
                return new FailureVerdict(FailureKind.Budget, string.Empty, again, null);
            }

            verdict = await master.ClassifyFailureAsync(failure, ct).ConfigureAwait(false);
        }

        if (verdict.Kind is not (FailureKind.Helper or FailureKind.Budget))
        {
            _options.State?.ClearHelperPauses(id);
        }

        return verdict;
    }

    private static bool IsInfrastructure(string? failure) => MasterAnswering.IsInfrastructure(failure);

    private PoolDecision Store(string id, string kind, string question, string answer, string reason, string? category, bool selfAnsweredForHuman = false,
        string? chosenOption = null, IReadOnlyList<string>? options = null, long? carriedFrom = null) =>
        Answering.Store(id, kind, question, answer, reason, category, selfAnsweredForHuman, chosenOption, options, carriedFrom);

    // The earlier decision a new question repeats by the meaning of its options; the stored ones, else this run's.
    private TriageRepeat.Carry? CarryOver(string id, string question, IReadOnlyList<string> options) => Answering.CarryOver(id, question, options);

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
