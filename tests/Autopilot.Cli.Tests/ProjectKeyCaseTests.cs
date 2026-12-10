using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary>Issue 453: --project matches registered keys without regard to letter case and lists them on a miss. Temp workspace only.</summary>
public sealed class ProjectKeyCaseTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string WorkspacePath => _temp.Combine("ws");

    private async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await CliApp.RunAsync([.. args, "--workspace", WorkspacePath], new CliContext(TextReader.Null, output, error) { DoctorChecksTools = false, IsProcessAlive = _ => true });
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task A_key_in_another_letter_case_selects_the_registered_project()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });
        Assert.Equal(0, (await RunAsync("project", "add", "myapp", "--repo", repo.Root)).Exit);

        var added = await RunAsync("task", "add", "A task", "--project", "MyApp");
        var listed = await RunAsync("task", "list", "--project", "MYAPP");

        Assert.Equal(0, added.Exit);
        Assert.Equal(0, listed.Exit);
        Assert.Contains("A task", listed.Out);
    }

    [Fact]
    public async Task An_unknown_key_prints_the_registered_keys()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });
        Assert.Equal(0, (await RunAsync("project", "add", "myapp", "--repo", repo.Root)).Exit);
        Assert.Equal(0, (await RunAsync("project", "add", "other-app", "--repo", repo.Root)).Exit);

        var result = await RunAsync("task", "list", "--project", "Ghost");

        Assert.NotEqual(0, result.Exit);
        Assert.Contains("There is no project \"Ghost\"", result.Err);
        Assert.Contains("Registered projects: myapp, other-app.", result.Err);
    }
}
