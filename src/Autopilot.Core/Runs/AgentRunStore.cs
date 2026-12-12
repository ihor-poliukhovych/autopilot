using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Runs;

/// <summary>
/// The role of one step of a task's run. Triage, implementer, reviewer, conflicts and master are agent runs; gate,
/// publish and merge are the harness's own steps, stored with zero tokens so the log shows when they ran.
/// </summary>
public static class AgentRunRoles
{
    public const string Triage = "triage";
    public const string Builder = "builder";
    public const string Reviewer = "reviewer";

    /// <summary>The optional read-only second opinion on another model, after the review. Advice only.</summary>
    public const string SecondOpinion = "second-opinion";

    /// <summary>The implementer run that resolves a merge conflict with the moved base branch.</summary>
    public const string Conflicts = "conflicts";
    public const string Approve = "approve";

    /// <summary>
    /// The time a gate waited for another task's build and test of the same base (ADR 0052). A step of its own, so the
    /// waiting is seen apart from the gate's work; no agent, no tokens.
    /// </summary>
    public const string ApproveWait = "approve-wait";

    /// <summary>commands.setup run in the implementer's worktree before the first agent turn (no agent, no tokens).</summary>
    public const string Setup = "setup";
    public const string DraftPr = "draft-pr";
    public const string Merge = "merge";

    /// <summary>The build and tests of the merge result, before the pool keeps the merge (the full pipeline). No agent, no tokens.</summary>
    public const string Recheck = "recheck";
    public const string Master = "master";

    /// <summary>The test-first step that writes the failing tests before the implementer (sub-step "Red Test" of Implement).</summary>
    public const string RedTest = "red-test";

    /// <summary>The Spec step: requirements, UX and UI requirements and the mockup of a task, before the implementer.</summary>
    public const string Spec = "spec";

    /// <summary>The read-only investigation of a task that is a question (ADR 0133).</summary>
    public const string Investigate = "investigate";

    /// <summary>The goal check (D-071): Autopilot runs the command a person stored on the task; one step per round, no agent.</summary>
    public const string GoalCheck = "goal-check";

    /// <summary>The optional model step that words the review guide, before publish.</summary>
    public const string ReviewGuide = "review-guide";

    /// <summary>True for a step that runs no agent and so has no tokens and no cost.</summary>
    public static bool IsHarnessStep(string role) => role is Approve or ApproveWait or DraftPr or Merge or Recheck or GoalCheck or Setup or GreenTest;

    /// <summary>The green-test step: build and tests only, no agent (so never "unknown").</summary>
    public const string GreenTest = "green-test";
}

/// <summary>
/// The verdict stored on a reviewer step (#495), in its outcome column; its details say how many blocking findings it gave ("2 findings").
/// A reviewer step stored before these words has no outcome.
/// </summary>
public static class ReviewerOutcomes
{
    public const string Approved = "approved";
    public const string ChangesAsked = "changes-asked";

    /// <summary>The details text of a round with <paramref name="findings"/> blocking findings: "1 finding", "3 findings".</summary>
    public static string Details(int findings) => findings == 1 ? "1 finding" : $"{findings} findings";
}

