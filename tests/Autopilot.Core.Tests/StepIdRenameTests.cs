using Autopilot.Core.Runs;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Issue 429: the old step ids, states and roles stored in a workspace are rewritten, once, on a copy of old data.</summary>
public sealed class StepIdRenameTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;

    public StepIdRenameTests() => _workspace = new Ws(Path.Combine(_temp, "ws"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private static List<string> Column(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
        {
            values.Add(reader.GetString(0));
        }

        return values;
    }

    [Fact]
    public void The_migration_rewrites_old_stage_words_of_slots_and_jobs_and_a_second_run_changes_nothing()
    {
        using (var connection = _workspace.Open())
        {
            foreach (var (item, stage) in new[] { ("1", "implementer"), ("2", "implementer, slice 2 of 4: title"), ("3", "gate"), ("4", "reviewer round 2"), ("5", "triage"), ("6", "waiting to merge") })
            {
                Db.Execute(connection, "INSERT INTO pool_status (project_key, work_item_id, state, since, stage) VALUES ('p', $i, 'running', '2026-12-01T00:00:00Z', $s)", ("$i", item), ("$s", stage));
            }

            Db.Execute(connection, "ALTER TABLE task_locks DROP COLUMN token");
            Db.Execute(connection, "ALTER TABLE task_locks DROP COLUMN expires_at");
            Db.Execute(connection, "ALTER TABLE project_locks DROP COLUMN token");
            Db.Execute(connection, "ALTER TABLE project_locks DROP COLUMN expires_at");
            Db.Execute(connection, "DELETE FROM schema_version WHERE version >= 37");
        }


        for (var run = 0; run < 2; run++)
        {
            using var connection = _workspace.Open();
            Assert.Equal(
                ["build", "build, slice 2 of 4: title", "approve", "review round 2", "triage", "waiting to merge"],
                Column(connection, "SELECT stage FROM pool_status ORDER BY work_item_id"));
            Assert.Equal(Ws.LatestVersion, Convert.ToInt32(Column(connection, "SELECT MAX(version) FROM schema_version")[0], System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public void A_store_rewrites_old_roles_and_run_states_when_it_opens_the_table_and_does_it_only_once()
    {
        var agentRuns = new AgentRunStore(_workspace, "p");
        var pipelineRuns = new PipelineRunStore(_workspace, "p");
        _ = agentRuns.ForTask("1");
        _ = pipelineRuns.Create("1", DateTimeOffset.UnixEpoch);
        using (var connection = _workspace.Open())
        {
            foreach (var role in new[] { "implementer", "gate", "gate-wait", "publish", "reviewer", "triage" })
            {
                Db.Execute(connection, "INSERT INTO agent_runs (project_key, task_id, role, started_at) VALUES ('p', '1', $r, '2026-12-01T00:00:00Z')", ("$r", role));
            }

            Db.Execute(connection, "UPDATE pipeline_runs SET state = 'Implementing'");
            Db.Execute(connection, "INSERT INTO pipeline_run_events (run_id, at, from_state, to_state) VALUES ('x', '2026-12-01T00:00:00Z', 'Qualified', 'Implementing')");
            Db.Execute(connection, "DELETE FROM schema_version WHERE version > 38");
        }


        for (var run = 0; run < 2; run++)
        {
            var roles = new AgentRunStore(_workspace, "p").ForTask("1").Select(r => r.Role).Order().ToList();
            Assert.Equal(["approve", "approve-wait", "builder", "draft-pr", "reviewer", "triage"], roles);
            _ = new PipelineRunStore(_workspace, "p").Get("none");
            using var connection = _workspace.Open();
            Assert.Equal(["Building"], Column(connection, "SELECT state FROM pipeline_runs"));
            Assert.Equal(["Triaged"], Column(connection, "SELECT from_state FROM pipeline_run_events WHERE from_state IS NOT NULL"));
            Assert.Equal(["Building"], Column(connection, "SELECT to_state FROM pipeline_run_events WHERE to_state <> 'Created'"));
        }
    }
}
