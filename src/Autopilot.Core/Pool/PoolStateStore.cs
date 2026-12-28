using System.Text.Json;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Pool;

public static class DecisionKinds
{
    public const string Answer = "answer";
    public const string Failure = "failure";

    /// <summary>Autopilot mode put a parked task back because its cause is gone (see <see cref="PoolParkedRecheck"/>).</summary>
    public const string PutBack = "put-back";

    /// <summary>The final outcome of a task whose budget is used up (see <see cref="TaskBudgetEnd"/>).</summary>
    public const string BudgetEnd = "budget-end";

    /// <summary>What the master did about a task signal of the self-check (see <see cref="TaskSignalActor"/>).</summary>
    public const string Signal = "task-signal";

    /// <summary>The master's answer to "Should this process improvement go into the pool?" (see <see cref="ProcessImprovementReview"/>).</summary>
    public const string ProcessImprovement = "process-improvement";

    /// <summary>The master closed or kept a task after the weekly check (see <see cref="WeeklyCheckReview"/>).</summary>
    public const string WeeklyCheck = "weekly-check";

    /// <summary>The master added a <c>depends-on:N</c> label to a task of a group run in Autopilot mode (see <see cref="LinkPlanService"/>).</summary>
    public const string DependsOn = "depends-on";

    /// <summary>The master decided whether an agent-ready task of the GitHub intake goes into the pool (see <see cref="IntakePoolReview"/>).</summary>
    public const string IntakeEntry = "intake-entry";

    /// <summary>The master closed a task whose work is already in the base branch, with the proof (see <see cref="AlreadyDoneClose"/>).</summary>
    public const string AlreadyDone = "already-done";

    /// <summary>The master decided the design choice of a task labelled <c>person</c> and took the label off (ADR 0207).</summary>
    public const string PersonTask = "person-task";
}

/// <summary>One thing the pool master decided: the task, the question, the answer and why.</summary>
public sealed record PoolDecision(
    long Id,
    string WorkItemId,
    string Kind,
    string Question,
    string Answer,
    string Reason,
    string? Category,
    DateTimeOffset CreatedAt,
    DateTimeOffset? RevertedAt,
    bool SelfAnsweredForHuman = false,
    string? ChosenOption = null,
    IReadOnlyList<string>? Options = null,
    long? CarriedFrom = null,
    bool OutsidePool = false);

/// <summary>Why a task was not active (task 817). None of this time counts against its hours.</summary>
public static class TaskWaitKinds
{
    public const string Gate = "gate";
    public const string Parked = "parked";
    public const string Queued = "queued";

    /// <summary>The master's decision window holds the task.</summary>
    public const string Held = "held";
    public const string UsageLimit = "usage-limit";
}

/// <summary>A task the pool left for a person.</summary>
public sealed record ParkedTask(string WorkItemId, string? Category, string Reason, DateTimeOffset ParkedAt, string? Code = null);

/// <summary>
/// What the re-check remembers about a parked task until a person puts it back. <paramref name="ExtraAttemptUsed"/>:
/// it had its one automatic attempt after used-up retries. <paramref name="Held"/>: a person undid a put-back, so the
/// pool leaves it. <paramref name="ReviewedParkedAt"/>: the park the master has looked at. <paramref name="Blocked"/>:
/// the files the agents could not write. <paramref name="DoneProven"/>: for "already done", whether all of it was
/// proven; null when it was not checked.
/// </summary>
public sealed record ParkReviewState(bool ExtraAttemptUsed, bool Held, DateTimeOffset? ReviewedParkedAt, IReadOnlyList<string> Blocked, bool? DoneProven)
{
    public static ParkReviewState None { get; } = new(false, false, null, [], null);
}

/// <summary>
/// How a task stood before the final outcome of its used-up budget (task 748): the outcome, the task text before a
/// rewrite, the subtasks a split created and its counted failures.
/// </summary>
public sealed record BudgetEndUndo(string Outcome, string? Title, string? Body, IReadOnlyList<string> Created, int Failures);

/// <summary>How a task stood before a put-back: its park, its counted failures and the note the put-back added.</summary>
public sealed record PutBackUndo(string? Category, string Reason, int Failures, string? Note, string? Code = null);

/// <summary>The stage words a running slot carries. A review stage reads "review round N".</summary>
public static class PoolStages
{
    public const string Triage = "triage";
    public const string Build = "build";
    public const string Approve = "approve";
    public const string Research = "research";

    /// <summary>The research agent has answered; its proposals become tasks in the feature's group.</summary>
    public const string ResearchProposals = "research, adding proposals";
    public const string Spec = "spec";

    /// <summary>The read-only investigation of a task that is a question (ADR 0133).</summary>
    public const string Investigate = "investigate";
    public const string MergeWait = "waiting to merge";
    public const string Merging = "merging";

    public static string Review(int round) => $"review round {round}";

    /// <summary>The builder working on one slice of a slice plan: "build, slice 2 of 4: title".</summary>
    public static string Slice(string label) => $"{Build}, {label}";
}

/// <summary>A task the running pool works on ("running") or holds back ("waiting", with the reason).</summary>
public sealed record PoolSlot(string WorkItemId, string State, string? Detail, DateTimeOffset Since, string? Stage = null, int? Attempt = null, DateTimeOffset? StageSince = null, Facts.GateStepNote? Step = null)
{
    /// <summary>The detail of a running task that is in the merge gate and holds no slot (<c>pool.maxTasksInFlight</c>, ADR 0272).</summary>
    public const string GateDetail = "in the gate, no slot";

    /// <summary>The task runs, but it is in the gate and holds no slot.</summary>
    public bool InGate => State == "running" && Detail == GateDetail;
}

public sealed record PoolPause(string Reason, DateTimeOffset? RetryAt, DateTimeOffset CreatedAt)
{
    /// <summary>"Pause now": the running tasks are stopped too.</summary>
    public bool StopsRunning => PoolStateStore.StopsRunningTasks(this);

    /// <summary>A start is installed in the operating system's scheduler for the end of this pause. Filled in for the UI.</summary>
    public bool RestartScheduled { get; init; }

    /// <summary>The pause is about the Claude Code account (usage limit, sign-in): the UI offers to sign in with another account.</summary>
    public bool AccountProblem => Evals.InfrastructureErrors.IsAccountProblem(Reason);

    /// <summary>The pause is a usage limit of the account: it ends at <see cref="RetryAt"/>. A sign-in error needs a person.</summary>
    public bool IsUsageLimit => string.Equals(Reason, Evals.UsageLimit.Reason, StringComparison.Ordinal);

    /// <summary>How long a pause lasts, as the pool events and the report name it: "until 19:00, 97 minutes".</summary>
    public static string Length(DateTimeOffset retryAt, DateTimeOffset from, TimeZoneInfo zone)
    {
        var minutes = Math.Max(0, (int)Math.Ceiling((retryAt - from).TotalMinutes));
        return $"until {ResetTime(retryAt, zone)}, {minutes} minute{(minutes == 1 ? string.Empty : "s")}";
    }

    /// <summary>The reset time as HH:mm in <paramref name="zone"/>.</summary>
    public static string ResetTime(DateTimeOffset retryAt, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(retryAt, zone).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>
/// What the unattended pool remembers in the workspace database: the master's decisions, parked tasks,
/// who is running or waiting, the pause, and the agent runs counted against the budget.
/// </summary>
public sealed class PoolStateStore(Workspace.Workspace workspace, string projectKey)
{
    /// <summary>The review of Inbox questions outside the pool (#843): its lock, progress, notes and saved verdicts.</summary>
    public MasterReviewStore Review(Func<int, bool>? isProcessAlive = null) => new(workspace, projectKey, isProcessAlive);

    // ---------- decisions ----------

    // The table only allows the kinds 'answer' and 'failure' (migration 006), and a new migration would stop older
    // binaries from opening the workspace. A put-back is stored as 'failure' with this category and read back as its own kind.
    private const string PutBackMarker = "@put-back";

    // A final outcome of a used-up budget (task 748) is stored the same way, as 'failure' with this category.
    private const string BudgetEndMarker = "@budget-end";

    // A decision about a task signal (ADR 0054) is stored the same way.
    private const string SignalMarker = "@task-signal";

    // A process-improvement decision is stored the same way.
    private const string ProcessImprovementMarker = "@process-improvement";

    private const string WeeklyCheckMarker = "@weekly-check";

    private const string DependsOnMarker = "@depends-on";

    private const string IntakeEntryMarker = "@intake-entry";

    private const string AlreadyDoneMarker = "@already-done";

    private const string PersonTaskMarker = "@person-task";

    public PoolDecision AddDecision(string workItemId, string kind, string question, string answer, string reason, string? category, DateTimeOffset at, bool selfAnsweredForHuman = false,
        string? chosenOption = null, IReadOnlyList<string>? options = null, long? carriedFrom = null, bool outsidePool = false)
    {
        var marker = kind switch
        {
            DecisionKinds.PutBack => PutBackMarker,
            DecisionKinds.BudgetEnd => BudgetEndMarker,
            DecisionKinds.Signal => SignalMarker,
            DecisionKinds.ProcessImprovement => ProcessImprovementMarker,
            DecisionKinds.WeeklyCheck => WeeklyCheckMarker,
            DecisionKinds.DependsOn => DependsOnMarker,
            DecisionKinds.IntakeEntry => IntakeEntryMarker,
            DecisionKinds.AlreadyDone => AlreadyDoneMarker,
            DecisionKinds.PersonTask => PersonTaskMarker,
            _ => null,
        };
        var newId = InWriteTransaction(connection =>
        {
            Db.Execute(connection,
                "INSERT INTO pool_decisions (project_key, work_item_id, kind, question, answer, reason, category, created_at, self_answered_for_human, chosen_option, options_json, carried_from, outside_pool) VALUES ($k, $i, $kind, $q, $a, $r, $c, $t, $s, $co, $oj, $cf, $op)",
                ("$k", projectKey), ("$i", workItemId), ("$kind", marker is not null ? DecisionKinds.Failure : kind), ("$q", question), ("$a", answer), ("$r", reason),
                ("$c", marker ?? category), ("$t", Db.Stamp(at)),
                ("$s", selfAnsweredForHuman ? 1 : null), ("$co", chosenOption), ("$oj", options is { Count: > 0 } ? System.Text.Json.JsonSerializer.Serialize(options) : null),
                ("$cf", carriedFrom), ("$op", outsidePool ? 1 : null));
            using var id = Db.Command(connection, "SELECT last_insert_rowid()");
            return Convert.ToInt64(id.ExecuteScalar());
        });
        if (marker is not null)
        {
            category = null;
        }

        return new PoolDecision(newId, workItemId, kind, question, answer, reason, category, at, null, selfAnsweredForHuman, chosenOption, options, carriedFrom, outsidePool);
    }

    public IReadOnlyList<PoolDecision> Decisions(int? limit = null)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, ReadDecision,
            "SELECT id, work_item_id, kind, question, answer, reason, category, created_at, reverted_at, self_answered_for_human, chosen_option, options_json, carried_from, outside_pool FROM pool_decisions WHERE project_key = $k ORDER BY id DESC" + (limit is { } n ? $" LIMIT {n}" : string.Empty),
            ("$k", projectKey));
    }

