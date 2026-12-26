using System.Text.Json;
using Autopilot.Core.Pool;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Cli.Tests;

/// <summary>ADR 0263: <c>pool status</c> says that the process of a run lives while its heartbeat is old.</summary>
public sealed class PoolOldHeartbeatCliTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    [Fact]
    public async Task Pool_status_names_the_live_process_and_the_old_heartbeat_and_leaves_the_slot_running()
    {
        var workspace = _temp.Combine("ws");
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}\n" });
        var at = DateTimeOffset.UtcNow.AddMinutes(-30);

        async Task<string> Cli(params string[] args)
        {
            var output = new StringWriter();
            var error = new StringWriter();
            var context = new CliContext(TextReader.Null, output, error)
            {
                DoctorChecksTools = false,
                IsProcessAlive = _ => true,
                ProcessStartedAt = _ => at.AddHours(-1),
                Program = ("autopilot", []),
            };
            Assert.Equal(0, await CliApp.RunAsync([.. args, "--workspace", workspace], context));
            return output.ToString();
        }

        await Cli("project", "add", "demo", "--repo", repo.Root);
        var state = new PoolStateStore(new Ws(workspace), "demo");
        state.Beat(4242, at);
        state.SetSlot("7", "running", "slot 1", at);

        var text = await Cli("pool", "status", "--project", "demo");
        var run = JsonDocument.Parse(await Cli("pool", "status", "--json", "--project", "demo")).RootElement.GetProperty("run");

        Assert.Contains("Pool run: the process is alive but its heartbeat is old (process 4242, last heartbeat ", text, StringComparison.Ordinal);
        Assert.DoesNotContain("interrupted", text, StringComparison.Ordinal);
        Assert.True(run.GetProperty("alive").GetBoolean());
        Assert.True(run.GetProperty("heartbeatOld").GetBoolean());
        Assert.Equal("running", Assert.Single(state.Slots()).State);
    }

    [Fact]
    public async Task Pool_status_notes_a_settings_file_written_after_the_run_started_only_while_a_run_is_alive()
    {
        var workspace = _temp.Combine("ws");
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}\n" });
        var alive = true;

        async Task<string> Cli(params string[] args)
        {
            var output = new StringWriter();
            var context = new CliContext(TextReader.Null, output, new StringWriter())
            {
                DoctorChecksTools = false,
                IsProcessAlive = _ => alive,
                ProcessStartedAt = _ => DateTimeOffset.UtcNow.AddHours(-1),
                Program = ("autopilot", []),
            };
            Assert.Equal(0, await CliApp.RunAsync([.. args, "--workspace", workspace], context));
            return output.ToString();
        }

        await Cli("project", "add", "demo", "--repo", repo.Root);
        var ws = new Ws(workspace);
        var beat = DateTimeOffset.UtcNow.AddSeconds(-5);
        new PoolStateStore(ws, "demo").Beat(4242, beat);
        new PoolRunEventStore(ws, "demo").Append("r", PoolRunEvent.Start, DateTimeOffset.UtcNow.AddMinutes(-10));
        var file = Autopilot.Core.Config.ConfigLoader.ConfigPath(repo.Root, ws.ProjectFolder("demo"));

        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-30));
        var unchanged = await Cli("pool", "status", "--project", "demo");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-2));
        var changed = await Cli("pool", "status", "--project", "demo");
        var json = JsonDocument.Parse(await Cli("pool", "status", "--json", "--project", "demo")).RootElement.GetProperty("run");
        alive = false;
        var notAlive = await Cli("pool", "status", "--project", "demo");

        Assert.DoesNotContain("autopilot.json changed", unchanged, StringComparison.Ordinal);
        Assert.Contains("Note: autopilot.json changed after this pool run started.", changed, StringComparison.Ordinal);
        Assert.Contains("apply from the next pool run", changed, StringComparison.Ordinal);
        Assert.True(json.GetProperty("settingsChangedAfterStart").GetBoolean());
        Assert.DoesNotContain("autopilot.json changed", notAlive, StringComparison.Ordinal);
    }
}
