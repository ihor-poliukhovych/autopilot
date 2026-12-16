using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Runs;

/// <summary>
/// One run of a task: the task, its state and when it last changed. <see cref="Attempt"/> counts the task's runs from 1,
/// <see cref="PoolRunId"/> is the pool run that did it, <see cref="EndedReason"/> says why the attempt ended (all null
/// for a run made by <see cref="PipelineRunStore.Create"/>).
/// </summary>
public sealed record PipelineRun(string Id, string TaskId, RunState State, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    int? Attempt = null, string? PoolRunId = null, string? EndedReason = null)
{
    public NextStep NextStep => RunStateMachine.NextStepFor(State);
}

/// <summary>The lease of a run: one owner, the last heartbeat and when the lease ends.</summary>
public sealed record RunLease(string RunId, string Owner, DateTimeOffset TakenAt, DateTimeOffset HeartbeatAt, DateTimeOffset ExpiresAt)
{
    public bool IsValidAt(DateTimeOffset now) => now < ExpiresAt;
}

/// <summary>One line of a run's event log. <see cref="FromState"/> is null for the creation of the run.</summary>
public sealed record RunEvent(long Id, string RunId, DateTimeOffset At, RunState? FromState, RunState ToState, string? Note);

/// <summary>
/// Stores pipeline runs (table <c>pipeline_runs</c>) and their append-only event log (table <c>pipeline_run_events</c>).
/// The tables are made by a numbered migration (ADR 0201).
/// There is no update or delete of an event.
/// </summary>
public sealed class PipelineRunStore(Workspace.Workspace workspace, string projectKey)
{
    /// <summary>
    /// Takes the lease of a run for <paramref name="owner"/> until <paramref name="at"/> + <paramref name="duration"/>.
    /// Returns null when another owner holds a valid lease, when the run is finished or when it does not exist.
    /// The same owner taking it again extends it. An expired lease can be taken by anyone.
    /// </summary>
    public RunLease? TryTakeLease(string runId, string owner, DateTimeOffset at, TimeSpan duration)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        RequirePositive(duration);
        using var connection = Open();
        var run = ReadRunOn(connection, runId);
        if (run is null || RunStateMachine.IsTerminal(run.State))
        {
            return null;
        }

        var current = ReadLease(connection, runId);
        var expires = at + duration;
        if (current is null)
        {
            var inserted = Db.Execute(connection,
                "INSERT OR IGNORE INTO pipeline_run_leases (run_id, owner, taken_at, heartbeat_at, expires_at) VALUES ($r, $o, $a, $a, $e)",
                ("$r", runId), ("$o", owner), ("$a", Db.Stamp(at)), ("$e", Db.Stamp(expires)));
            return inserted == 1 ? new RunLease(runId, owner, at, at, expires) : null;
        }

        if (current.Owner != owner && current.IsValidAt(at))
        {
            return null;
        }

