using Autopilot.Core.Pool;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary>Task 640 (ADR 0087): <c>autopilot project rename</c> in a temp workspace; the real workspace is never opened.</summary>
public sealed class ProjectRenameCommandTests : IDisposable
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

    private async Task<TestRepo> AddProjectAsync(string key)
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}" });
        Assert.Equal(0, (await RunAsync("project", "add", key, "--repo", repo.Root)).Exit);
        Assert.Equal(0, (await RunAsync("task", "add", "A task", "--project", key)).Exit);
        return repo;
    }

    private string Folder(string key) => Path.Combine(WorkspacePath, "projects", key);

    [Fact]
    public async Task Without_yes_the_rename_is_a_dry_run_that_prints_the_move_and_changes_nothing()
    {
        using var repo = await AddProjectAsync("dev-autopilot");

        var dry = await RunAsync("project", "rename", "dev-autopilot", "autopilot");

        Assert.Equal(0, dry.Exit);
        Assert.Contains("Dry run", dry.Out);
        Assert.Contains(Folder("dev-autopilot"), dry.Out);
        Assert.Contains(Folder("autopilot"), dry.Out);
        Assert.Contains("tasks", dry.Out);
        Assert.Contains("--yes", dry.Out);
        Assert.True(Directory.Exists(Folder("dev-autopilot")));
        Assert.False(Directory.Exists(Folder("autopilot")));
        Assert.Contains("dev-autopilot", (await RunAsync("project", "list")).Out);
    }

    [Fact]
    public async Task Rename_with_yes_moves_the_folder_and_the_rows_and_prints_what_moved()
    {
        using var repo = await AddProjectAsync("dev-autopilot");

        var done = await RunAsync("project", "rename", "dev-autopilot", "autopilot", "--yes");

        Assert.Equal(0, done.Exit);
        Assert.Contains("Renamed project dev-autopilot to autopilot", done.Out);
        Assert.Contains("tasks", done.Out);
        Assert.False(Directory.Exists(Folder("dev-autopilot")));
        Assert.True(File.Exists(Path.Combine(Folder("autopilot"), "autopilot.json")));
        var tasks = await RunAsync("task", "list", "--project", "autopilot");
        Assert.Contains("A task", tasks.Out);
        Assert.Equal(string.Empty, tasks.Err);
    }

    [Fact]
    public async Task The_old_key_still_works_with_project_and_says_the_new_key()
    {
        using var repo = await AddProjectAsync("dev-autopilot");
        await RunAsync("project", "rename", "dev-autopilot", "autopilot", "--yes");

        var viaOld = await RunAsync("task", "list", "--project", "dev-autopilot");
        var show = await RunAsync("project", "show", "dev-autopilot");

        Assert.Equal(0, viaOld.Exit);
        Assert.Contains("A task", viaOld.Out);
        Assert.Contains("renamed to \"autopilot\"", viaOld.Err);
        Assert.Contains("--project autopilot", viaOld.Err);
        Assert.Equal(0, show.Exit);
        Assert.Contains("Key:          autopilot", show.Out);
        Assert.Contains("renamed to \"autopilot\"", show.Err);
    }

    [Fact]
    public async Task Rename_is_refused_while_a_run_of_the_project_is_active()
    {
        using var repo = await AddProjectAsync("dev-autopilot");
        using var held = new ProjectRunLock(new Workspace(WorkspacePath), _ => true, () => 4242).Acquire("dev-autopilot", "pool run");

        var refused = await RunAsync("project", "rename", "dev-autopilot", "autopilot", "--yes");

        Assert.NotEqual(0, refused.Exit);
        Assert.Contains("busy", refused.Err);
        Assert.Contains("pool run", refused.Err);
        Assert.True(Directory.Exists(Folder("dev-autopilot")));
        Assert.False(Directory.Exists(Folder("autopilot")));
        Assert.Contains("dev-autopilot", (await RunAsync("project", "list")).Out);
    }

    [Fact]
    public async Task A_rename_to_an_existing_key_is_refused()
    {
        using var first = await AddProjectAsync("dev-autopilot");
        using var second = await AddProjectAsync("autopilot");

        var refused = await RunAsync("project", "rename", "dev-autopilot", "autopilot", "--yes");

        Assert.NotEqual(0, refused.Exit);
        Assert.Contains("already exists", refused.Err);
        Assert.True(Directory.Exists(Folder("dev-autopilot")));
        Assert.True(Directory.Exists(Folder("autopilot")));
    }

    [Fact]
    public async Task An_invalid_new_key_or_an_unknown_old_key_is_refused()
    {
        using var repo = await AddProjectAsync("dev-autopilot");

        var invalid = await RunAsync("project", "rename", "dev-autopilot", "Not Valid", "--yes");
        var unknown = await RunAsync("project", "rename", "ghost", "autopilot", "--yes");

        Assert.NotEqual(0, invalid.Exit);
        Assert.Contains("not valid", invalid.Err);
        Assert.NotEqual(0, unknown.Exit);
        Assert.Contains("There is no project \"ghost\"", unknown.Err);
        Assert.True(Directory.Exists(Folder("dev-autopilot")));
    }
}