/// <summary>One stored step of a task's run. <see cref="EndedAt"/> is null while it runs.</summary>
public sealed record AgentRunRecord(
    long Id,
    string TaskId,
    string? PipelineRunId,
    string Role,
    int? Round,
    int? Attempt,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    bool? Succeeded,
    TokenUsage Usage,
    decimal? CostUsd,
    string? Model,
    string? Error,
    string? Outcome = null,
    string? Details = null,
    bool UsageKnown = true,
    long? ContextTokens = null,
    int? Slice = null,
    /// <summary>The Claude Code sign-in that ran the step (ADR 0074). Null: not recorded.</summary>
    string? SignIn = null)
{
    public bool Running => EndedAt is null;

    /// <summary>
    /// A finished agent step whose output carried no token numbers: its tokens are unknown, not zero, and add nothing to a
    /// total. A running, skipped or harness step is not one (the harness steps use no agent).
    /// </summary>
    public bool UsageUnknown => !UsageKnown && !Running && !Skipped && !AgentRunRoles.IsHarnessStep(Role);

    /// <summary>An agent step the account's usage limit ended: it is paused, not failed. A harness step is never one.</summary>
    public bool StoppedByUsageLimit =>
        Succeeded == false
        && Role is AgentRunRoles.Triage or AgentRunRoles.RedTest or AgentRunRoles.Builder or AgentRunRoles.Reviewer or AgentRunRoles.SecondOpinion or AgentRunRoles.Conflicts or AgentRunRoles.Master
        && Evals.UsageLimit.IsUsageLimit(Error);

    /// <summary>A step that did not run: it ended with no result, and <see cref="Error"/> holds the reason.</summary>
    public bool Skipped => EndedAt is not null && Succeeded is null && !Stopped;

    /// <summary>A step a stopped or dead run left open: it was closed with no result, and <see cref="Details"/> says why.</summary>
    public bool Stopped => EndedAt is not null && Succeeded is null && Outcome == AgentRunStore.StoppedOutcome;

    /// <summary>The role with its round, for example "reviewer round 2".</summary>
    public string Name => Round is { } round ? $"{Role} round {round}" : Role;
}

/// <summary>Sums over a set of runs. <see cref="RunsWithoutCost"/> counts finished agent runs that reported no cost.</summary>
public sealed record AgentRunTotals(int Runs, TokenUsage Usage, decimal CostUsd, int RunsWithoutCost, int RunsWithUnknownUsage = 0)
{
    public static AgentRunTotals Zero { get; } = new(0, TokenUsage.Zero, 0m, 0);

    /// <summary>False when a step of the total reported no tokens: the token sums then miss that step.</summary>
    public bool UsageComplete => RunsWithUnknownUsage == 0;
}

/// <summary>The token total of one slice of a slice plan: its implementer steps, with the largest context size any of them reported.</summary>
public sealed record AgentSliceTotals(int Slice, AgentRunTotals Totals, long? MaxContextTokens);

/// <summary>
/// Writes and reads the steps of task runs (table <c>agent_runs</c>, one row per step). The store creates the table
/// itself instead of a numbered migration: the schema version stays the same, so an older binary that shares the
/// workspace (a running pool) keeps opening it (D-030).
/// </summary>
public sealed class AgentRunStore(Workspace.Workspace workspace, string projectKey)
{
    private const string Columns =
        "id, task_id, pipeline_run_id, role, round, attempt, started_at, ended_at, succeeded, input_tokens, output_tokens, cache_read_tokens, cache_creation_tokens, cost_usd, model, error, outcome, details, usage_reported, context_tokens, slice, sign_in";

    /// <summary>The outcome of a step that was closed because its run stopped.</summary>
    public const string StoppedOutcome = "stopped";

    /// <summary>Why a step is stopped when its own run was cancelled; <see cref="StopRunning"/> may name who did it.</summary>
    public const string CancelledReason = "stopped: the run was cancelled";

    public const string ProcessGoneReason = "stopped: the run's process ended";

    // The process that records a step, as "pid:start time". The start time tells a reused process id apart.
    private static readonly string ThisProcess = ProcessStamp(System.Diagnostics.Process.GetCurrentProcess());