    public PoolDecision? Decision(long id)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, ReadDecision,
            "SELECT id, work_item_id, kind, question, answer, reason, category, created_at, reverted_at, self_answered_for_human, chosen_option, options_json, carried_from, outside_pool FROM pool_decisions WHERE project_key = $k AND id = $id",
            ("$k", projectKey), ("$id", id)).FirstOrDefault();
    }

    /// <summary>Marks a decision as undone by a person. False when it does not exist or was already undone.</summary>
    public bool Revert(long id, DateTimeOffset at)
    {
        using var connection = workspace.Open();
        return Db.Execute(connection, "UPDATE pool_decisions SET reverted_at = $t WHERE project_key = $k AND id = $id AND reverted_at IS NULL",
            ("$t", Db.Stamp(at)), ("$k", projectKey), ("$id", id)) > 0;
    }

    /// <summary>How many times a person undid a decision of the master. It feeds the trust levels.</summary>
    public int RevertedCount()
    {
        using var connection = workspace.Open();
        using var command = Db.Command(connection, "SELECT COUNT(*) FROM pool_decisions WHERE project_key = $k AND reverted_at IS NOT NULL", ("$k", projectKey));
        return Convert.ToInt32(command.ExecuteScalar());
    }

    private static PoolDecision ReadDecision(SqliteDataReader r)
    {
        var category = Db.StringOrNull(r, 6);
        var kind = category switch
        {
            PutBackMarker => DecisionKinds.PutBack,
            BudgetEndMarker => DecisionKinds.BudgetEnd,
            SignalMarker => DecisionKinds.Signal,
            ProcessImprovementMarker => DecisionKinds.ProcessImprovement,
            WeeklyCheckMarker => DecisionKinds.WeeklyCheck,
            DependsOnMarker => DecisionKinds.DependsOn,
            IntakeEntryMarker => DecisionKinds.IntakeEntry,
            AlreadyDoneMarker => DecisionKinds.AlreadyDone,
            PersonTaskMarker => DecisionKinds.PersonTask,
            _ => null,
        };
        return new(r.GetInt64(0), r.GetString(1), kind ?? r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), kind is not null ? null : category,
            Db.ParseStamp(r.GetString(7)), Db.ParseStampOrNull(r, 8), !r.IsDBNull(9) && r.GetInt64(9) != 0,
            r.IsDBNull(10) ? null : r.GetString(10), r.IsDBNull(11) ? null : System.Text.Json.JsonSerializer.Deserialize<List<string>>(r.GetString(11)),
            r.IsDBNull(12) ? null : r.GetInt64(12), !r.IsDBNull(13) && r.GetInt64(13) != 0);
    }

    /// <summary>When a person removed the task from the pool (CLI or site); null when no removal is recorded.</summary>
    public DateTimeOffset? PersonRemovedAt(string workItemId) => new PushedHeadStore(workspace, projectKey).PersonRemovedAt(workItemId);

    // ---------- pool-level overrides of the project's settings ----------

    /// <summary>Autopilot mode of the whole workspace; null when it was never switched (see <see cref="PoolSettingsResolver.Resolve"/>).</summary>
    public bool? AutopilotMode() => new WorkspaceSettings(workspace).AutopilotModeValue();

    /// <summary>Stores the plan of the strict overlap mode for the Pool page; null removes it (ADR 0237).</summary>
    public void SavePlan(PoolPlan? plan)
    {
        var settings = new WorkspaceSettings(workspace);
        var name = "pool.plan." + projectKey;
        if (plan is null)
        {
            settings.Remove(name);
        }
        else
        {
            settings.Set(name, JsonSerializer.Serialize(plan));
        }
    }

    /// <summary>The last stored plan, or null when the strict mode has none.</summary>
    public PoolPlan? Plan()
    {
        try
        {
            return new WorkspaceSettings(workspace).Get("pool.plan." + projectKey) is { } json ? JsonSerializer.Deserialize<PoolPlan>(json) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The pool-level override of this project, or null when it has no row.</summary>
    public PoolOverride? Override()
    {
        using var connection = workspace.Open();
        return Db.Query(connection,
            r => new PoolOverride(Bool(r, 0), Int(r, 1), Bool(r, 2), Int(r, 3), Bool(r, 4),
                r.IsDBNull(6) ? null : r.GetString(6).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)),
            "SELECT unattended, concurrency, master_enabled, budget_stop_percent, integration_enabled, answer_human_questions, stay_human FROM pool_overrides WHERE project_key = $k",
            ("$k", projectKey)).FirstOrDefault();
    }

    /// <summary>Stores the override. An override with every field null removes the row.</summary>
    public void SetOverride(PoolOverride value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.IsEmpty)
        {
            ClearOverride();
            return;
        }

        using var connection = workspace.Open();
        Db.Execute(connection,
            "INSERT INTO pool_overrides (project_key, unattended, concurrency, master_enabled, budget_stop_percent, integration_enabled, answer_human_questions, stay_human) VALUES ($k, $u, $c, $m, $b, $i, $a, $s) "
            + "ON CONFLICT(project_key) DO UPDATE SET unattended = $u, concurrency = $c, master_enabled = $m, budget_stop_percent = $b, integration_enabled = $i, answer_human_questions = $a, stay_human = $s",
            ("$k", projectKey), ("$u", value.Unattended), ("$c", value.Concurrency), ("$m", value.MasterEnabled), ("$b", value.BudgetStopPercent), ("$i", value.IntegrationEnabled),
            ("$a", null), ("$s", value.StayHuman is null ? null : string.Join(',', value.StayHuman)));
    }

    public void ClearOverride()
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "DELETE FROM pool_overrides WHERE project_key = $k", ("$k", projectKey));
    }

    private static bool? Bool(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i) != 0;

    private static int? Int(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt32(i);

    // ---------- notes for the next attempt ----------

    /// <summary>Keeps a note for the next attempt at a task whose text lives in a tracker.</summary>
    public void AddNote(string workItemId, string note, DateTimeOffset at)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "INSERT INTO pool_task_notes (project_key, work_item_id, note, created_at) VALUES ($k, $i, $n, $t)",
            ("$k", projectKey), ("$i", workItemId), ("$n", note), ("$t", Db.Stamp(at)));
    }

    /// <summary>The notes kept for a task, oldest first.</summary>
    public IReadOnlyList<string> Notes(string workItemId)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetString(0),
            "SELECT note FROM pool_task_notes WHERE project_key = $k AND work_item_id = $i ORDER BY id", ("$k", projectKey), ("$i", workItemId));
    }

    /// <summary>
    /// The start of a note that is an answer of the pool master to a triage question (<c>MasterGuard.AnswerLine</c> writes
    /// it). The other notes (a failed carry, a self-check, a retry hint) are not answers. Notes have no kind column, so an
    /// answer is recognised by this start, which also holds for notes written before this was used.
    /// </summary>
    public const string AnswerNotePrefix = "Answer:";

    /// <summary>When the answers kept for a task as notes were written, oldest first.</summary>
    public IReadOnlyList<DateTimeOffset> AnswerNoteTimes(string workItemId)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => (Note: r.GetString(0), At: Db.ParseStamp(r.GetString(1))),
                "SELECT note, created_at FROM pool_task_notes WHERE project_key = $k AND work_item_id = $i ORDER BY id", ("$k", projectKey), ("$i", workItemId))
            .Where(n => n.Note.StartsWith(AnswerNotePrefix, StringComparison.Ordinal))
            .Select(n => n.At)
            .ToList();
    }

    /// <summary>Stores a regression link for a task whose merge was undone or whose check after the merge failed (task 681). It only records.</summary>
    public bool RecordRegression(string workItemId, string kind) =>
        new Runs.RegressionStore(workspace, projectKey).Record(workItemId, kind);

    /// <summary>Forgets the notes of a task, for example once its draft is published.</summary>
    public void ClearNotes(string workItemId)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "DELETE FROM pool_task_notes WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId));
    }

    // ---------- failures counted against the retries ----------

    /// <summary>
    /// How many failed attempts of a task have used up a retry. Kept in the workspace, so a pool restart or the task
    /// being picked again does not give it a fresh set of retries (D-037).
    /// </summary>
    public int Failures(string workItemId)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetInt32(0),
            "SELECT failures FROM pool_task_failures WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId))
            .FirstOrDefault();
    }

    public void SetFailures(string workItemId, int failures, DateTimeOffset at)
    {
        InWriteTransaction(connection =>
        {
            Db.Execute(connection,
                "INSERT INTO pool_task_failures (project_key, work_item_id, failures, updated_at) VALUES ($k, $i, $f, $t) " +
                "ON CONFLICT (project_key, work_item_id) DO UPDATE SET failures = excluded.failures, updated_at = excluded.updated_at",
                ("$k", projectKey), ("$i", workItemId), ("$f", failures), ("$t", Db.Stamp(at)));
            return 0;
        });
    }

    /// <summary>Forgets the failures of a task: it was merged, or a person put it back with fresh retries.</summary>
    public void ClearFailures(string workItemId)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "DELETE FROM pool_task_failures WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId));
    }

    // ---------- agent failures (the agent could not run) ----------

    /// <summary>Records that the agent of a task ended in an error (not signed in, claude missing, exit code), with the first useful line of it.</summary>
    public void SetAgentFailure(string workItemId, string reason, DateTimeOffset at)
    {
        InWriteTransaction(connection =>
        {
            Db.Execute(connection,
                "INSERT INTO pool_agent_failures (project_key, work_item_id, reason, at) VALUES ($k, $i, $r, $t) " +
                "ON CONFLICT (project_key, work_item_id) DO UPDATE SET reason = excluded.reason, at = excluded.at",
                ("$k", projectKey), ("$i", workItemId), ("$r", reason), ("$t", Db.Stamp(at)));
            return 0;
        });
    }

    /// <summary>Forgets the agent failure of a task: it is tried again, or it was merged.</summary>
    public void ClearAgentFailure(string workItemId)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "DELETE FROM pool_agent_failures WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId));
    }

    /// <summary>The reason the agent of each task could not run, by task id.</summary>
    public IReadOnlyDictionary<string, string> AgentFailures()
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => (Id: r.GetString(0), Reason: r.GetString(1)),
            "SELECT work_item_id, reason FROM pool_agent_failures WHERE project_key = $k", ("$k", projectKey))
            .ToDictionary(x => x.Id, x => x.Reason, StringComparer.Ordinal);
    }

    // ---------- parked ----------

    public void Park(string workItemId, string? category, string reason, DateTimeOffset at, ParkCode? code = null)
    {
        // One transaction: the park row and the idle interval are both stored or neither (ADR 0193).
        InWriteTransaction(connection =>
        {
            Db.Execute(connection, "DELETE FROM pool_parked WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId));
            FaultInPark?.Invoke();
            Db.Execute(connection, "INSERT INTO pool_parked (project_key, work_item_id, category, reason, parked_at, code) VALUES ($k, $i, $c, $r, $t, $code)",
                ("$k", projectKey), ("$i", workItemId), ("$c", category), ("$r", reason), ("$t", Db.Stamp(at)),
                ("$code", code is { } c ? ParkCodes.Name(c) : null));
            StartTaskIdle(connection, workItemId, TaskWaitKinds.Parked, at);
            return 0;
        });
        // A task parked for another reason was not held by its last run: an older hold can no longer be approved (ADR 0285).
        if (code is not null and not ParkCode.AssertionChanges)
        {
            new Gate.AssertionApprovalStore(workspace.ProjectFolder(projectKey)).Clear(workItemId);
        }

        if (int.TryParse(workItemId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number))
        {
            Sync.TaskEventLog.For(workspace, projectKey).Record(Sync.TaskEventNames.Parked, number, $"{category}|{reason}", e => e with { Reason = reason }, at);
        }
    }

    /// <summary>
    /// A person puts the task back: it gets its retries again, and what the re-check remembers about it (the one
    /// extra attempt, the hold of an undone put-back) is forgotten.
    /// </summary>
    public bool Unpark(string workItemId)
    {
        return InWriteTransaction(connection =>
        {
            var where = " WHERE project_key = $k AND work_item_id = $i";
            Db.Execute(connection, "DELETE FROM pool_task_failures" + where, ("$k", projectKey), ("$i", workItemId));
            Db.Execute(connection, "DELETE FROM pool_park_reviews" + where, ("$k", projectKey), ("$i", workItemId));
            FaultInUnpark?.Invoke();
            Db.Execute(connection, "DELETE FROM pool_master_answers" + where, ("$k", projectKey), ("$i", workItemId));
            return Db.Execute(connection, "DELETE FROM pool_parked" + where, ("$k", projectKey), ("$i", workItemId)) > 0;
        });
    }

    /// <summary>Test seams: called inside <see cref="Park"/> and <see cref="Unpark"/> between their statements, to inject a failure.</summary>
    internal Action? FaultInPark { get; set; }

    internal Action? FaultInUnpark { get; set; }

    // ---------- answers of the master that left the task needs-human ----------

    /// <summary>How many answers of the master left this task needs-human since a person last put it back.</summary>
    public int MasterAnswersLeftOpen(string workItemId)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetInt32(0),
            "SELECT answers FROM pool_master_answers WHERE project_key = $k AND work_item_id = $i",
            ("$k", projectKey), ("$i", workItemId)).FirstOrDefault();
    }

    /// <summary>Counts one more answer of the master after which triage still said needs-human; returns the new count.</summary>
    public int CountMasterAnswerLeftOpen(string workItemId)
    {
        return InWriteTransaction(connection =>
        {
            Db.Execute(connection,
                "INSERT INTO pool_master_answers (project_key, work_item_id, answers) VALUES ($k, $i, 1) "
                + "ON CONFLICT (project_key, work_item_id) DO UPDATE SET answers = answers + 1",
                ("$k", projectKey), ("$i", workItemId));
            return Db.Query(connection, r => r.GetInt32(0),
                "SELECT answers FROM pool_master_answers WHERE project_key = $k AND work_item_id = $i",
                ("$k", projectKey), ("$i", workItemId)).First();
        });
    }

    /// <summary>Forgets the count: a person put the task back, or an answer made it agent-ready.</summary>
    public void ClearMasterAnswers(string workItemId)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "DELETE FROM pool_master_answers WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId));
    }

    // ---------- free pauses for a failed helper run (task 745) ----------

    /// <summary>How many free pauses in a row a failed helper run (master or triage) has caused for this task.</summary>
    public int HelperPauses(string workItemId)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetInt32(0),
            "SELECT pauses FROM pool_helper_pauses WHERE project_key = $k AND work_item_id = $i",
            ("$k", projectKey), ("$i", workItemId)).FirstOrDefault();
    }

    /// <summary>Counts one more free pause for a failed helper run of this task; returns the new count.</summary>
    public int CountHelperPause(string workItemId)
    {
        return InWriteTransaction(connection =>
        {
            Db.Execute(connection,
                "INSERT INTO pool_helper_pauses (project_key, work_item_id, pauses) VALUES ($k, $i, 1) "
                + "ON CONFLICT (project_key, work_item_id) DO UPDATE SET pauses = pauses + 1",
                ("$k", projectKey), ("$i", workItemId));
            return Db.Query(connection, r => r.GetInt32(0),
                "SELECT pauses FROM pool_helper_pauses WHERE project_key = $k AND work_item_id = $i",
                ("$k", projectKey), ("$i", workItemId)).First();
        });
    }

    /// <summary>Forgets the count: a helper run of the task answered, or the task was parked for it.</summary>
    public void ClearHelperPauses(string workItemId)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "DELETE FROM pool_helper_pauses WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId));
    }

    // ---------- the master's decision window (task 747) ----------

    /// <summary>Counts one real decision of the pool master; rows older than <paramref name="keepSince"/> are dropped.</summary>
    public void CountMasterDecision(string workItemId, DateTimeOffset at, DateTimeOffset keepSince)
    {
        InWriteTransaction(connection =>
        {
            Db.Execute(connection, "DELETE FROM pool_master_decisions WHERE project_key = $k AND decided_at < $old", ("$k", projectKey), ("$old", Db.Stamp(keepSince.ToUniversalTime())));
            Db.Execute(connection, "INSERT INTO pool_master_decisions (project_key, work_item_id, decided_at) VALUES ($k, $i, $t)",
                ("$k", projectKey), ("$i", workItemId), ("$t", Db.Stamp(at.ToUniversalTime())));
            return 0;
        });
    }

    /// <summary>When the master made each decision after <paramref name="since"/>, oldest first.</summary>
    public IReadOnlyList<DateTimeOffset> MasterDecisionsSince(DateTimeOffset since)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => Db.ParseStamp(r.GetString(0)),
            "SELECT decided_at FROM pool_master_decisions WHERE project_key = $k AND decided_at > $s ORDER BY decided_at",
            ("$k", projectKey), ("$s", Db.Stamp(since.ToUniversalTime())));
    }

    /// <summary>Takes the park entry away and nothing else. The re-check uses it: what it remembers about the task stays.</summary>
    public bool RemoveParked(string workItemId)
    {
        using var connection = workspace.Open();
        return Db.Execute(connection, "DELETE FROM pool_parked WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId)) > 0;
    }

    // ---------- what the re-check of parked tasks remembers ----------

    /// <summary>What the re-check remembers about a task; <see cref="ParkReviewState.None"/> when it remembers nothing.</summary>
    public ParkReviewState ParkReview(string workItemId)
    {
        using var connection = workspace.Open();
        return Db.Query(connection,
            r => new ParkReviewState(
                r.GetInt64(0) != 0, r.GetInt64(1) != 0, Db.ParseStampOrNull(r, 2),
                r.GetString(3).Split('\n', StringSplitOptions.RemoveEmptyEntries),
                r.IsDBNull(4) ? null : r.GetInt64(4) != 0),
            "SELECT extra_used, held, reviewed_at, blocked, done_proven FROM pool_park_reviews WHERE project_key = $k AND work_item_id = $i",
            ("$k", projectKey), ("$i", workItemId)).FirstOrDefault() ?? ParkReviewState.None;
    }

    public void SetParkReview(string workItemId, ParkReviewState review)
    {
        ArgumentNullException.ThrowIfNull(review);
        InWriteTransaction(connection =>
        {
            Db.Execute(connection,
                "INSERT INTO pool_park_reviews (project_key, work_item_id, extra_used, held, reviewed_at, blocked, done_proven) VALUES ($k, $i, $e, $h, $r, $b, $d) "
                + "ON CONFLICT (project_key, work_item_id) DO UPDATE SET extra_used = $e, held = $h, reviewed_at = $r, blocked = $b, done_proven = $d",
                ("$k", projectKey), ("$i", workItemId), ("$e", review.ExtraAttemptUsed ? 1 : 0), ("$h", review.Held ? 1 : 0),
                ("$r", review.ReviewedParkedAt is { } at ? Db.Stamp(at) : null), ("$b", string.Join('\n', review.Blocked)),
                ("$d", review.DoneProven is { } proven ? (proven ? 1 : 0) : null));
            return 0;
        });
    }

    /// <summary>Keeps how the task stood before a put-back, so Undo can restore it.</summary>
    public void SetPutBackUndo(long decisionId, PutBackUndo undo)
    {
        ArgumentNullException.ThrowIfNull(undo);
        using var connection = workspace.Open();
        Db.Execute(connection,
            "INSERT OR REPLACE INTO pool_put_back_undo (project_key, decision_id, category, reason, failures, note, code) VALUES ($k, $d, $c, $r, $f, $n, $code)",
            ("$k", projectKey), ("$d", decisionId), ("$c", undo.Category), ("$r", undo.Reason), ("$f", undo.Failures), ("$n", undo.Note), ("$code", undo.Code));
    }

    public PutBackUndo? PutBackUndoOf(long decisionId)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => new PutBackUndo(Db.StringOrNull(r, 0), r.GetString(1), r.GetInt32(2), Db.StringOrNull(r, 3), Db.StringOrNull(r, 4)),
            "SELECT category, reason, failures, note, code FROM pool_put_back_undo WHERE project_key = $k AND decision_id = $d",
            ("$k", projectKey), ("$d", decisionId)).FirstOrDefault();
    }

    /// <summary>Takes one note of a task away again, when the put-back that wrote it is undone.</summary>
    public void RemoveNote(string workItemId, string note)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "DELETE FROM pool_task_notes WHERE project_key = $k AND work_item_id = $i AND note = $n",
            ("$k", projectKey), ("$i", workItemId), ("$n", note));
    }

    public IReadOnlyList<ParkedTask> Parked()
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => new ParkedTask(r.GetString(0), Db.StringOrNull(r, 1), r.GetString(2), Db.ParseStamp(r.GetString(3)), Db.StringOrNull(r, 4)),
            "SELECT work_item_id, category, reason, parked_at, code FROM pool_parked WHERE project_key = $k ORDER BY parked_at", ("$k", projectKey));
    }

    /// <summary>
    /// Deletes parked entries of tasks that are not open any more (closed, done, removed, or from a pool that is
    /// gone). Returns the ids that were removed.
    /// </summary>
    public IReadOnlyList<string> PruneParked(IReadOnlySet<string> openIds)
    {
        var removed = new List<string>();
        foreach (var parked in Parked().Where(p => !openIds.Contains(p.WorkItemId)))
        {
            if (Unpark(parked.WorkItemId))
            {
                removed.Add(parked.WorkItemId);
            }
        }

        return removed;
    }

    // ---------- slots ----------

    public void SetSlot(string workItemId, string state, string? detail, DateTimeOffset at, string? stage = null, int? attempt = null, DateTimeOffset? stageSince = null)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "INSERT OR REPLACE INTO pool_status (project_key, work_item_id, state, detail, since, stage, attempt, stage_since) VALUES ($k, $i, $s, $d, $t, $g, $a, $u)",
            ("$k", projectKey), ("$i", workItemId), ("$s", state), ("$d", detail), ("$t", Db.Stamp(at)),
            ("$g", stage), ("$a", attempt), ("$u", stageSince is { } since ? Db.Stamp(since) : null));
    }

    /// <summary>Records the stage and attempt of a running slot; the slot's start (Since) stays the task's total start.</summary>
    public void SetStage(string workItemId, string stage, int? attempt, DateTimeOffset at)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "UPDATE pool_status SET stage = $g, attempt = $a, stage_since = $u, step = NULL WHERE project_key = $k AND work_item_id = $i AND state = 'running'",
            ("$k", projectKey), ("$i", workItemId), ("$g", stage), ("$a", attempt), ("$u", Db.Stamp(at)));
    }

    /// <summary>Changes the detail of a running slot ("slot 2", or <see cref="PoolSlot.GateDetail"/>). Does not change the stage.</summary>
    public void SetSlotDetail(string workItemId, string detail)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "UPDATE pool_status SET detail = $d WHERE project_key = $k AND work_item_id = $i AND state = 'running'",
            ("$k", projectKey), ("$i", workItemId), ("$d", detail));
    }

    /// <summary>Records the command the running gate of a slot executes now (task 919); null when it ended. Does not change the stage.</summary>
    public void SetStep(string workItemId, Facts.GateStepNote? step)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "UPDATE pool_status SET step = $s WHERE project_key = $k AND work_item_id = $i AND state = 'running'",
            ("$k", projectKey), ("$i", workItemId), ("$s", step is null ? null : JsonSerializer.Serialize(step)));
    }

    public void ClearSlot(string workItemId)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "DELETE FROM pool_status WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId));
    }

    public void ClearSlots()
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "DELETE FROM pool_status WHERE project_key = $k", ("$k", projectKey));
    }

    public IReadOnlyList<PoolSlot> Slots()
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => new PoolSlot(r.GetString(0), r.GetString(1), Db.StringOrNull(r, 2), Db.ParseStamp(r.GetString(3)),
                Db.StringOrNull(r, 4), r.IsDBNull(5) ? null : r.GetInt32(5), Db.StringOrNull(r, 6) is { } s ? Db.ParseStamp(s) : null, ReadStep(Db.StringOrNull(r, 7))),
            "SELECT work_item_id, state, detail, since, stage, attempt, stage_since, step FROM pool_status WHERE project_key = $k ORDER BY since", ("$k", projectKey));
    }

    private static Facts.GateStepNote? ReadStep(string? json)
    {
        try
        {
            return json is null ? null : JsonSerializer.Deserialize<Facts.GateStepNote>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The tasks whose pipeline has started (ADR 0075): the pool recorded an agent run of a step after triage for them
    /// (<see cref="PoolOrder.StartedKinds"/>: implement, retry or research), or their slot was left "interrupted" by a run
    /// that died. The pool takes these before tasks that have not started.
    /// </summary>
    public IReadOnlySet<string> StartedTasks()
    {
        using var connection = workspace.Open();
        var kinds = PoolOrder.StartedKinds;
        var names = string.Join(", ", kinds.Select((_, i) => $"$kind{i}"));
        var parameters = new List<(string, object?)> { ("$k", projectKey), ("$state", PoolOrder.InterruptedState) };
        parameters.AddRange(kinds.Select((kind, i) => ($"$kind{i}", (object?)kind)));
        var ids = Db.Query(connection, r => r.GetString(0),
            $"SELECT DISTINCT work_item_id FROM pool_agent_runs WHERE project_key = $k AND work_item_id IS NOT NULL AND kind IN ({names}) "
            + "UNION SELECT work_item_id FROM pool_status WHERE project_key = $k AND state = $state",
            [.. parameters]);
        return ids.ToHashSet(StringComparer.Ordinal);
    }

    // ---------- a person stops one slot (task 852) ----------

    /// <summary>The park reason of a task a person stopped in its slot; the task is parked as interrupted.</summary>
    public const string PersonSlotStopReason = "Stopped by a person";

    /// <summary>
    /// Asks the pool run to stop the agent of one running slot. Returns false, and asks nothing, when the task does not
    /// run in a slot. The run picks the request up at its next turn (<see cref="TakeSlotStops"/>).
    /// </summary>
    public bool RequestSlotStop(string workItemId, DateTimeOffset at)
    {
        if (!Slots().Any(s => s.State == "running" && string.Equals(s.WorkItemId, workItemId, StringComparison.Ordinal)))
        {
            return false;
        }

        using var connection = workspace.Open();
        Db.Execute(connection, "INSERT OR REPLACE INTO pool_slot_stops (project_key, work_item_id, requested_at) VALUES ($k, $i, $t)",
            ("$k", projectKey), ("$i", workItemId), ("$t", Db.Stamp(at)));
        return true;
    }

    /// <summary>The tasks a person asked to stop since the last call; the requests are removed.</summary>
    public IReadOnlyList<string> TakeSlotStops()
    {
        // One transaction: a request is either taken and removed, or left for the next turn.
        return InWriteTransaction(connection =>
        {
            var ids = Db.Query(connection, r => r.GetString(0),
                "SELECT work_item_id FROM pool_slot_stops WHERE project_key = $k ORDER BY requested_at", ("$k", projectKey));
            foreach (var id in ids)
            {
                Db.Execute(connection, "DELETE FROM pool_slot_stops WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", id));
            }

            return ids;
        });
    }

    /// <summary>Forgets a stop request of a task, so an old request never stops its next start.</summary>
    public void ClearSlotStop(string workItemId)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "DELETE FROM pool_slot_stops WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId));
    }

    // ---------- heartbeat ----------

    /// <summary>How long a run may stay silent before its slots and locks count as dead.</summary>
    public static readonly TimeSpan DefaultStaleAfter = TimeSpan.FromMinutes(3);

    /// <summary>Records that the pool run of process <paramref name="pid"/> is alive.</summary>
    public void Beat(int pid, DateTimeOffset at)
    {
        FaultInBeat?.Invoke();
        // One transaction: the beat, the last beat and the renewed leases are all there or none (ADR 0193).
        InWriteTransaction(connection =>
        {
            Db.Execute(connection, "INSERT OR REPLACE INTO pool_heartbeats (project_key, pid, beat_at) VALUES ($k, $p, $t)",
                ("$k", projectKey), ("$p", pid), ("$t", Db.Stamp(at)));
            Db.Execute(connection, "INSERT OR REPLACE INTO pool_last_beat (project_key, pid, beat_at) VALUES ($k, $p, $t)",
                ("$k", projectKey), ("$p", pid), ("$t", Db.Stamp(at)));
            // The beat renews the leases this run holds (a lease row has a token and an expiry).
            var expires = Db.Stamp(at + DefaultStaleAfter);
            Db.Execute(connection, "UPDATE task_locks SET expires_at = $e WHERE project_key = $k AND pid = $p AND token IS NOT NULL",
                ("$e", expires), ("$k", projectKey), ("$p", pid));
            Db.Execute(connection, "UPDATE project_locks SET expires_at = $e WHERE project_key = $k AND pid = $p AND token IS NOT NULL",
                ("$e", expires), ("$k", projectKey), ("$p", pid));
            return 0;
        });
    }

    /// <summary>Test seam: called at the start of <see cref="Beat"/>, to inject a failed write.</summary>
    internal Action? FaultInBeat { get; set; }

    /// <summary>Test seam: called inside <see cref="ReleaseDead"/> between its statements, to inject a failure.</summary>
    internal Action? FaultInReleaseDead { get; set; }

    /// <summary>Runs a multi-statement change in one write transaction: all of it is stored, or none of it (ADR 0193).</summary>
    private T InWriteTransaction<T>(Func<SqliteConnection, T> change)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "BEGIN IMMEDIATE");
        try
        {
            var result = change(connection);
            Db.Execute(connection, "COMMIT");
            return result;
        }
        catch
        {
            try
            {
                Db.Execute(connection, "ROLLBACK");
            }
            catch (SqliteException)
            {
                // The transaction already ended; the original error is the one to report.
            }

            throw;
        }
    }

    /// <summary>The last time any pool run of this project recorded that it is alive; null when none ever did.</summary>
    public (int Pid, DateTimeOffset At)? LastHeartbeat()
    {
        using var connection = workspace.Open();
        var rows = Db.Query(connection, r => (Pid: r.GetInt32(0), At: Db.ParseStamp(r.GetString(1))),
            "SELECT pid, beat_at FROM pool_last_beat WHERE project_key = $k", ("$k", projectKey));
        return rows.Count > 0 ? rows[0] : null;
    }

    /// <summary>
    /// Records why the run of process <paramref name="pid"/> ends when it cannot say so itself (an update that stops it,
    /// an unexpected error). The next start after an unclean stop reads it (<see cref="ReleaseDead"/>).
    /// </summary>
    public void NoteStop(int pid, string reason, DateTimeOffset at)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "INSERT INTO pool_stop_notes (project_key, pid, reason, at) VALUES ($k, $p, $r, $t)",
            ("$k", projectKey), ("$p", pid), ("$r", reason), ("$t", Db.Stamp(at)));
    }

    /// <summary>The file the pool writes one line to for each unclean stop it finds: <c>out/pool.log</c> of the project.</summary>
    public string PoolLogPath => Path.Combine(workspace.ProjectFolder(projectKey), "out", "pool.log");

    private static string Utc(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The runs of this project that beat, with the time of their last beat.</summary>
    public IReadOnlyList<(int Pid, DateTimeOffset At)> Beats()
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => (Pid: r.GetInt32(0), At: Db.ParseStamp(r.GetString(1))),
            "SELECT pid, beat_at FROM pool_heartbeats WHERE project_key = $k", ("$k", projectKey));
    }

    /// <summary>Removes the heartbeat of a run that ended on its own.</summary>
    public void EndBeat(int pid)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "DELETE FROM pool_heartbeats WHERE project_key = $k AND pid = $p", ("$k", projectKey), ("$p", pid));
    }

    /// <summary>True when the owner <paramref name="pid"/> beat before but not within <paramref name="staleAfter"/>. False when it never beat (an older build, or not a pool run).</summary>
    public static bool IsSilent(Microsoft.Data.Sqlite.SqliteConnection connection, string projectKey, int pid, DateTimeOffset now, TimeSpan staleAfter)
    {
        var beats = Db.Query(connection, r => r.GetString(0), "SELECT beat_at FROM pool_heartbeats WHERE project_key = $k AND pid = $p", ("$k", projectKey), ("$p", pid));
        // ADR 0263: a live process that started before its beat is not silent, it only beats late or hangs.
        return beats.Count > 0 && now - Db.ParseStamp(beats[0]) > staleAfter && !StartedBefore(pid, Db.ParseStamp(beats[0]));
    }

    /// <summary>When the process <paramref name="pid"/> started; null when it is gone or its start cannot be read (another user's process).</summary>
    public static DateTimeOffset? ReadProcessStart(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return process.HasExited ? null : new DateTimeOffset(process.StartTime.ToUniversalTime());
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>When a process started; <see cref="ReadProcessStart"/> unless a test replaces it.</summary>
    public Func<int, DateTimeOffset?> ProcessStartedAt { get; init; } = ReadProcessStart;

    // True when the process that has the id now started before the beat: it is the one that beat, not a new one with a reused id.
    // A start that cannot be read is false, so such a run is recovered by the age of its beat, as before.
    internal static bool StartedBefore(int pid, DateTimeOffset at) => ReadProcessStart(pid) <= at;

    /// <summary>
    /// ADR 0263: the run whose process is alive and started before its beat, while that beat is older than
    /// <paramref name="staleAfter"/>. Such a run counts as alive (it may be hung, and a person stops it), never as dead. Null when there is none.
    /// </summary>
    public (int Pid, DateTimeOffset At)? LiveWithOldBeat(DateTimeOffset now, TimeSpan staleAfter, Func<int, bool> isAlive, int ownPid)
    {
        foreach (var (pid, at) in Beats().OrderByDescending(b => b.At))
        {
            if (pid != ownPid && now - at > staleAfter && isAlive(pid) && ProcessStartedAt(pid) <= at)
            {
                return (pid, at);
            }
        }

        return null;
    }

    /// <summary>The text of the status line and of the refused start for <see cref="LiveWithOldBeat"/>.</summary>
    public static string LiveWithOldBeatText(int pid, DateTimeOffset at) =>
        $"the process is alive but its heartbeat is old (process {pid}, last heartbeat {at.ToLocalTime():yyyy-MM-dd HH:mm:ss})";

    /// <summary>
    /// Finds out whether the pool run that owned this project's slots is dead: no run beat within
    /// <paramref name="staleAfter"/> (or its process is gone). If so, running slots become "interrupted" (the
    /// task stays in the pool), waiting slots go away, and the dead run's task locks and project lock are
    /// released. Returns the ids of the tasks whose run was interrupted. Does nothing while a live run beats.
    /// </summary>
    /// <param name="ownPid">The calling process: it never counts as the dead owner.</param>
    /// <param name="hostBooted">When the machine started; null reads it from the operating system. A run that last beat before it died with the host.</param>
    public IReadOnlyList<string> ReleaseDead(DateTimeOffset now, TimeSpan staleAfter, Func<int, bool> isAlive, int ownPid, DateTimeOffset? hostBooted = null)
    {
        string? logLine = null;
        // One write transaction (ADR 0193): a failure between two statements leaves the state as it was.
        var released = InWriteTransaction(connection => ReleaseDeadIn(connection, now, staleAfter, isAlive, ownPid, hostBooted, out logLine));
        if (logLine is not null)
        {
            WritePoolLog(logLine); // a file, so it is written only after the change is stored
        }

        return released;
    }

    private IReadOnlyList<string> ReleaseDeadIn(SqliteConnection connection, DateTimeOffset now, TimeSpan staleAfter, Func<int, bool> isAlive, int ownPid, DateTimeOffset? hostBooted, out string? logLine)
    {
        logLine = null;
        DropInterruptedOutsidePool(connection);
        var beats = Db.Query(connection, r => (Pid: r.GetInt32(0), At: Db.ParseStamp(r.GetString(1))),
            "SELECT pid, beat_at FROM pool_heartbeats WHERE project_key = $k", ("$k", projectKey));
        var holder = Db.Query(connection, r => (Pid: r.GetInt32(0), Expires: Db.StringOrNull(r, 1)), "SELECT pid, expires_at FROM project_locks WHERE project_key = $k", ("$k", projectKey));
        if (Alive(beats, holder, now, staleAfter, isAlive, ownPid, ProcessStartedAt))
        {
            return []; // a live run beats, or someone holds the project without beating (an older build, a job): leave it alone
        }

        var deadPids = beats.Select(b => b.Pid).ToHashSet();
        var lastBeat = beats.Count > 0 ? beats.Max(b => b.At) : (DateTimeOffset?)null;
        var slots = Db.Query(connection, r => (Id: r.GetString(0), State: r.GetString(1), Since: Db.ParseStamp(r.GetString(2)), Stage: Db.StringOrNull(r, 3), Step: ReadStep(Db.StringOrNull(r, 4))),
            "SELECT work_item_id, state, since, stage, step FROM pool_status WHERE project_key = $k", ("$k", projectKey));
        var reason = StopReason(connection, deadPids, lastBeat, now, hostBooted);
        var interrupted = new List<string>();
        var lines = new List<string>();
        foreach (var slot in slots.Where(s => s.State == "running"))
        {
            var seen = lastBeat ?? slot.Since;
            Db.Execute(connection, "UPDATE pool_status SET state = 'interrupted', detail = $d WHERE project_key = $k AND work_item_id = $i",
                ("$d", $"The run was interrupted: no sign of life since {seen.ToLocalTime():HH:mm}{(reason is null ? string.Empty : $" ({reason})")}. The task is still in the pool; the next run continues from the work saved so far."),
                ("$k", projectKey), ("$i", slot.Id));
            interrupted.Add(slot.Id);
            lines.Add($"{slot.Id} ({slot.Stage ?? "no stage"}{(slot.Step is { } step ? $", step {step.Name} since {Utc(step.Since)}" : string.Empty)})");
            StartTaskIdle(connection, slot.Id, TaskWaitKinds.Queued, seen);
        }

        if (interrupted.Count > 0 || beats.Count > 0)
        {
            logLine = $"{Utc(now)} start after an unclean stop: last heartbeat {(lastBeat is { } beatAt ? Utc(beatAt) : "none recorded")}; "
                + $"running slots: {(lines.Count == 0 ? "none" : string.Join(", ", lines))}; reason: {reason ?? "not known"}";
        }

        FaultInReleaseDead?.Invoke();
        Db.Execute(connection, "DELETE FROM pool_stop_notes WHERE project_key = $k", ("$k", projectKey));

        Db.Execute(connection, "DELETE FROM pool_status WHERE project_key = $k AND state = 'waiting'", ("$k", projectKey));
        Db.Execute(connection, "DELETE FROM pool_heartbeats WHERE project_key = $k AND pid <> $p", ("$k", projectKey), ("$p", ownPid));
        // A lock is dead when its process is gone or its run stopped beating, and also when its lease ran out (the process id may be reused).
        var locks = Db.Query(connection, r => (Id: r.GetString(0), Pid: r.GetInt32(1), Expires: Db.StringOrNull(r, 2)),
            "SELECT work_item_id, pid, expires_at FROM task_locks WHERE project_key = $k", ("$k", projectKey));
        foreach (var held in locks.Where(l => l.Pid != ownPid && (deadPids.Contains(l.Pid) || !isAlive(l.Pid) || LockLease.Expired(l.Expires, now))))
        {
            Db.Execute(connection, "DELETE FROM task_locks WHERE project_key = $k AND work_item_id = $i AND pid = $p", ("$k", projectKey), ("$i", held.Id), ("$p", held.Pid));
        }

        if (holder.Count > 0 && holder[0].Pid != ownPid && (deadPids.Contains(holder[0].Pid) || !isAlive(holder[0].Pid) || LockLease.Expired(holder[0].Expires, now)))
        {
            Db.Execute(connection, "DELETE FROM project_locks WHERE project_key = $k AND pid = $p", ("$k", projectKey), ("$p", holder[0].Pid));
        }

        return interrupted;
    }

    // #537: an interrupted row says "the task is still in the pool"; when the task is not in the pool (closed, merged, removed) the row is stale.
    // Task 1034: a task closed while its pool item stayed (a tracker copy the query no longer returns) is closed all the same.
    private void DropInterruptedOutsidePool(Microsoft.Data.Sqlite.SqliteConnection connection) =>
        Db.Execute(connection, "DELETE FROM pool_status WHERE project_key = $k AND state = 'interrupted' "
            + "AND (work_item_id NOT IN (SELECT work_item_id FROM pool_items WHERE project_key = $k) "
            + "OR work_item_id IN (SELECT CAST(number AS TEXT) FROM tasks WHERE project_key = $k AND state = 'closed' AND external_id IS NULL "
            + "UNION SELECT external_id FROM tasks WHERE project_key = $k AND state = 'closed' AND external_id IS NOT NULL))", ("$k", projectKey));

    /// <summary>
    /// True while the pool run that owns this project's slots is alive, by the same rule as <see cref="ReleaseDead"/>:
    /// a run beat within <paramref name="staleAfter"/> from a live process (or the caller is that run), or no run beats
    /// and a live process other than the caller holds the project lock. Reads only; changes nothing.
    /// </summary>
    public bool IsRunAlive(DateTimeOffset now, TimeSpan staleAfter, Func<int, bool> isAlive, int ownPid)
    {
        using var connection = workspace.Open();
        var beats = Db.Query(connection, r => (Pid: r.GetInt32(0), At: Db.ParseStamp(r.GetString(1))),
            "SELECT pid, beat_at FROM pool_heartbeats WHERE project_key = $k", ("$k", projectKey));
        var holder = Db.Query(connection, r => (Pid: r.GetInt32(0), Expires: Db.StringOrNull(r, 1)), "SELECT pid, expires_at FROM project_locks WHERE project_key = $k", ("$k", projectKey));
        return Alive(beats, holder, now, staleAfter, isAlive, ownPid, ProcessStartedAt);
    }

    private static bool Alive(IReadOnlyList<(int Pid, DateTimeOffset At)> beats, IReadOnlyList<(int Pid, string? Expires)> holder, DateTimeOffset now, TimeSpan staleAfter, Func<int, bool> isAlive, int ownPid, Func<int, DateTimeOffset?> startedAt)
    {
        // ADR 0263: an old beat of a live process that started before it does not make the run dead.
        bool Dead((int Pid, DateTimeOffset At) b) => b.Pid != ownPid && (!isAlive(b.Pid) || (now - b.At > staleAfter && !(startedAt(b.Pid) <= b.At)));
        if (beats.Any(b => b.Pid == ownPid || !Dead(b)))
        {
            return true;
        }

        // A holder that never beats (a job, a CLI run) lives while its lease is renewed; a lease that ran out is dead even when a new process has the id.
        return beats.Count == 0 && holder.Count > 0 && holder[0].Pid != ownPid && isAlive(holder[0].Pid) && !LockLease.Expired(holder[0].Expires, now);
    }

    /// <summary>Why a run that died stopped, when that is known: a note an updater left, a usage limit, or a restart of the machine. Null otherwise.</summary>
    private string? StopReason(SqliteConnection connection, IReadOnlySet<int> deadPids, DateTimeOffset? lastBeat, DateTimeOffset now, DateTimeOffset? hostBooted)
    {
        var notes = Db.Query(connection, r => (Pid: r.GetInt32(0), Reason: r.GetString(1)),
            "SELECT pid, reason FROM pool_stop_notes WHERE project_key = $k ORDER BY at DESC", ("$k", projectKey));
        if (notes.FirstOrDefault(n => deadPids.Contains(n.Pid)) is { Reason: not null } note)
        {
            return note.Reason;
        }

        if (CurrentPause() is { IsUsageLimit: true })
        {
            return "usage-limit stop";
        }

        var booted = hostBooted ?? TimeProvider.System.GetUtcNow() - TimeSpan.FromMilliseconds(Environment.TickCount64);
        if (lastBeat is { } last && booted > last && booted <= now)
        {
            return $"host restart, the machine started at {Utc(booted)}";
        }

        // Task 1199: the machine stayed up, so the process itself ended. The host's event log may say how (crash, out of memory).
        if (lastBeat is { } beat && (HostEvents ?? DefaultHostEvents) is { } events)
        {
            foreach (var pid in deadPids)
            {
                try
                {
                    if (events.Find(pid, beat - TimeSpan.FromMinutes(2), beat + TimeSpan.FromMinutes(10)) is { Length: > 0 } found)
                    {
                        return found;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The event log is a help for the reason; a failed read leaves it unknown.
                }
            }
        }

        return null;
    }

    /// <summary>Reads the host's event log for how a pool process ended (task 1199). Null reads nothing.</summary>
    public IHostEventLog? HostEvents { get; set; }

    /// <summary>The reader used when <see cref="HostEvents"/> is not set; the CLI and the web host set it on Windows. Null in tests.</summary>
    public static IHostEventLog? DefaultHostEvents { get; set; }

    /// <summary>Adds one line to the pool log.</summary>
    public void AppendPoolLog(string line) => WritePoolLog(line);

    /// <summary>Task 1199: a clean end of a pool run leaves <c>stopped: &lt;cause&gt;</c> in the pool log.</summary>
    public void LogStopped(DateTimeOffset at, int pid, string cause) =>
        WritePoolLog($"{Utc(at)} stopped: {cause.ReplaceLineEndings(" ")} (pid {pid})");

    /// <summary>Task 1199: an unhandled exception that ends a pool run leaves its type, message, task and stack in the pool log.</summary>
    public void LogCrash(DateTimeOffset at, int pid, string? taskId, Exception ex) =>
        WritePoolLog($"{Utc(at)} crashed: unhandled {ex.GetType().FullName}: {ex.Message.ReplaceLineEndings(" ")}"
            + $"{(taskId is null ? string.Empty : $"; slot task {taskId}")} (pid {pid}); stack: {(ex.StackTrace ?? "none").ReplaceLineEndings(" | ")}");

    private void WritePoolLog(string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PoolLogPath)!);
            File.AppendAllText(PoolLogPath, line + Environment.NewLine);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The log is a help for the next look; a full disk or a locked file must not stop the recovery.
        }
    }

    // ---------- pause ----------

    /// <summary>The reason of a pause a person asked for. Such a pause has no retry time and never expires.</summary>
    public const string PersonPauseReason = "Paused by a person";

    /// <summary>The reason of a person pause that also stops the tasks already running ("Pause now").</summary>
    public const string PersonPauseNowReason = "Paused by a person, running tasks stopped";

    /// <summary>The sub-status shown while a person pause waits for the tasks that already started.</summary>
    public const string FinishingCurrentTasks = "finishing current tasks";

    /// <summary>
    /// Records a pause a person asked for. With <paramref name="now"/> the tasks already running are stopped too,
    /// and it takes the place of any other pause. Without it, it takes the place of a usage limit pause only (so the
    /// start scheduled for the reset does nothing); a budget or other infrastructure pause keeps its retry time, and
    /// a person pause stays as it is. Returns true when the pause was newly set or changed.
    /// </summary>
    public bool PauseByPerson(DateTimeOffset at, bool now = false)
    {
        // A person has spoken: a pause an update set is theirs from now on, also when the record itself does not change.
        new WorkspaceSettings(workspace).Remove(UpdatePauseName);
        using var connection = workspace.Open();
        return Db.Execute(connection,
            "INSERT INTO pool_pause (project_key, reason, retry_at, created_at) VALUES ($k, $r, NULL, $t) "
            + "ON CONFLICT(project_key) DO UPDATE SET reason = $r, retry_at = NULL, created_at = $t "
            + "WHERE pool_pause.reason = $limit OR instr(pool_pause.reason, $held) = 1 OR ($now = 1 AND pool_pause.reason <> $r)",
            ("$k", projectKey), ("$r", now ? PersonPauseNowReason : PersonPauseReason), ("$t", Db.Stamp(at)),
            ("$limit", Evals.UsageLimit.Reason), ("$held", HeldStartPrefix), ("$now", now ? 1 : 0)) > 0;
    }

    private string UpdatePauseName => "pool.updatePause." + projectKey;

    /// <summary>
    /// Notes that the pause in place is one updates have set, and which updates still hold it (none named: unknown). The next
    /// <see cref="PauseByPerson"/> ends that.
    /// </summary>
    public void MarkUpdatePause(params string[] holders) => new WorkspaceSettings(workspace).Set(UpdatePauseName, string.Join(' ', holders));

    public bool IsUpdatePause => new WorkspaceSettings(workspace).Get(UpdatePauseName) is not null;

    public IReadOnlyList<string> UpdatePauseHolders =>
        new WorkspaceSettings(workspace).Get(UpdatePauseName)?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];

    public void EndUpdatePause() => new WorkspaceSettings(workspace).Remove(UpdatePauseName);

    /// <summary>
    /// Takes <paramref name="holder"/> off the pause when another live update still holds it, and returns true. False, and nothing
    /// changes, when no other does: the caller is the one that lifts the pause.
    /// </summary>
    public bool LeaveUpdatePause(string holder, Func<string, bool> isAlive)
    {
        var settings = new WorkspaceSettings(workspace);
        while (settings.Get(UpdatePauseName) is { } old)
        {
            var others = old.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(h => h != holder && isAlive(h)).ToList();
            if (others.Count == 0)
            {
                break;
            }

            if (settings.Swap(UpdatePauseName, old, string.Join(' ', others)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>True when the pool is paused by a person who did so after the update paused it (from any process).</summary>
    public bool PersonPausedOverUpdate() => CurrentPause() is { } pause && IsPersonPause(pause) && !IsUpdatePause;

    /// <summary>The start of the reason of a pool held because it could not be started automatically (ADR 0293).</summary>
    public const string HeldStartPrefix = "Not started automatically: ";

    /// <summary>
    /// Holds the pool paused, with no retry time, because it could not be started. A person's pause is left as it is, unless it is
    /// <paramref name="replaceable"/>, the one an update set itself. A run a person starts lifts it.
    /// </summary>
    public void HoldStart(string why, DateTimeOffset at, PoolPause? replaceable = null)
    {
        if (CurrentPause() is { } existing && IsPersonPause(existing) && existing != replaceable)
        {
            return;
        }

        using var connection = workspace.Open();
        Db.Execute(connection, "INSERT OR REPLACE INTO pool_pause (project_key, reason, retry_at, created_at) VALUES ($k, $r, NULL, $t)",
            ("$k", projectKey), ("$r", HeldStartPrefix + why.ReplaceLineEndings(" ")), ("$t", Db.Stamp(at)));
    }

    public static bool IsHeldStart(PoolPause? pause) =>
        pause is { RetryAt: null } && pause.Reason.StartsWith(HeldStartPrefix, StringComparison.Ordinal);

    public void Pause(string reason, DateTimeOffset? retryAt, DateTimeOffset at)
    {
        // A pause a person asked for is only lifted by a person.
        var existing = CurrentPause();
        if (existing is not null && IsPersonPause(existing))
        {
            return;
        }

        // ADR 0127: a usage limit pause holds until its reset time. A shorter pause that comes after it (an overload,
        // a helper failure, a budget) never replaces it; a later usage limit message only moves the end later.
        if (existing is { IsUsageLimit: true, RetryAt: { } holdsUntil } && holdsUntil > at)
        {
            var isUsageLimit = string.Equals(reason, Evals.UsageLimit.Reason, StringComparison.Ordinal);
            if (!isUsageLimit || retryAt is not { } later || later <= holdsUntil)
            {
                return;
            }
        }

        using var connection = workspace.Open();
        Db.Execute(connection, "INSERT OR REPLACE INTO pool_pause (project_key, reason, retry_at, created_at) VALUES ($k, $r, $a, $t)",
            ("$k", projectKey), ("$r", reason), ("$a", retryAt is { } r ? Db.Stamp(r) : null), ("$t", Db.Stamp(at)));
    }

    public static bool IsPersonPause(PoolPause pause) =>
        pause.RetryAt is null && (string.Equals(pause.Reason, PersonPauseReason, StringComparison.Ordinal) || StopsRunningTasks(pause));

    /// <summary>True for "Pause now": a running pool stops its agents instead of letting the started tasks finish.</summary>
    public static bool StopsRunningTasks(PoolPause pause) =>
        pause.RetryAt is null && string.Equals(pause.Reason, PersonPauseNowReason, StringComparison.Ordinal);

    public PoolPause? CurrentPause()
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => new PoolPause(r.GetString(0), Db.ParseStampOrNull(r, 1), Db.ParseStamp(r.GetString(2))),
            "SELECT reason, retry_at, created_at FROM pool_pause WHERE project_key = $k", ("$k", projectKey)).FirstOrDefault();
    }

    public bool Resume()
    {
        using var connection = workspace.Open();
        // Resuming is the person's word that they signed in again: a sign-in whose login was lost is tried again (ADR 0074).
        Autopilot.Core.Workspace.ClaudeSignInRotation.ClearLostLogins(connection);
        return Db.Execute(connection, "DELETE FROM pool_pause WHERE project_key = $k", ("$k", projectKey)) > 0;
    }

    // ---------- agent runs (budget) ----------

    public void CountAgentRun(string? workItemId, string kind, DateTimeOffset at)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "INSERT INTO pool_agent_runs (project_key, work_item_id, kind, started_at) VALUES ($k, $i, $kind, $t)",
            ("$k", projectKey), ("$i", workItemId), ("$kind", kind), ("$t", Db.Stamp(at)));
    }

    /// <summary>
    /// Gives back the newest run of a task that <see cref="CountAgentRun"/> reserved for <paramref name="kind"/>, when the
    /// agent never got to work (a usage limit, ADR 0086). True when a run was removed.
    /// </summary>
    public bool ReleaseAgentRun(string workItemId, string kind)
    {
        using var connection = workspace.Open();
        return Db.Execute(connection,
            "DELETE FROM pool_agent_runs WHERE rowid = (SELECT rowid FROM pool_agent_runs WHERE project_key = $k AND work_item_id = $i AND kind = $kind ORDER BY started_at DESC, rowid DESC LIMIT 1)",
            ("$k", projectKey), ("$i", workItemId), ("$kind", kind)) > 0;
    }

    /// <summary>
    /// When the budget of <paramref name="max"/> agent runs in 24 hours has room again: the moment the oldest run
    /// that still counts leaves the window. Null while there is room now.
    /// </summary>
    public DateTimeOffset? BudgetResetsAt(DateTimeOffset now, int max)
    {
        using var connection = workspace.Open();
        var starts = Db.Query(connection, r => Db.ParseStamp(r.GetString(0)), "SELECT started_at FROM pool_agent_runs WHERE project_key = $k", ("$k", projectKey))
            .Where(s => s > now.AddHours(-24)).Order().ToList();
        return starts.Count >= max && max > 0 ? starts[starts.Count - max].AddHours(24) : null;
    }

    /// <summary>Agent runs started in the 24 hours before <paramref name="now"/>.</summary>
    /// <summary>When the agent runs since <paramref name="since"/> started, oldest first (the budget estimate reads the rate).</summary>
    public IReadOnlyList<DateTimeOffset> AgentRunTimes(DateTimeOffset since)
    {
        using var connection = workspace.Open();
        var rows = Db.Query(connection, r => r.GetString(0), "SELECT started_at FROM pool_agent_runs WHERE project_key = $k", ("$k", projectKey));
        return [.. rows.Select(Db.ParseStamp).Where(t => t > since).Order()];
    }

    /// <summary>Agent runs of one kind started in the 24 hours before <paramref name="now"/>.</summary>
    public int AgentRunsInLastDay(DateTimeOffset now, string kind)
    {
        using var connection = workspace.Open();
        var rows = Db.Query(connection, r => r.GetString(0), "SELECT started_at FROM pool_agent_runs WHERE project_key = $k AND kind = $kind", ("$k", projectKey), ("$kind", kind));
        return rows.Count(s => Db.ParseStamp(s) > now.AddHours(-24));
    }

    public int AgentRunsInLastDay(DateTimeOffset now)
    {
        using var connection = workspace.Open();
        var rows = Db.Query(connection, r => r.GetString(0), "SELECT started_at FROM pool_agent_runs WHERE project_key = $k", ("$k", projectKey));
        return rows.Count(s => Db.ParseStamp(s) > now.AddHours(-24));
    }

    // ---------- the budget of one task (task 748) ----------

    /// <summary>
    /// The agent runs of the tasks since each task's budget started (the start of time when it never was reset), oldest
    /// first. <paramref name="workItemId"/> narrows it to one task.
    /// </summary>
    public IReadOnlyList<(string WorkItemId, string Kind, DateTimeOffset StartedAt)> TaskRuns(string? workItemId = null)
    {
        using var connection = workspace.Open();
        var starts = Db.Query(connection, r => (r.GetString(0), Db.ParseStamp(r.GetString(1))),
                "SELECT work_item_id, since FROM pool_task_budgets WHERE project_key = $k", ("$k", projectKey))
            .ToDictionary(p => p.Item1, p => p.Item2, StringComparer.Ordinal);
        var rows = Db.Query(connection, r => (r.GetString(0), r.GetString(1), Db.ParseStamp(r.GetString(2))),
            "SELECT work_item_id, kind, started_at FROM pool_agent_runs WHERE project_key = $k AND work_item_id IS NOT NULL" + (workItemId is null ? string.Empty : " AND work_item_id = $i"),
            ("$k", projectKey), ("$i", workItemId));
        return [.. rows.Where(r => !starts.TryGetValue(r.Item1, out var since) || r.Item3 > since).OrderBy(r => r.Item3)];
    }


    /// <summary>
    /// Stores time the task was not active, from <paramref name="started"/> for <paramref name="waited"/>: its gate waited
    /// for another task's build and test (ADR 0052), or it was parked, queued, held or paused (see <see cref="TaskWaitKinds"/>).
    /// That time does not count against the task's hours.
    /// </summary>
    public void AddTaskWait(string workItemId, DateTimeOffset started, TimeSpan waited, string kind = TaskWaitKinds.Gate)
    {
        using var connection = workspace.Open();
        AddTaskWait(connection, workItemId, started, waited, kind);
    }

    private void AddTaskWait(SqliteConnection connection, string workItemId, DateTimeOffset started, TimeSpan waited, string kind)
    {
        if (waited <= TimeSpan.Zero)
        {
            return;
        }

        Db.Execute(connection, "INSERT INTO pool_task_waits (project_key, work_item_id, started_at, seconds, kind) VALUES ($k, $i, $t, $s, $kind)",
            ("$k", projectKey), ("$i", workItemId), ("$t", Db.Stamp(started)), ("$s", (long)Math.Round(waited.TotalSeconds)), ("$kind", kind));
    }

    /// <summary>The stored waits of the tasks, oldest first. <paramref name="workItemId"/> narrows it to one task.</summary>
    public IReadOnlyList<(string WorkItemId, DateTimeOffset StartedAt, TimeSpan Waited, string Kind)> TaskWaits(string? workItemId = null)
    {
        using var connection = workspace.Open();
        var rows = Db.Query(connection, r => (r.GetString(0), Db.ParseStamp(r.GetString(1)), TimeSpan.FromSeconds(r.GetInt64(2)), Db.StringOrNull(r, 3) ?? TaskWaitKinds.Gate),
            "SELECT work_item_id, started_at, seconds, kind FROM pool_task_waits WHERE project_key = $k" + (workItemId is null ? string.Empty : " AND work_item_id = $i"),
            ("$k", projectKey), ("$i", workItemId));
        return [.. rows.OrderBy(r => r.Item2)];
    }

    /// <summary>
    /// The task is not worked on from <paramref name="at"/>, until <see cref="EndTaskIdle"/>. A call with another kind
    /// stores the interval so far and goes on with the new kind; the same kind changes nothing.
    /// </summary>
    public void StartTaskIdle(string workItemId, string kind, DateTimeOffset at)
    {
        InWriteTransaction(connection =>
        {
            StartTaskIdle(connection, workItemId, kind, at);
            return 0;
        });
    }

    private void StartTaskIdle(SqliteConnection connection, string workItemId, string kind, DateTimeOffset at)
    {
        var open = TaskIdle(connection, workItemId).FirstOrDefault();
        if (open.Kind is not null)
        {
            if (open.Kind == kind || at < open.Since)
            {
                return;
            }

            AddTaskWait(connection, workItemId, open.Since, at - open.Since, open.Kind);
        }

        Db.Execute(connection, "INSERT OR REPLACE INTO pool_task_idle (project_key, work_item_id, kind, since) VALUES ($k, $i, $kind, $t)",
            ("$k", projectKey), ("$i", workItemId), ("$kind", kind), ("$t", Db.Stamp(at)));
    }

    /// <summary>The task is worked on again: stores the interval that was going on.</summary>
    public void EndTaskIdle(string workItemId, DateTimeOffset at)
    {
        InWriteTransaction(connection =>
        {
            var open = TaskIdle(connection, workItemId).FirstOrDefault();
            if (open.Kind is null)
            {
                return 0;
            }

            AddTaskWait(connection, workItemId, open.Since, at - open.Since, open.Kind);
            Db.Execute(connection, "DELETE FROM pool_task_idle WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId));
            return 0;
        });
    }

    /// <summary>The intervals still going on. <paramref name="workItemId"/> narrows it to one task.</summary>
    public IReadOnlyList<(string WorkItemId, string Kind, DateTimeOffset Since)> TaskIdle(string? workItemId = null)
    {
        using var connection = workspace.Open();
        return TaskIdle(connection, workItemId);
    }

    private IReadOnlyList<(string WorkItemId, string Kind, DateTimeOffset Since)> TaskIdle(SqliteConnection connection, string? workItemId)
    {
        return Db.Query(connection, r => (r.GetString(0), r.GetString(1), Db.ParseStamp(r.GetString(2))),
            "SELECT work_item_id, kind, since FROM pool_task_idle WHERE project_key = $k" + (workItemId is null ? string.Empty : " AND work_item_id = $i"),
            ("$k", projectKey), ("$i", workItemId));
    }

    /// <summary>The stored run steps of the tasks (<c>agent_runs</c>). <paramref name="workItemId"/> narrows it to one task.</summary>
    public IReadOnlyList<Runs.AgentRunRecord> TaskSteps(string? workItemId = null)
    {
        var steps = new Runs.AgentRunStore(workspace, projectKey);
        return workItemId is null ? steps.All() : steps.ForTask(workItemId);
    }

    /// <summary>Starts a fresh budget for the task: runs before <paramref name="at"/> no longer count.</summary>
    public void ResetTaskBudget(string workItemId, DateTimeOffset at)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "INSERT OR REPLACE INTO pool_task_budgets (project_key, work_item_id, since) VALUES ($k, $i, $t)",
            ("$k", projectKey), ("$i", workItemId), ("$t", Db.Stamp(at)));
    }

    /// <summary>Keeps how the task stood before its final outcome, so Undo can restore it.</summary>
    public void SetBudgetEndUndo(long decisionId, BudgetEndUndo undo)
    {
        ArgumentNullException.ThrowIfNull(undo);
        using var connection = workspace.Open();
        Db.Execute(connection,
            "INSERT OR REPLACE INTO pool_budget_end_undo (project_key, decision_id, outcome, title, body, created, failures) VALUES ($k, $d, $o, $t, $b, $c, $f)",
            ("$k", projectKey), ("$d", decisionId), ("$o", undo.Outcome), ("$t", undo.Title), ("$b", undo.Body), ("$c", string.Join('\n', undo.Created)), ("$f", undo.Failures));
    }

    public BudgetEndUndo? BudgetEndUndoOf(long decisionId)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => new BudgetEndUndo(r.GetString(0), Db.StringOrNull(r, 1), Db.StringOrNull(r, 2),
                r.GetString(3).Split('\n', StringSplitOptions.RemoveEmptyEntries), r.GetInt32(4)),
            "SELECT outcome, title, body, created, failures FROM pool_budget_end_undo WHERE project_key = $k AND decision_id = $d",
            ("$k", projectKey), ("$d", decisionId)).FirstOrDefault();
    }
}
