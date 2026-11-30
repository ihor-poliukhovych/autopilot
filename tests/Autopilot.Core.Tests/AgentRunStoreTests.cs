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
        _store.Start("12", AgentRunRoles.Implementer, null, null, null, T0);

        var run = Assert.Single(_store.ForTask("12"));
        Assert.True(run.Running);
        Assert.Null(run.EndedAt);
        Assert.Null(run.Succeeded);
        Assert.Null(run.CostUsd);
        Assert.Equal(TokenUsage.Zero, run.Usage);
        Assert.Equal("implementer", run.Name);
    }

    [Fact]
    public void Runs_come_back_oldest_first_per_task_and_project_and_pipeline_run()
    {
        _store.Start("12", AgentRunRoles.Gate, null, 1, "run-a", T0.AddMinutes(5));
        _store.Start("12", AgentRunRoles.Triage, null, null, "run-a", T0);
        _store.Start("13", AgentRunRoles.Triage, null, null, "run-b", T0);
        new AgentRunStore(_workspace, "other").Start("12", AgentRunRoles.Triage, null, null, "run-a", T0);

        Assert.Equal([AgentRunRoles.Triage, AgentRunRoles.Gate], _store.ForTask("12").Select(r => r.Role));
        Assert.Equal(["12", "12"], _store.ForPipelineRun("run-a").Select(r => r.TaskId));
        Assert.Empty(_store.ForTask("99"));
    }

    [Fact]
    public void Totals_add_tokens_and_cost_and_count_the_runs_without_a_cost()
    {
        var a = _store.Start("12", AgentRunRoles.Triage, null, null, null, T0);
        _store.Finish(a, T0.AddMinutes(1), true, new TokenUsage(100, 50, 10, 5), 0.25m, null, null);
        var b = _store.Start("12", AgentRunRoles.Implementer, 1, 1, null, T0.AddMinutes(1));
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
        Assert.Equal(18L, Convert.ToInt64(command.ExecuteScalar()));
        Assert.Equal(18, Ws.LatestVersion);
    }

    [Fact]
    public void The_recorder_never_throws_and_writes_start_and_end()
    {
        var recorder = new AgentRunRecorder(_store) { PipelineRunId = () => "run-x", Attempt = _ => 2 };
        var scope = recorder.Begin("12", AgentRunRoles.Implementer, 1);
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
        broken.Begin("12", AgentRunRoles.Gate).End(true, null);
    }
}