        var takenAt = current.Owner == owner ? current.TakenAt : at;
        // The old expiry and owner are part of the condition, so two takers cannot both win the same lease.
        var changed = Db.Execute(connection,
            "UPDATE pipeline_run_leases SET owner = $o, taken_at = $t, heartbeat_at = $a, expires_at = $e "
            + "WHERE run_id = $r AND owner = $old AND expires_at = $oldExp",
            ("$o", owner), ("$t", Db.Stamp(takenAt)), ("$a", Db.Stamp(at)), ("$e", Db.Stamp(expires)),
            ("$r", runId), ("$old", current.Owner), ("$oldExp", Db.Stamp(current.ExpiresAt)));
        return changed == 1 ? new RunLease(runId, owner, takenAt, at, expires) : null;
    }

    /// <summary>
    /// A heartbeat from the lease owner: extends the lease to <paramref name="at"/> + <paramref name="duration"/>.
    /// Returns null when the caller is not the owner or the lease has already expired (it must take the lease again).
    /// </summary>
    public RunLease? Heartbeat(string runId, string owner, DateTimeOffset at, TimeSpan duration)
    {
        RequirePositive(duration);
        using var connection = Open();
        var current = ReadLease(connection, runId);
        if (current is null || current.Owner != owner || !current.IsValidAt(at))
        {
            return null;
        }

        var expires = at + duration;
        var changed = Db.Execute(connection,
            "UPDATE pipeline_run_leases SET heartbeat_at = $a, expires_at = $e WHERE run_id = $r AND owner = $o AND expires_at = $oldExp",
            ("$a", Db.Stamp(at)), ("$e", Db.Stamp(expires)), ("$r", runId), ("$o", owner), ("$oldExp", Db.Stamp(current.ExpiresAt)));
        return changed == 1 ? current with { HeartbeatAt = at, ExpiresAt = expires } : null;
    }

    /// <summary>Gives the lease up. Only the owner can; returns whether a lease was released.</summary>
    public bool ReleaseLease(string runId, string owner)
    {
        using var connection = Open();
        return Db.Execute(connection, "DELETE FROM pipeline_run_leases WHERE run_id = $r AND owner = $o", ("$r", runId), ("$o", owner)) == 1;
    }

    /// <summary>The lease of a run, valid or not; null when it was never taken or was released.</summary>
    public RunLease? GetLease(string runId)
    {
        using var connection = Open();
        return ReadLease(connection, runId);
    }

    /// <summary>
    /// Whether a run is stalled: it is not finished, a worker took its lease, and that worker's last heartbeat
    /// is older than <paramref name="timeout"/>. A run nobody has started, a waiting run and a released lease are not stalled.
    /// </summary>
    public bool IsStalled(string runId, DateTimeOffset now, TimeSpan timeout)
    {
        using var connection = Open();
        var run = ReadRunOn(connection, runId);
        return run is not null && IsStalled(run, ReadLease(connection, runId), now, timeout);
    }

    /// <summary>The stalled runs of the project, oldest first.</summary>
    public IReadOnlyList<PipelineRun> StalledRuns(DateTimeOffset now, TimeSpan timeout)
    {
        using var connection = Open();
        var runs = Db.Query(connection, ReadRun,
            "SELECT " + RunColumns + " FROM pipeline_runs WHERE project_key = $k ORDER BY created_at", ("$k", projectKey));
        return runs.Where(r => IsStalled(r, ReadLease(connection, r.Id), now, timeout)).ToList();
    }

    private static bool IsStalled(PipelineRun run, RunLease? lease, DateTimeOffset now, TimeSpan timeout) =>
        lease is not null
        && !RunStateMachine.EndsAttempt(run.State)
        && now - lease.HeartbeatAt > timeout;

    private static void RequirePositive(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "A lease or timeout must be longer than zero.");
        }
    }

    private PipelineRun? ReadRunOn(SqliteConnection connection, string runId) =>
        Db.Query(connection, ReadRun,
            "SELECT " + RunColumns + " FROM pipeline_runs WHERE project_key = $k AND id = $i",
            ("$k", projectKey), ("$i", runId)).FirstOrDefault();

    private RunLease? ReadLease(SqliteConnection connection, string runId) =>
        Db.Query(connection,
            r => new RunLease(r.GetString(0), r.GetString(1), Db.ParseStamp(r.GetString(2)), Db.ParseStamp(r.GetString(3)), Db.ParseStamp(r.GetString(4))),
            "SELECT l.run_id, l.owner, l.taken_at, l.heartbeat_at, l.expires_at FROM pipeline_run_leases l "
            + "JOIN pipeline_runs r ON r.id = l.run_id WHERE r.project_key = $k AND l.run_id = $i",
            ("$k", projectKey), ("$i", runId)).FirstOrDefault();

    /// <summary>Starts a run in <see cref="RunState.Created"/> and logs its creation.</summary>
    public PipelineRun Create(string taskId, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        var id = Guid.NewGuid().ToString("N")[..12];
        using var connection = Open();
        Db.Execute(connection,
            "INSERT INTO pipeline_runs (id, project_key, task_id, state, created_at, updated_at) VALUES ($i, $k, $t, $s, $a, $a)",
            ("$i", id), ("$k", projectKey), ("$t", taskId), ("$s", RunState.Created.ToString()), ("$a", Db.Stamp(at)));
        AppendEvent(connection, id, at, null, RunState.Created, null);
        return new PipelineRun(id, taskId, RunState.Created, at, at);
    }

    /// <summary>
    /// Starts the run of one pool attempt at a task: a new row in <see cref="RunState.Created"/> whose attempt number is one
    /// more than the task's runs so far. A retry or a new pick of the task is a new run, never a reused one.
    /// </summary>
    public PipelineRun CreateForAttempt(string taskId, string? poolRunId, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        var id = Guid.NewGuid().ToString("N")[..12];
        using var connection = Open();
        var attempt = Db.Query(connection, r => r.GetInt32(0),
            "SELECT COUNT(*) + 1 FROM pipeline_runs WHERE project_key = $k AND task_id = $t", ("$k", projectKey), ("$t", taskId))[0];
        Db.Execute(connection,
            "INSERT INTO pipeline_runs (id, project_key, task_id, state, created_at, updated_at, attempt, pool_run_id) VALUES ($i, $k, $t, $s, $a, $a, $n, $p)",
            ("$i", id), ("$k", projectKey), ("$t", taskId), ("$s", RunState.Created.ToString()), ("$a", Db.Stamp(at)), ("$n", attempt), ("$p", poolRunId));
        AppendEvent(connection, id, at, null, RunState.Created, null);
        return new PipelineRun(id, taskId, RunState.Created, at, at, attempt, poolRunId);
    }

    /// <summary>The newest run of a task, or null when it has none.</summary>
    public PipelineRun? Current(string taskId) => ForTask(taskId).LastOrDefault();

    /// <summary>The runs of a task, oldest first.</summary>
    public IReadOnlyList<PipelineRun> ForTask(string taskId)
    {
        using var connection = Open();
        return Db.Query(connection, ReadRun,
            "SELECT " + RunColumns + " FROM pipeline_runs WHERE project_key = $k AND task_id = $t ORDER BY created_at, rowid",
            ("$k", projectKey), ("$t", taskId));
    }

    /// <summary>The newest run of every task of the project, by task id (one query, for the lists of the pages).</summary>
    public IReadOnlyDictionary<string, PipelineRun> CurrentByTask()
    {
        using var connection = Open();
        var runs = Db.Query(connection, ReadRun,
            "SELECT " + RunColumns + " FROM pipeline_runs WHERE project_key = $k ORDER BY created_at, rowid", ("$k", projectKey));
        var result = new Dictionary<string, PipelineRun>(StringComparer.Ordinal);
        foreach (var run in runs)
        {
            result[run.TaskId] = run;
        }

        return result;
    }

    public PipelineRun? Get(string runId)
    {
        using var connection = Open();
        return Db.Query(connection, ReadRun,
            "SELECT " + RunColumns + " FROM pipeline_runs WHERE project_key = $k AND id = $i",
            ("$k", projectKey), ("$i", runId)).FirstOrDefault();
    }

    /// <summary>
    /// Moves the run to <paramref name="to"/> and appends the move to the event log. An illegal move throws
    /// <see cref="IllegalTransitionException"/> and changes nothing; an unknown run throws <see cref="KeyNotFoundException"/>.
    /// </summary>
    public PipelineRun Transition(string runId, RunState to, DateTimeOffset at, string? note = null, string? endedReason = null)
    {
        using var connection = Open();
        var run = Db.Query(connection, ReadRun,
                "SELECT " + RunColumns + " FROM pipeline_runs WHERE project_key = $k AND id = $i",
                ("$k", projectKey), ("$i", runId)).FirstOrDefault()
            ?? throw new KeyNotFoundException($"No pipeline run {runId}.");
        RunStateMachine.Move(run.State, to);

        // The state is part of the condition, so two writers cannot both move the run from the same state.
        var changed = Db.Execute(connection,
            "UPDATE pipeline_runs SET state = $to, updated_at = $a, ended_reason = COALESCE($er, ended_reason) WHERE project_key = $k AND id = $i AND state = $from",
            ("$to", to.ToString()), ("$a", Db.Stamp(at)), ("$er", endedReason), ("$k", projectKey), ("$i", runId), ("$from", run.State.ToString()));
        if (changed == 0)
        {
            throw new IllegalTransitionException(Get(runId)?.State ?? run.State, to);
        }

        AppendEvent(connection, runId, at, run.State, to, note);
        return run with { State = to, UpdatedAt = at, EndedReason = endedReason ?? run.EndedReason };
    }

    /// <summary>
    /// ADR 0202, amendment: continues a run that a person stopped (pause now, Ctrl+C). It is the one move out of a terminal
    /// state: <see cref="RunState.Stopped"/> goes back to the state it was stopped in (the event log says which), the end
    /// reason is cleared and the event log gets the move. Returns null when the run is not stopped.
    /// </summary>
    public PipelineRun? Resume(string runId, DateTimeOffset at)
    {
        var run = Get(runId);
        if (run is not { State: RunState.Stopped })
        {
            return null;
        }

        var back = Events(runId).LastOrDefault(e => e.ToState == RunState.Stopped)?.FromState ?? RunState.Created;
        if (back is RunState.Stopped || RunStateMachine.IsTerminal(back))
        {
            back = RunState.Created;
        }

        using var connection = Open();
        var changed = Db.Execute(connection,
            "UPDATE pipeline_runs SET state = $to, updated_at = $a, ended_reason = NULL WHERE project_key = $k AND id = $i AND state = $from",
            ("$to", back.ToString()), ("$a", Db.Stamp(at)), ("$k", projectKey), ("$i", runId), ("$from", RunState.Stopped.ToString()));
        if (changed == 0)
        {
            return null;
        }

        AppendEvent(connection, runId, at, RunState.Stopped, back, "Continued after a stop.");
        return run with { State = back, UpdatedAt = at, EndedReason = null };
    }

    /// <summary>
    /// Appends a note to the event log without moving the run (the event's from and to state are the current state).
    /// Used to record that a side effect, such as a posted comment, happened.
    /// </summary>
    public RunEvent Annotate(string runId, DateTimeOffset at, string note)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(note);
        var run = Get(runId) ?? throw new KeyNotFoundException($"No pipeline run {runId}.");
        using var connection = Open();
        AppendEvent(connection, runId, at, run.State, run.State, note);
        return Events(runId)[^1];
    }

    /// <summary>The event log of a run, oldest first.</summary>
    public IReadOnlyList<RunEvent> Events(string runId)
    {
        using var connection = Open();
        return Db.Query(connection,
            r => new RunEvent(r.GetInt64(0), r.GetString(1), Db.ParseStamp(r.GetString(2)),
                r.IsDBNull(3) ? null : Enum.Parse<RunState>(r.GetString(3)), Enum.Parse<RunState>(r.GetString(4)), Db.StringOrNull(r, 5)),
            "SELECT e.id, e.run_id, e.at, e.from_state, e.to_state, e.note FROM pipeline_run_events e "
            + "JOIN pipeline_runs r ON r.id = e.run_id WHERE r.project_key = $k AND e.run_id = $i ORDER BY e.id",
            ("$k", projectKey), ("$i", runId));
    }

    private static void AppendEvent(SqliteConnection connection, string runId, DateTimeOffset at, RunState? from, RunState to, string? note) =>
        Db.Execute(connection,
            "INSERT INTO pipeline_run_events (run_id, at, from_state, to_state, note) VALUES ($r, $a, $f, $t, $n)",
            ("$r", runId), ("$a", Db.Stamp(at)), ("$f", from?.ToString()), ("$t", to.ToString()), ("$n", note));

    private SqliteConnection Open() => workspace.Open();

    private const string RunColumns = "id, task_id, state, created_at, updated_at, attempt, pool_run_id, ended_reason";

    private static PipelineRun ReadRun(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), Enum.Parse<RunState>(r.GetString(2)), Db.ParseStamp(r.GetString(3)), Db.ParseStamp(r.GetString(4)),
        r.IsDBNull(5) ? null : r.GetInt32(5), Db.StringOrNull(r, 6), Db.StringOrNull(r, 7));
}
