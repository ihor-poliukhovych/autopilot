using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Runs;

/// <summary>One pipeline run: the task, its state and when it last changed.</summary>
public sealed record PipelineRun(string Id, string TaskId, RunState State, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public NextStep NextStep => RunStateMachine.NextStepFor(State);
}

/// <summary>One line of a run's event log. <see cref="FromState"/> is null for the creation of the run.</summary>
public sealed record RunEvent(long Id, string RunId, DateTimeOffset At, RunState? FromState, RunState ToState, string? Note);

/// <summary>
/// Stores pipeline runs (table <c>pipeline_runs</c>) and their append-only event log (table <c>pipeline_run_events</c>).
/// The store creates the tables itself, as <see cref="AgentRunStore"/> does, so the schema version stays (D-030).
/// There is no update or delete of an event.
/// </summary>
public sealed class PipelineRunStore(Workspace.Workspace workspace, string projectKey)
{
    private const string CreateTables = """
        CREATE TABLE IF NOT EXISTS pipeline_runs (
            id          TEXT PRIMARY KEY,
            project_key TEXT NOT NULL,
            task_id     TEXT NOT NULL,
            state       TEXT NOT NULL,
            created_at  TEXT NOT NULL,
            updated_at  TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS pipeline_run_events (
            id         INTEGER PRIMARY KEY AUTOINCREMENT,
            run_id     TEXT NOT NULL,
            at         TEXT NOT NULL,
            from_state TEXT NULL,
            to_state   TEXT NOT NULL,
            note       TEXT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_pipeline_run_events_run ON pipeline_run_events (run_id, id);
        """;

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

    public PipelineRun? Get(string runId)
    {
        using var connection = Open();
        return Db.Query(connection, ReadRun,
            "SELECT id, task_id, state, created_at, updated_at FROM pipeline_runs WHERE project_key = $k AND id = $i",
            ("$k", projectKey), ("$i", runId)).FirstOrDefault();
    }

    /// <summary>
    /// Moves the run to <paramref name="to"/> and appends the move to the event log. An illegal move throws
    /// <see cref="IllegalTransitionException"/> and changes nothing; an unknown run throws <see cref="KeyNotFoundException"/>.
    /// </summary>
    public PipelineRun Transition(string runId, RunState to, DateTimeOffset at, string? note = null)
    {
        using var connection = Open();
        var run = Db.Query(connection, ReadRun,
                "SELECT id, task_id, state, created_at, updated_at FROM pipeline_runs WHERE project_key = $k AND id = $i",
                ("$k", projectKey), ("$i", runId)).FirstOrDefault()
            ?? throw new KeyNotFoundException($"No pipeline run {runId}.");
        RunStateMachine.Move(run.State, to);

        // The state is part of the condition, so two writers cannot both move the run from the same state.
        var changed = Db.Execute(connection,
            "UPDATE pipeline_runs SET state = $to, updated_at = $a WHERE project_key = $k AND id = $i AND state = $from",
            ("$to", to.ToString()), ("$a", Db.Stamp(at)), ("$k", projectKey), ("$i", runId), ("$from", run.State.ToString()));
        if (changed == 0)
        {
            throw new IllegalTransitionException(Get(runId)?.State ?? run.State, to);
        }

        AppendEvent(connection, runId, at, run.State, to, note);
        return run with { State = to, UpdatedAt = at };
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

    private SqliteConnection Open()
    {
        var connection = workspace.Open();
        try
        {
            Db.Execute(connection, CreateTables);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static PipelineRun ReadRun(SqliteDataReader r) => new(
        r.GetString(0), r.GetString(1), Enum.Parse<RunState>(r.GetString(2)), Db.ParseStamp(r.GetString(3)), Db.ParseStamp(r.GetString(4)));
}
