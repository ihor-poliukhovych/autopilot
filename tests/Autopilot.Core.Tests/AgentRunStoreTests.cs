using Autopilot.Core.Runs;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

public sealed class AgentRunStoreTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly AgentRunStore _store;
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);

    public AgentRunStoreTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _store = new AgentRunStore(_workspace, "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    [Fact]
    public void Start_then_finish_stores_every_field()
    {
        var id = _store.Start("12", AgentRunRoles.Reviewer, 2, 1, "run-a", T0);
        _store.Finish(id, T0.AddMinutes(3), true, new TokenUsage(100, 50, 10, 5), 0.0123m, "claude-model", null);

        var run = Assert.Single(_store.ForTask("12"));
        Assert.Equal(id, run.Id);
        Assert.Equal("12", run.TaskId);
        Assert.Equal("run-a", run.PipelineRunId);
        Assert.Equal(AgentRunRoles.Reviewer, run.Role);
        Assert.Equal(2, run.Round);
        Assert.Equal(1, run.Attempt);
        Assert.Equal(T0, run.StartedAt);
        Assert.Equal(T0.AddMinutes(3), run.EndedAt);
        Assert.True(run.Succeeded);
        Assert.Equal(new TokenUsage(100, 50, 10, 5), run.Usage);
        Assert.Equal(0.0123m, run.CostUsd);
        Assert.Equal("claude-model", run.Model);
        Assert.Null(run.Error);
        Assert.Equal("reviewer round 2", run.Name);
        Assert.False(run.Running);
    }

    [Fact]
    public void A_started_run_without_an_end_is_running_and_has_no_cost()
    {
        _store.Start("12", AgentRunRoles.Builder, null, null, null, T0);

        var run = Assert.Single(_store.ForTask("12"));
        Assert.True(run.Running);
        Assert.Null(run.EndedAt);
        Assert.Null(run.Succeeded);
        Assert.Null(run.CostUsd);
        Assert.Equal(TokenUsage.Zero, run.Usage);
        Assert.Equal("builder", run.Name);
    }

    [Fact]
    public void Runs_come_back_oldest_first_per_task_and_project_and_pipeline_run()
    {
        _store.Start("12", AgentRunRoles.Approve, null, 1, "run-a", T0.AddMinutes(5));
        _store.Start("12", AgentRunRoles.Triage, null, null, "run-a", T0);
        _store.Start("13", AgentRunRoles.Triage, null, null, "run-b", T0);
        new AgentRunStore(_workspace, "other").Start("12", AgentRunRoles.Triage, null, null, "run-a", T0);

        Assert.Equal([AgentRunRoles.Triage, AgentRunRoles.Approve], _store.ForTask("12").Select(r => r.Role));
        Assert.Equal(["12", "12"], _store.ForPipelineRun("run-a").Select(r => r.TaskId));
        Assert.Empty(_store.ForTask("99"));
    }

    [Fact]
    public void Totals_add_tokens_and_cost_and_count_the_runs_without_a_cost()
    {
        var a = _store.Start("12", AgentRunRoles.Triage, null, null, null, T0);
        _store.Finish(a, T0.AddMinutes(1), true, new TokenUsage(100, 50, 10, 5), 0.25m, null, null);
        var b = _store.Start("12", AgentRunRoles.Builder, 1, 1, null, T0.AddMinutes(1));
        _store.Finish(b, T0.AddMinutes(9), false, new TokenUsage(1000, 500, 100, 50), null, null, "boom");

        var totals = AgentRunStore.Total(_store.ForTask("12"));

        Assert.Equal(2, totals.Runs);
        Assert.Equal(new TokenUsage(1100, 550, 110, 55), totals.Usage);
        Assert.Equal(0.25m, totals.CostUsd);
        Assert.Equal(1, totals.RunsWithoutCost);
        Assert.Equal(AgentRunTotals.Zero, AgentRunStore.Total([]));
    }

    [Fact]
    public void The_table_needs_no_schema_version_so_an_older_binary_still_opens_the_workspace()
    {
        _store.Start("12", AgentRunRoles.Triage, null, null, null, T0);

        using var connection = _workspace.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT MAX(version) FROM schema_version";
        Assert.Equal((long)Ws.LatestVersion, Convert.ToInt64(command.ExecuteScalar()));
        Assert.True(Ws.LatestVersion >= 39);
    }

    [Fact]
    public void A_step_with_no_usage_is_stored_as_unknown_and_adds_nothing_to_the_totals_which_say_they_are_incomplete()
    {
        var recorder = new AgentRunRecorder(_store);
        var known = recorder.Begin("12", AgentRunRoles.Builder, 1, slice: 1);
        known.End(new AgentRunResult(true, "ok", null, 1, new TokenUsage(100, 50, 10, 5), TimeSpan.Zero, "m", null, 0.5m, ContextTokens: 42_000));
        var unknown = recorder.Begin("12", AgentRunRoles.Builder, 2, slice: 1);
        unknown.End(new AgentRunResult(true, "ok", null, 1, TokenUsage.Zero, TimeSpan.Zero, "m", null));
        recorder.Begin("12", AgentRunRoles.Approve).End(true, null);

        var runs = _store.ForTask("12");

        Assert.True(runs[0].UsageKnown);
        Assert.Equal(new TokenUsage(100, 50, 10, 5), runs[0].Usage);
        Assert.Equal(42_000, runs[0].ContextTokens);
        Assert.False(runs[1].UsageKnown);
        Assert.True(runs[1].UsageUnknown);
        Assert.Null(runs[1].ContextTokens);
        Assert.False(runs[2].UsageUnknown); // a harness step uses no agent: nothing is missing
        var totals = AgentRunStore.Total(runs);
        Assert.Equal(new TokenUsage(100, 50, 10, 5), totals.Usage);
        Assert.Equal(1, totals.RunsWithUnknownUsage);
        Assert.False(totals.UsageComplete);

        var slice = Assert.Single(AgentRunStore.SliceTotals(runs));
        Assert.Equal(1, slice.Slice);
        Assert.Equal(new TokenUsage(100, 50, 10, 5), slice.Totals.Usage);
        Assert.Equal(1, slice.Totals.RunsWithUnknownUsage);
        Assert.Equal(42_000, slice.MaxContextTokens);
    }

    [Fact]
    public void A_green_test_step_uses_no_agent_and_does_not_make_the_total_incomplete()
    {
        var recorder = new AgentRunRecorder(_store);
        recorder.Begin("13", AgentRunRoles.Builder, 1, slice: 1)
            .End(new AgentRunResult(true, "ok", null, 1, new TokenUsage(100, 50, 10, 5), TimeSpan.Zero, "m", null));
        recorder.Begin("13", AgentRunRoles.GreenTest).End(true, null);

        var runs = _store.ForTask("13");

        Assert.False(runs[1].UsageUnknown);
        var totals = AgentRunStore.Total(runs);
        Assert.Equal(0, totals.RunsWithUnknownUsage);
        Assert.True(totals.UsageComplete);
    }

    [Fact]
    public void A_table_without_the_new_columns_keeps_working_and_gets_them_added_without_a_migration()
    {
        using (var connection = _workspace.Open())
        {
            using var create = connection.CreateCommand();
            create.CommandText = """
                DROP TABLE agent_runs;
                DELETE FROM schema_version WHERE version > 38;
                CREATE TABLE agent_runs (
                    id INTEGER PRIMARY KEY AUTOINCREMENT, project_key TEXT NOT NULL, task_id TEXT NOT NULL, pipeline_run_id TEXT NULL,
                    role TEXT NOT NULL, round INTEGER NULL, attempt INTEGER NULL, started_at TEXT NOT NULL, ended_at TEXT NULL,
                    succeeded INTEGER NULL, input_tokens INTEGER NOT NULL DEFAULT 0, output_tokens INTEGER NOT NULL DEFAULT 0,
                    cache_read_tokens INTEGER NOT NULL DEFAULT 0, cache_creation_tokens INTEGER NOT NULL DEFAULT 0,
                    cost_usd REAL NULL, model TEXT NULL, error TEXT NULL);
                INSERT INTO agent_runs (project_key, task_id, role, started_at, ended_at, succeeded, input_tokens, output_tokens)
                    VALUES ('demo', '12', 'implementer', '2026-11-29T10:00:00.0000000+00:00', '2026-11-29T10:05:00.0000000+00:00', 1, 70, 30);
                INSERT INTO agent_runs (project_key, task_id, role, started_at, ended_at, succeeded)
                    VALUES ('demo', '12', 'reviewer', '2026-11-29T10:06:00.0000000+00:00', '2026-11-29T10:07:00.0000000+00:00', 1);
                INSERT INTO agent_runs (project_key, task_id, role, started_at, ended_at, succeeded)
                    VALUES ('demo', '12', 'gate', '2026-11-29T10:08:00.0000000+00:00', '2026-11-29T10:09:00.0000000+00:00', 1);
                """;
            create.ExecuteNonQuery();
        }

        var runs = _store.ForTask("12");

        Assert.Equal(3, runs.Count);
        Assert.Equal(new TokenUsage(70, 30, 0, 0), runs[0].Usage);
        Assert.True(runs[0].UsageKnown);
        Assert.Null(runs[0].ContextTokens);
        Assert.Null(runs[0].Slice);
        Assert.True(runs[1].UsageUnknown); // an old agent step with no tokens at all is unknown, not zero
        Assert.False(runs[2].UsageUnknown);
        Assert.True(Ws.LatestVersion >= 39);

        var id = _store.Start("12", AgentRunRoles.Builder, 1, null, null, T0, slice: 3);
        _store.Finish(id, T0.AddMinutes(1), true, new TokenUsage(1, 2, 3, 4), null, null, null, contextTokens: 9);
        var added = _store.ForTask("12").Single(r => r.Id == id);
        Assert.Equal(3, added.Slice);
        Assert.Equal(9, added.ContextTokens);
    }

    [Fact]
    public void The_recorder_never_throws_and_writes_start_and_end()
    {
        var recorder = new AgentRunRecorder(_store) { PipelineRunId = () => "run-x", Attempt = _ => 2 };
        var scope = recorder.Begin("12", AgentRunRoles.Builder, 1);
        Assert.True(Assert.Single(_store.ForTask("12")).Running);

        scope.End(new AgentRunResult(true, "ok", null, 1, new TokenUsage(1, 2, 3, 4), TimeSpan.Zero, "m", null, 0.5m));

        var run = Assert.Single(_store.ForTask("12"));
        Assert.False(run.Running);
        Assert.Equal("run-x", run.PipelineRunId);
        Assert.Equal(2, run.Attempt);
        Assert.Equal(0.5m, run.CostUsd);

        // A workspace that cannot be opened: nothing is written and nothing is thrown.
        var file = Path.Combine(_temp, "not-a-folder");
        File.WriteAllText(file, "x");
        var broken = new AgentRunRecorder(new AgentRunStore(new Ws(file), "demo"));
        broken.Begin("12", AgentRunRoles.Approve).End(true, null);
    }
}
