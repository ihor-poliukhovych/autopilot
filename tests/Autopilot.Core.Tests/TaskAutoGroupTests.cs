using Autopilot.Core.Config;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 836: the on-create rule that puts a new task in the group of its title scope.</summary>
public sealed class TaskAutoGroupTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("autopilot-autogroup-").FullName;

    private LocalTaskService Project(bool? autoGroup = null, string source = ProjectRegistry.LocalSource, string? config = null)
    {
        var workspace = new Workspace.Workspace(Path.Combine(_temp, "ws"));
        var repo = Directory.CreateDirectory(Path.Combine(_temp, "repo")).FullName;
        Directory.CreateDirectory(Path.Combine(repo, ".git")); // the registry only wants the root of a repository
        new ProjectRegistry(workspace).Add(new NewProject("demo", repo, "Demo", "main", source));
        var path = ConfigLoader.ConfigPath(repo, workspace.ProjectFolder("demo"));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, config ?? (autoGroup is { } on ? $$"""{ "tasks": { "autoGroup": {{(on ? "true" : "false")}} } }""" : "{}"));
        return new LocalTaskService(workspace, "demo");
    }

    [Fact]
    public void A_scope_makes_the_group_when_it_is_missing_and_then_reuses_it()
    {
        var tasks = Project();

        var first = tasks.Add("fix(Gate): x");
        var second = tasks.Add("feat(gate)!: y");

        var group = tasks.Get(first.ParentNumber!.Value)!;
        Assert.Equal("gate", group.Title);
        Assert.Null(group.ParentNumber);
        Assert.Equal(group.Number, second.ParentNumber);
        Assert.Equal(3, tasks.List(includeClosed: true).Count);
        Assert.False(File.Exists(Path.Combine(_temp, "ws", "projects", "demo", "task-grouping-undo.json")));
        Assert.Empty(Directory.EnumerateFiles(_temp, "task-grouping-undo.json", SearchOption.AllDirectories));
    }

    [Fact]
    public void An_existing_group_of_that_name_is_used_whatever_its_case_but_a_childless_task_is_not_a_group()
    {
        var tasks = Project();
        var childless = tasks.Add("pool");
        var hand = tasks.Add(" GATE ");
        tasks.AddChild(hand.Number, "Already there");

        Assert.Equal(hand.Number, tasks.Add("fix(gate): x").ParentNumber);
        Assert.NotEqual(childless.Number, tasks.Add("fix(pool): y").ParentNumber);
    }

    [Fact]
    public void No_scope_stays_at_the_root_and_a_given_parent_is_kept()
    {
        var tasks = Project();
        var plain = tasks.Add("Rename the export button");
        var child = tasks.AddChild(plain.Number, "fix(gate): x");

        Assert.Null(plain.ParentNumber);
        Assert.Equal(plain.Number, child.ParentNumber);
        Assert.Equal(2, tasks.List(includeClosed: true).Count);
    }

    [Fact]
    public void With_the_setting_off_the_task_stays_at_the_root()
    {
        var tasks = Project(autoGroup: false);

        Assert.Null(tasks.Add("fix(gate): x").ParentNumber);
        Assert.Single(tasks.List(includeClosed: true));
    }

    [Fact]
    public void An_import_that_closes_the_last_open_task_of_a_group_closes_the_group()
    {
        var tasks = Project(autoGroup: true);
        var (first, _) = tasks.Import(new TaskImport("github:acme/widgets#4", "fix(gate): x", "", [], false));
        var second = tasks.Add("feat(gate): y");
        var group = first.ParentNumber!.Value;

        tasks.Close(second.Number);
        Assert.False(tasks.Get(group)!.Closed);
        tasks.Import(new TaskImport("github:acme/widgets#4", "fix(gate): x", "", first.Labels, true));

        Assert.True(tasks.Get(group)!.Closed);
    }

    [Fact]
    public void A_GitHub_import_is_placed_once_and_another_import_is_not()
    {
        var tasks = Project(autoGroup: true);

        var (github, _) = tasks.Import(new TaskImport("github:acme/widgets#4", "fix(gate): x", "", [], false));
        var (jira, _) = tasks.Import(new TaskImport("jira:ABC-1", "fix(gate): y", "", [], false));
        var (file, _) = tasks.Import(new TaskImport("file:7", "fix(gate): z", "", [], false));

        Assert.Equal("gate", tasks.Get(github.ParentNumber!.Value)!.Title);
        Assert.Null(jira.ParentNumber);
        Assert.Null(file.ParentNumber);

        tasks.SetParent(github.Number, null);
        var (again, _) = tasks.Import(new TaskImport("github:acme/widgets#4", "fix(gate): renamed", "", [], false));
        Assert.Null(again.ParentNumber); // only a new task is placed
    }

    [Theory]
    [InlineData(ProjectRegistry.AzureDevOpsSource, null)]
    [InlineData(ProjectRegistry.LocalSource, "{ not json")]
    public void A_tracker_project_or_settings_that_cannot_be_read_place_nothing(string source, string? config)
    {
        var tasks = Project(source: source, config: config);

        Assert.Null(tasks.Add("fix(gate): x").ParentNumber);
        Assert.Single(tasks.List(includeClosed: true));
    }

    [Fact]
    public void The_setting_is_on_when_the_config_does_not_name_it()
    {
        Assert.True(ConfigLoader.Parse("{}").Tasks.AutoGroup);
        Assert.True(ConfigLoader.Parse("""{ "tasks": {} }""").Tasks.AutoGroup);
        Assert.False(ConfigLoader.Parse("""{ "tasks": { "autoGroup": false } }""").Tasks.AutoGroup);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_temp, recursive: true);
        }
        catch (IOException)
        {
            // Windows may hold the SQLite file a moment longer; the temp folder is cleaned later.
        }
    }
}
