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

        using var stream = typeof(Ws).Assembly.GetManifestResourceStream("Autopilot.Core.Migrations.029-pool-parked-host-failure.sql")!;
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
