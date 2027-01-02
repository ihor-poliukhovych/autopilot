using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests.Hidden;

/// <summary>Hidden acceptance test of case c09: "task list --json" and "task show --json" say "queued" for a task that waits in the pool.</summary>
public sealed class QueuedTaskPoolStateTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error) { DoctorChecksTools = false };
        var exit = await CliApp.RunAsync([.. args, "--workspace", _temp.Combine("ws")], context);
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task A_task_that_waits_in_the_pool_is_queued_and_a_task_that_is_not_in_it_is_none()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });
        Assert.Equal(0, (await RunAsync("project", "add", "demo", "--repo", repo.Root)).Exit);
        Assert.Equal(0, (await RunAsync("task", "add", "A waiting task", "--project", "demo")).Exit);

        using var before = JsonDocument.Parse((await RunAsync("task", "list", "--json", "--project", "demo")).Out);
        Assert.Equal("none", Assert.Single(before.RootElement.EnumerateArray()).GetProperty("poolState").GetString());

        Assert.Equal(0, (await RunAsync("pool", "add", "1", "--project", "demo")).Exit);

        using var list = JsonDocument.Parse((await RunAsync("task", "list", "--json", "--project", "demo")).Out);
        using var show = JsonDocument.Parse((await RunAsync("task", "show", "1", "--json", "--project", "demo")).Out);
        Assert.Equal("queued", Assert.Single(list.RootElement.EnumerateArray()).GetProperty("poolState").GetString());
        Assert.Equal("queued", show.RootElement.GetProperty("task").GetProperty("poolState").GetString());
    }
}
