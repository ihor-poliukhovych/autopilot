using Autopilot.Core.Config;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary>Task 836: <c>task add</c> with and without <c>--parent</c>.</summary>
public sealed class TaskAddGroupTests : IDisposable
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
        var context = new CliContext(TextReader.Null, output, error) { DoctorChecksTools = false };
        var exit = await CliApp.RunAsync([.. args, "--workspace", WorkspacePath], context);
        return (exit, output.ToString(), error.ToString());
    }

    private LocalTaskService Tasks => new(Workspace.Resolve(WorkspacePath, notice: _ => { }), "demo");

    private async Task<TestRepo> AddProjectAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });
        Assert.Equal(0, (await RunAsync("project", "add", "demo", "--repo", repo.Root)).Exit);
        return repo;
    }

    [Fact]
    public async Task Task_add_without_a_parent_lands_in_the_group_of_its_scope_and_says_so()
    {
        using var repo = await AddProjectAsync();

        var first = await RunAsync("task", "add", "fix(gate): x", "--project", "demo");
        var second = await RunAsync("task", "add", "fix(gate): y", "--project", "demo");

        Assert.Equal(0, first.Exit);
        Assert.Contains("Created task 1: fix(gate): x (in group #2 gate)", first.Out);
        Assert.Contains("(in group #2 gate)", second.Out);
        Assert.Equal("gate", Tasks.Get(2)!.Title);
        Assert.Equal(2, Tasks.Get(1)!.ParentNumber);
    }

    [Fact]
    public async Task Task_add_with_a_parent_stays_under_it()
    {
        using var repo = await AddProjectAsync();
        for (var i = 1; i <= 12; i++)
        {
            await RunAsync("task", "add", $"Task {i}", "--project", "demo");
        }

        var added = await RunAsync("task", "add", "fix(gate): x", "--parent", "12", "--project", "demo");

        Assert.Equal(0, added.Exit);
        Assert.Equal(12, Tasks.Get(13)!.ParentNumber);
        Assert.Equal(13, Tasks.List(includeClosed: true).Count); // no "gate" group was made
    }

    [Fact]
    public async Task Task_add_with_an_unknown_parent_creates_no_task()
    {
        using var repo = await AddProjectAsync();

        var added = await RunAsync("task", "add", "fix(gate): x", "--parent", "99", "--project", "demo");

        Assert.NotEqual(0, added.Exit);
        Assert.Contains("There is no task 99 in project demo.", added.Err);
        Assert.Empty(Tasks.List(includeClosed: true));
    }

    [Fact]
    public async Task Task_add_with_auto_group_off_stays_at_the_root()
    {
        using var repo = await AddProjectAsync();
        var data = Workspace.Resolve(WorkspacePath, notice: _ => { }).ProjectFolder("demo");
        ConfigLoader.Save(ConfigLoader.Load(repo.Root, data) with { Tasks = new TasksConfig { AutoGroup = false } }, repo.Root, data);

        var added = await RunAsync("task", "add", "fix(gate): x", "--project", "demo");

        Assert.DoesNotContain("in group", added.Out);
        Assert.Null(Tasks.Get(1)!.ParentNumber);
    }
}
