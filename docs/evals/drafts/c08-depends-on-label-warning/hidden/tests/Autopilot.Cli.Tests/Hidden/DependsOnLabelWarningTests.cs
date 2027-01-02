using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests.Hidden;

/// <summary>Hidden acceptance tests of case c08: what "task label" says about depends-on in a project with local tasks.</summary>
public sealed class DependsOnLabelWarningTests : IDisposable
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

    private Autopilot.Core.Tasks.LocalTaskService Tasks() => new(new Autopilot.Core.Workspace.Workspace(_temp.Combine("ws")), "demo");

    private async Task<TestRepo> AddLocalProjectAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });
        Assert.Equal(0, (await RunAsync("project", "add", "demo", "--repo", repo.Root)).Exit);
        return repo;
    }

    [Fact]
    public async Task Depends_on_takes_a_task_number_in_a_local_project_also_on_a_task_imported_from_github()
    {
        using var repo = await AddLocalProjectAsync();
        Tasks().Import(new Autopilot.Core.Tasks.TaskImport("github:acme/app#1234", "From GitHub", "", [], false));
        Tasks().Import(new Autopilot.Core.Tasks.TaskImport("github:acme/app#1226", "Base", "", [], false));

        var known = await RunAsync("task", "label", "1", "--add", "depends-on:2", "--project", "demo");
        var unknown = await RunAsync("task", "label", "1", "--add", "depends-on:77", "--project", "demo");

        Assert.Equal(0, known.Exit);
        Assert.Equal("", known.Err);
        Assert.Equal(0, unknown.Exit);
        Assert.Contains("no task 77", unknown.Err);
        Assert.DoesNotContain("tracker id", unknown.Err);
        Assert.Contains("depends-on:77", Tasks().Get(1)!.Labels);
    }

    [Fact]
    public async Task A_label_on_a_github_copy_is_not_said_to_follow_a_tracker()
    {
        using var repo = await AddLocalProjectAsync();
        Tasks().Import(new Autopilot.Core.Tasks.TaskImport("github:acme/app#5", "From GitHub", "", [], false));

        var result = await RunAsync("task", "label", "1", "--add", "ui", "--project", "demo");

        Assert.Equal(0, result.Exit);
        Assert.Equal("", result.Err);
        Assert.Contains("ui", Tasks().Get(1)!.Labels);
    }
}