    private const string CreateTable = """
        CREATE TABLE IF NOT EXISTS agent_runs (
            id                    INTEGER PRIMARY KEY AUTOINCREMENT,
            project_key           TEXT NOT NULL,
            task_id               TEXT NOT NULL,
            pipeline_run_id       TEXT NULL,
            role                  TEXT NOT NULL,
            round                 INTEGER NULL,
            attempt               INTEGER NULL,
            started_at            TEXT NOT NULL,
            ended_at              TEXT NULL,
            succeeded             INTEGER NULL,
            input_tokens          INTEGER NOT NULL DEFAULT 0,
            output_tokens         INTEGER NOT NULL DEFAULT 0,
            cache_read_tokens     INTEGER NOT NULL DEFAULT 0,
            cache_creation_tokens INTEGER NOT NULL DEFAULT 0,
            cost_usd              REAL NULL,
            model                 TEXT NULL,
            error                 TEXT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_agent_runs_task ON agent_runs (project_key, task_id, started_at);
        CREATE INDEX IF NOT EXISTS ix_agent_runs_pipeline ON agent_runs (pipeline_run_id, started_at);
        """;

    /// <summary>Stores the start of a step and returns its id.</summary>
    public long Start(string taskId, string role, int? round, int? attempt, string? pipelineRunId, DateTimeOffset at, int? slice = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(role);
        using var connection = Open();
        Db.Execute(connection,
            "INSERT INTO agent_runs (project_key, task_id, pipeline_run_id, role, round, attempt, started_at, slice, process) VALUES ($k, $t, $p, $r, $n, $a, $s, $sl, $pr)",
            ("$k", projectKey), ("$t", taskId), ("$p", pipelineRunId), ("$r", role), ("$n", round), ("$a", attempt), ("$s", Db.Stamp(at)), ("$sl", slice), ("$pr", ThisProcess));
        using var id = Db.Command(connection, "SELECT last_insert_rowid()");
        return Convert.ToInt64(id.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Stores the end of a step: whether it succeeded, what it used and what it cost (null when not reported). With
    /// <paramref name="usageKnown"/> false the agent reported no tokens: the row says unknown instead of passing as zero.
    /// </summary>
    public void Finish(long id, DateTimeOffset at, bool succeeded, TokenUsage usage, decimal? costUsd, string? model, string? error,
        bool usageKnown = true, long? contextTokens = null, string? signIn = null)
    {
        ArgumentNullException.ThrowIfNull(usage);
        using var connection = Open();
        Db.Execute(connection,
            "UPDATE agent_runs SET ended_at = $e, succeeded = $ok, input_tokens = $in, output_tokens = $out, cache_read_tokens = $cr, "
            + "cache_creation_tokens = $cc, cost_usd = $c, model = $m, error = $err, usage_reported = $ur, context_tokens = $ctx, sign_in = $si WHERE id = $id AND project_key = $k",
            ("$e", Db.Stamp(at)), ("$ok", succeeded ? 1 : 0), ("$in", usage.InputTokens), ("$out", usage.OutputTokens),
            ("$cr", usage.CacheReadInputTokens), ("$cc", usage.CacheCreationInputTokens), ("$c", costUsd is { } cost ? (double)cost : null),
            ("$m", model), ("$err", error), ("$ur", usageKnown ? 1 : 0), ("$ctx", contextTokens), ("$si", signIn), ("$id", id), ("$k", projectKey));
        if (!succeeded)
        {
            RecordFailure(id, at, error);
        }
    }

    // An implementer step that ended without success is the automation event task-run-failed (task 585, ADR 0110).
    private void RecordFailure(long id, DateTimeOffset at, string? error)
    {
        using var connection = Open();
        var step = Db.Query(connection, r => (Task: r.GetString(0), Role: r.GetString(1)), "SELECT task_id, role FROM agent_runs WHERE id = $id AND project_key = $k", ("$id", id), ("$k", projectKey)).FirstOrDefault();
        if (step.Role != AgentRunRoles.Builder || !int.TryParse(step.Task, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number))
        {
            return;
        }

        var result = Scheduling.PromptRunRules.FirstLine(error) is { Length: > 0 } line ? line : "failed";
        Sync.TaskEventLog.For(workspace, projectKey).Record(Sync.TaskEventNames.RunFailed, number,
            id.ToString(System.Globalization.CultureInfo.InvariantCulture), e => e with { Result = result }, at);
    }

    /// <summary>Stores a step as skipped: it ends with no result (succeeded stays null) and the reason in the error column.</summary>
    public void Skip(long id, DateTimeOffset at, string reason)
    {
        using var connection = Open();
        Db.Execute(connection,
            "UPDATE agent_runs SET ended_at = $e, succeeded = NULL, error = $err WHERE id = $id AND project_key = $k",
            ("$e", Db.Stamp(at)), ("$err", reason), ("$id", id), ("$k", projectKey));
    }

    /// <summary>Closes one running step as stopped.</summary>
    public void Stop(long id, DateTimeOffset at, string reason)
    {
        using var connection = Open();
        Db.Execute(connection,
            "UPDATE agent_runs SET ended_at = $e, succeeded = NULL, outcome = $o, details = $d, usage_reported = 0 WHERE id = $id AND project_key = $k AND ended_at IS NULL",
            ("$e", Db.Stamp(at)), ("$o", StoppedOutcome), ("$d", reason), ("$id", id), ("$k", projectKey));
    }

    /// <summary>
    /// Closes every running step of the task as stopped, with its end time and <paramref name="reason"/>. A step its cancelled
    /// run has just closed gets the reason too, so the log says who stopped it.
    /// </summary>
    public void StopRunning(string taskId, DateTimeOffset at, string reason)
    {
        using var connection = Open();
        Db.Execute(connection,
            "UPDATE agent_runs SET ended_at = COALESCE(ended_at, $e), succeeded = NULL, outcome = $o, details = $d, usage_reported = 0 "
            + "WHERE project_key = $k AND task_id = $t AND (ended_at IS NULL OR (outcome = $o AND details = $c))",
            ("$e", Db.Stamp(at)), ("$o", StoppedOutcome), ("$d", reason), ("$c", CancelledReason), ("$k", projectKey), ("$t", taskId));
    }

    /// <summary>
    /// Stores the result of the harness's check on the newest step of this role of the task: a short outcome word
    /// (the Red Test sub-step: red-proven, red-not-proven or an error kind) and details (the failing test names).
    /// </summary>
    public void SetOutcome(string taskId, string role, string outcome, string? details)
    {
        using var connection = Open();
        Db.Execute(connection,
            "UPDATE agent_runs SET outcome = $o, details = $d WHERE id = (SELECT id FROM agent_runs WHERE project_key = $k AND task_id = $t AND role = $r ORDER BY id DESC LIMIT 1)",
            ("$o", outcome), ("$d", details), ("$k", projectKey), ("$t", taskId), ("$r", role));
    }

    /// <summary>The steps of a task, oldest first.</summary>
    public IReadOnlyList<AgentRunRecord> ForTask(string taskId)
    {
        using var connection = Open();
        return Alive(connection, () => Db.Query(connection, Read,
            $"SELECT {Columns} FROM agent_runs WHERE project_key = $k AND task_id = $t ORDER BY started_at, id", ("$k", projectKey), ("$t", taskId)));
    }

    /// <summary>The steps of one pool run, oldest first.</summary>
    public IReadOnlyList<AgentRunRecord> ForPipelineRun(string pipelineRunId)
    {
        using var connection = Open();
        return Alive(connection, () => Db.Query(connection, Read,
            $"SELECT {Columns} FROM agent_runs WHERE project_key = $k AND pipeline_run_id = $p ORDER BY started_at, id", ("$k", projectKey), ("$p", pipelineRunId)));
    }

    /// <summary>Every step of the project, oldest first (the Insights panel).</summary>
    public IReadOnlyList<AgentRunRecord> All()
    {
        using var connection = Open();
        return Alive(connection, () => Db.Query(connection, Read,
            $"SELECT {Columns} FROM agent_runs WHERE project_key = $k ORDER BY started_at, id", ("$k", projectKey)));
    }

    /// <summary>The summed reported cost of every task that has one, in one read (the Pipeline table's COST column).</summary>
    public IReadOnlyDictionary<string, decimal> CostByTask()
    {
        using var connection = Open();
        return Db.Query(connection, r => (Task: r.GetString(0), Cost: (decimal)r.GetDouble(1)),
                "SELECT task_id, SUM(cost_usd) FROM agent_runs WHERE project_key = $k AND cost_usd IS NOT NULL GROUP BY task_id", ("$k", projectKey))
            .ToDictionary(x => x.Task, x => x.Cost, StringComparer.Ordinal);
    }

    /// <summary>When the project's latest step started, or null when it has none (the home card's "last activity").</summary>
    public DateTimeOffset? LastActivity()
    {
        using var connection = Open();
        var latest = Db.Query(connection, r => r.GetString(0),
            "SELECT started_at FROM agent_runs WHERE project_key = $k ORDER BY started_at DESC LIMIT 1", ("$k", projectKey));
        return latest.Count == 0 ? null : DateTimeOffset.Parse(latest[0], System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Totals over the given steps. A harness step (cost 0) and a running step do not count as "without cost".</summary>
    public static AgentRunTotals Total(IEnumerable<AgentRunRecord> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        var totals = AgentRunTotals.Zero;
        foreach (var run in runs)
        {
            totals = new AgentRunTotals(
                totals.Runs + 1,
                run.UsageKnown ? totals.Usage.Add(run.Usage) : totals.Usage,
                totals.CostUsd + (run.CostUsd ?? 0m),
                totals.RunsWithoutCost + (run is { CostUsd: null, Running: false, Skipped: false } ? 1 : 0),
                totals.RunsWithUnknownUsage + (run.UsageUnknown ? 1 : 0));
        }

        return totals;
    }

    /// <summary>The token total of each slice of a plan (steps stored with a slice number), by slice number.</summary>
    public static IReadOnlyList<AgentSliceTotals> SliceTotals(IEnumerable<AgentRunRecord> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        return [.. runs.Where(r => r.Slice is not null).GroupBy(r => r.Slice!.Value).OrderBy(g => g.Key)
            .Select(g => new AgentSliceTotals(g.Key, Total(g), g.Max(r => r.ContextTokens)))];
    }

    // A step still open whose run is gone (killed, crashed, the machine restarted) is closed before anyone reads it as running.
    private IReadOnlyList<AgentRunRecord> Alive(SqliteConnection connection, Func<IReadOnlyList<AgentRunRecord>> read)
    {
        var rows = read();
        var dead = rows.Where(r => r.Running && IsGone(connection, r)).ToList();
        if (dead.Count == 0)
        {
            return rows;
        }

        var now = DateTimeOffset.UtcNow;
        foreach (var run in dead)
        {
            Stop(run.Id, now, ProcessGoneReason);
        }

        return read();
    }

    private bool IsGone(SqliteConnection connection, AgentRunRecord run)
    {
        var process = Db.Query(connection, r => Db.StringOrNull(r, 0),
            "SELECT process FROM agent_runs WHERE id = $id AND project_key = $k", ("$id", run.Id), ("$k", projectKey)).FirstOrDefault();
        if (process is not null)
        {
            return !IsRunning(process);
        }

        // A step stored before the process was recorded: it is gone when a job of its task ended after it began and none runs.
        return Db.Query(connection, r => r.GetInt64(0),
            "SELECT COUNT(*) FROM jobs WHERE project_key = $k AND work_item_id = $t AND finished_at >= $s "
            + "AND NOT EXISTS (SELECT 1 FROM jobs WHERE project_key = $k AND work_item_id = $t AND status IN ('queued', 'running'))",
            ("$k", projectKey), ("$t", run.TaskId), ("$s", Db.Stamp(run.StartedAt))).First() > 0;
    }

    private static string ProcessStamp(System.Diagnostics.Process process) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{process.Id}:{process.StartTime.ToUniversalTime().Ticks}");

    private static bool IsRunning(string stamp)
    {
        var parts = stamp.Split(':');
        if (parts.Length != 2
            || !int.TryParse(parts[0], System.Globalization.CultureInfo.InvariantCulture, out var pid)
            || !long.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var started))
        {
            return true;
        }

        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            // Linux derives the start time from the boot time, so two reads can differ a little.
            return !process.HasExited && Math.Abs(process.StartTime.ToUniversalTime().Ticks - started) < TimeSpan.TicksPerSecond * 2;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Another user's process: it cannot be read, so it is not called gone.
            return true;
        }
    }

    private SqliteConnection Open()
    {
        var connection = workspace.Open();
        try
        {
            Db.Execute(connection, CreateTable);
            EnsureResultColumns(connection);
            Workspace.StepIdRename.Apply(connection);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    // The result columns came after the table: added in place, so there is still no numbered migration (D-030). An older
    // binary names its columns, so it keeps working with them.
    private static void EnsureResultColumns(SqliteConnection connection)
    {
        var have = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var info = Db.Command(connection, "PRAGMA table_info(agent_runs)"))
        using (var reader = info.ExecuteReader())
        {
            while (reader.Read())
            {
                have.Add(reader.GetString(1));
            }
        }

        foreach (var (column, type) in new[] { ("outcome", "TEXT"), ("details", "TEXT"), ("usage_reported", "INTEGER"), ("context_tokens", "INTEGER"), ("slice", "INTEGER"), ("sign_in", "TEXT"), ("process", "TEXT") })
        {
            if (have.Contains(column))
            {
                continue;
            }

            try
            {
                Db.Execute(connection, $"ALTER TABLE agent_runs ADD COLUMN {column} {type} NULL");
            }
            catch (SqliteException)
            {
                // Another process added it first.
            }
        }
    }

    private static AgentRunRecord Read(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), Db.StringOrNull(r, 2), r.GetString(3),
        r.IsDBNull(4) ? null : r.GetInt32(4), r.IsDBNull(5) ? null : r.GetInt32(5),
        Db.ParseStamp(r.GetString(6)), Db.ParseStampOrNull(r, 7), r.IsDBNull(8) ? null : r.GetInt32(8) != 0,
        new TokenUsage(r.GetInt64(9), r.GetInt64(10), r.GetInt64(11), r.GetInt64(12)),
        r.IsDBNull(13) ? null : (decimal)r.GetDouble(13), Db.StringOrNull(r, 14), Db.StringOrNull(r, 15), Db.StringOrNull(r, 16), Db.StringOrNull(r, 17),
        UsageKnownOf(r), r.IsDBNull(19) ? null : r.GetInt64(19), r.IsDBNull(20) ? null : r.GetInt32(20), Db.StringOrNull(r, 21));

    // A row written before the column existed: a harness step has no tokens by design, an agent step is known when it has any.
    private static bool UsageKnownOf(SqliteDataReader r) =>
        !r.IsDBNull(18)
            ? r.GetInt32(18) != 0
            : AgentRunRoles.IsHarnessStep(r.GetString(3)) || r.GetInt64(9) + r.GetInt64(10) + r.GetInt64(11) + r.GetInt64(12) > 0;
}

/// <summary>
/// Records the steps of a task's run for the pipeline, the pool and the pool master. A failing write never stops a run.
/// The pool sets <see cref="PipelineRunId"/> and <see cref="Attempt"/>; outside a pool both give null.
/// </summary>
public sealed class AgentRunRecorder(AgentRunStore store, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public Func<string?>? PipelineRunId { get; set; }

    public Func<string, int?>? Attempt { get; set; }

    /// <summary>Stores the start of a step; end it with <see cref="Scope.End(AgentRunResult)"/>.</summary>
    public Scope Begin(string taskId, string role, int? round = null, int? slice = null)
    {
        try
        {
            var id = store.Start(taskId, role, round, Attempt?.Invoke(taskId), PipelineRunId?.Invoke(), _clock.GetUtcNow(), slice);
            return new Scope(this, id);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new Scope(this, null);
        }
    }

    private void Finish(long id, bool succeeded, TokenUsage usage, decimal? cost, string? model, string? error, bool usageKnown = true, long? contextTokens = null, string? signIn = null)
    {
        if (id == 0)
        {
            return;
        }

        try
        {
            store.Finish(id, _clock.GetUtcNow(), succeeded, usage, cost, model, error, usageKnown, contextTokens, signIn);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    /// <summary>Stores the harness's result on the newest step of the role. A failing write never stops a run.</summary>
    public void RecordOutcome(string taskId, string role, string outcome, string? details)
    {
        try
        {
            store.SetOutcome(taskId, role, outcome, details);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    /// <summary>Stores a harness step that is already over, such as a wait: its own start and end, no tokens. A failing write never stops a run.</summary>
    public void RecordWait(string taskId, string role, DateTimeOffset from, DateTimeOffset to)
    {
        try
        {
            var id = store.Start(taskId, role, null, Attempt?.Invoke(taskId), PipelineRunId?.Invoke(), from);
            store.Finish(id, to, true, TokenUsage.Zero, 0m, null, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    /// <summary>Closes every running step of a task whose run was stopped; see <see cref="AgentRunStore.StopRunning"/>.</summary>
    public void StopRunning(string taskId, string reason)
    {
        try
        {
            store.StopRunning(taskId, _clock.GetUtcNow(), reason);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    private void Stop(long id, string reason)
    {
        if (id == 0)
        {
            return;
        }

        try
        {
            store.Stop(id, _clock.GetUtcNow(), reason);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    private void Skip(long id, string reason)
    {
        if (id == 0)
        {
            return;
        }

        try
        {
            store.Skip(id, _clock.GetUtcNow(), reason);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
    }

    /// <summary>A started step. Ending it twice keeps the first end.</summary>
    public sealed class Scope
    {
        private readonly AgentRunRecorder _recorder;

        // 0 means no stored row (the start failed) or already ended; stored ids start at 1.
        private long _id;

        internal Scope(AgentRunRecorder recorder, long? id)
        {
            _recorder = recorder;
            _id = id ?? 0;
        }

        /// <summary>Ends an agent run with what the agent reported.</summary>
        public void End(AgentRunResult result)
        {
            ArgumentNullException.ThrowIfNull(result);
            var id = Interlocked.Exchange(ref _id, 0);
            _recorder.Finish(id, result.Succeeded, result.Usage, result.CostUsd, result.Model, result.Error, result.UsageReported, result.ContextTokens, result.SignIn);
        }

        /// <summary>Ends a step whose run was cancelled: stopped, not failed.</summary>
        public void Stop()
        {
            var id = Interlocked.Exchange(ref _id, 0);
            _recorder.Stop(id, AgentRunStore.CancelledReason);
        }

        /// <summary>Ends a step that did not run, with the reason: no tokens, no result.</summary>
        public void Skip(string reason)
        {
            var id = Interlocked.Exchange(ref _id, 0);
            _recorder.Skip(id, reason);
        }

        /// <summary>
        /// Ends a harness step (gate, publish, merge): no tokens, cost 0. An agent step ended this way (cancelled) has no
        /// usage to report, so it is stored as unknown, not as zero.
        /// </summary>
        public void End(bool succeeded, string? error)
        {
            var id = Interlocked.Exchange(ref _id, 0);
            _recorder.Finish(id, succeeded, TokenUsage.Zero, 0m, null, error, usageKnown: false);
        }
    }
}
