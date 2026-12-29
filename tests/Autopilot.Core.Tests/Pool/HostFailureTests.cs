using Autopilot.Core.Git;
using Autopilot.Core.Pool;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

public sealed class HostFailureTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    [Theory]
    [InlineData(-1073741502, true)]
    [InlineData(-1073741510, true)]
    [InlineData(1, false)]
    [InlineData(128, false)]
    public void A_git_error_is_a_host_failure_only_for_the_two_codes(int code, bool host)
    {
        Assert.Equal(host, HostFailures.Is(new GitException($"git add --all failed (exit code {code}): ")));
        Assert.Equal(host, HostFailures.Is(new BranchKeepException("a", "b", $"git branch b a failed (exit code {code}): ")));
    }

    [Fact]
    public void A_kill_by_Autopilot_and_a_kill_from_outside_get_different_texts_and_only_the_second_is_a_host_failure()
    {
        var byAutopilot = AgentTimeout.Message(TimeSpan.FromMinutes(60));
        var outside = AgentKill.Outside("Claude Code", null);

        Assert.Contains("ended by Autopilot (time limit", byAutopilot, StringComparison.Ordinal);
        Assert.True(AgentKill.IsByAutopilot(byAutopilot));
        Assert.False(AgentKill.IsOutside(byAutopilot));
        Assert.False(HostFailures.IsText(byAutopilot));
        Assert.True(AgentTimeout.IsTimeout(byAutopilot));

        Assert.Contains("killed from outside (SIGKILL", outside, StringComparison.Ordinal);
        Assert.Contains("Autopilot did not end it", outside, StringComparison.Ordinal);
        Assert.False(AgentKill.IsByAutopilot(outside));
        Assert.True(HostFailures.IsText(outside));
        Assert.StartsWith(HostFailures.KillPauseReason, HostFailures.ReasonStart(outside), StringComparison.Ordinal);
    }

    [Fact]
    public void The_kill_record_holds_free_memory_pressure_and_the_oom_counter_and_leaves_out_what_the_system_lacks()
    {
        var files = new Dictionary<string, string>
        {
            [KillDiagnostics.MemInfoPath] = "MemTotal:       16384000 kB\nMemFree:  100 kB\nMemAvailable:    8192000 kB\n",
            [KillDiagnostics.PressurePath] = "some avg10=1.50 avg60=0.50 avg300=0.10 total=123\nfull avg10=0.00 avg60=0.00 avg300=0.00 total=0\n",
            [KillDiagnostics.CgroupPath] = "0::/user.slice/app.scope\n",
            [KillDiagnostics.CgroupRoot + "/user.slice/app.scope/memory.events"] = "low 0\nhigh 0\nmax 0\noom 2\noom_kill 2\n",
        };

        var full = new KillDiagnostics(p => files.GetValueOrDefault(p)).Describe();
        Assert.Contains("free memory 8000 MB of 16000 MB", full, StringComparison.Ordinal);
        Assert.Contains("some avg10=1.50", full, StringComparison.Ordinal);
        Assert.Contains("oom_kill counter of the cgroup 2", full, StringComparison.Ordinal);

        files.Remove(KillDiagnostics.PressurePath);
        files.Remove(KillDiagnostics.CgroupPath);
        var partial = new KillDiagnostics(p => files.GetValueOrDefault(p)).Describe();
        Assert.Contains("free memory 8000 MB", partial, StringComparison.Ordinal);
        Assert.DoesNotContain("pressure", partial, StringComparison.Ordinal);
        Assert.DoesNotContain("oom_kill", partial, StringComparison.Ordinal);

        Assert.Equal(string.Empty, new KillDiagnostics(_ => null).Describe());
        Assert.Equal(string.Empty, new KillDiagnostics(_ => throw new IOException("denied")).Describe());
        Assert.DoesNotContain("State of the machine", AgentKill.Outside("Claude Code", string.Empty), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("git add --all failed (exit code -1073741502): ")]
    [InlineData("Interrupted by an unexpected error (GitException): git worktree add failed (exit code -1073741502): ")]
    [InlineData("It failed 2 time(s) and the retries are used up: Claude Code exited with code -1073741510 and no output.")]
    public void An_earlier_park_gets_the_host_code_from_the_migration_and_from_the_text(string reason)
    {
        using var connection = new Ws(_temp).Open();
        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO pool_parked (project_key, work_item_id, category, reason, parked_at, code) VALUES ('demo', '1', NULL, $r, '2026-12-07T08:50:00.0000000+00:00', 'Interrupted')";
            insert.Parameters.AddWithValue("$r", reason);
            insert.ExecuteNonQuery();
        }

        using var stream = typeof(Ws).Assembly.GetManifestResourceStream("Autopilot.Core.Migrations.030-pool-parked-host-failure.sql")!;
        using var script = new StreamReader(stream);
        using (var update = connection.CreateCommand())
        {
            update.CommandText = script.ReadToEnd();
            update.ExecuteNonQuery();
        }

        using var read = connection.CreateCommand();
        read.CommandText = "SELECT code FROM pool_parked";
        var code = (string)read.ExecuteScalar()!;
        Assert.Equal(ParkCodes.Name(ParkCode.HostFailure), code);
        Assert.Equal(ParkCode.HostFailure, ParkCodes.Infer(reason));
        Assert.Equal(PoolParkedRecheck.Cause.Infrastructure, PoolParkedRecheck.Classify(new ParkedTask("1", null, reason, DateTimeOffset.UnixEpoch, code), [], []));
    }
}
