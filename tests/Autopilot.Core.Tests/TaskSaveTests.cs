using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

public sealed class TaskSaveTests : IDisposable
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

    private LocalTaskService Service() => new(new Ws(Path.Combine(_temp, "ws")), "demo");

    [Fact]
    public void Version_is_the_number_of_history_entries()
    {
        var tasks = Service();
        var task = tasks.Add("A");
        Assert.Equal(tasks.Show(task.Number)!.History.Count, tasks.Version(task.Number));
        var before = tasks.Version(task.Number);
        tasks.Update(task.Number, "B", null);
        Assert.Equal(before + 1, tasks.Version(task.Number));
    }

    [Fact]
    public void Save_stores_every_field_and_the_paths_are_read_back_by_PoolTaskHints()
    {
        var tasks = Service();
        var parent = tasks.Add("Parent");
        var task = tasks.Add("Old", "Text");
        var version = tasks.Save(task.Number, new TaskSave("New", "New text", ["x", "y"], ["src/A/**", "tests/A.Tests/**"], true, parent.Number, "closed"));
        var saved = tasks.Get(task.Number)!;
        Assert.Equal("New", saved.Title);
        Assert.StartsWith("New text", saved.Body);
        Assert.Equal(["src/A/**", "tests/A.Tests/**"], PoolTaskHints.PathsFrom(saved.Body));
        Assert.Equal(["x", "y"], saved.Labels.Order());
        Assert.Equal(parent.Number, saved.ParentNumber);
        Assert.True(saved.Closed);
        Assert.Equal(tasks.Version(task.Number), version);
    }

    [Fact]
    public void Saving_paths_twice_replaces_the_old_line_and_an_empty_list_removes_it()
    {
        var tasks = Service();
        var task = tasks.Add("T", "Text\n\nPaths: old/**");
        tasks.Save(task.Number, new TaskSave(Paths: ["new/**"]));
        Assert.Equal(["new/**"], PoolTaskHints.PathsFrom(tasks.Get(task.Number)!.Body));
        tasks.Save(task.Number, new TaskSave(Paths: []));
        Assert.Empty(PoolTaskHints.PathsFrom(tasks.Get(task.Number)!.Body));
        Assert.Equal("Text", tasks.Get(task.Number)!.Body);
    }

    [Fact]
    public void State_open_reopens_and_another_value_throws_without_changing_anything()
    {
        var tasks = Service();
        var task = tasks.Add("T");
        tasks.Close(task.Number);
        tasks.Save(task.Number, new TaskSave(State: "open"));
        Assert.False(tasks.Get(task.Number)!.Closed);
        Assert.Throws<ArgumentException>(() => tasks.Save(task.Number, new TaskSave(Title: "Changed", State: "done")));
        Assert.Equal("T", tasks.Get(task.Number)!.Title);
    }

    [Fact]
    public void A_stale_version_throws_with_both_versions_and_changes_nothing()
    {
        var tasks = Service();
        var task = tasks.Add("T");
        var loaded = tasks.Version(task.Number);
        tasks.Update(task.Number, "Other", null);
        var current = tasks.Version(task.Number);
        var e = Assert.Throws<TaskVersionConflictException>(() => tasks.Save(task.Number, new TaskSave(Title: "Mine", ExpectedVersion: loaded)));
        Assert.Equal(current, e.CurrentVersion);
        Assert.Equal($"version {current} vs yours {loaded}", e.Message);
        Assert.Equal("Other", tasks.Get(task.Number)!.Title);
        Assert.Equal(current, tasks.Version(task.Number));
    }

    [Fact]
    public void A_matching_version_saves_and_returns_the_new_version()
    {
        var tasks = Service();
        var task = tasks.Add("T");
        var loaded = tasks.Version(task.Number);
        var next = tasks.Save(task.Number, new TaskSave(Title: "Mine", ExpectedVersion: loaded));
        Assert.Equal("Mine", tasks.Get(task.Number)!.Title);
        Assert.True(next > loaded);
    }
}
