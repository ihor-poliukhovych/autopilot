using Autopilot.Core.Pool;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests;

/// <summary>Task 640 (ADR 0087): renaming a project key in a temp workspace. The real workspace is never touched.</summary>
public sealed class ProjectRenameTests : IDisposable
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

    private Workspace.Workspace NewWorkspace() => new(Path.Combine(_temp, "ws"));

    private ProjectRegistry Registry(Workspace.Workspace workspace, string key = "old-key")
    {
        var repo = Path.Combine(_temp, "repo-" + key);
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        var registry = new ProjectRegistry(workspace);
        registry.Add(new NewProject(key, repo));
        File.WriteAllText(Path.Combine(workspace.ProjectFolder(key), "autopilot.json"), "{}");
        return registry;
    }

    private static void Exec(Workspace.Workspace workspace, string sql, params (string, object)[] parameters)
    {
        using var connection = workspace.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        command.ExecuteNonQuery();
    }

    private static long Count(Workspace.Workspace workspace, string table, string key)
    {
        using var connection = workspace.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table} WHERE project_key = $k";
        command.Parameters.AddWithValue("$k", key);
        return (long)command.ExecuteScalar()!;
    }

    private static void Seed(Workspace.Workspace workspace, string key)
    {
        Exec(workspace, "INSERT INTO pool_items (project_key, work_item_id, position, added_at) VALUES ($k, '1', 1, 'x'), ($k, '2', 2, 'x')", ("$k", key));
        Exec(workspace, "INSERT INTO tasks (project_key, number, title, author, created_at, updated_at) VALUES ($k, 1, 't', 'a', 'x', 'x')", ("$k", key));
        Exec(workspace, "INSERT INTO task_comments (project_key, task_number, author, body, created_at) VALUES ($k, 1, 'a', 'b', 'x')", ("$k", key));
        Exec(workspace, "INSERT INTO task_history (project_key, task_number, kind, summary, created_at) VALUES ($k, 1, 'k', 's', 'x')", ("$k", key));
        Exec(workspace, "INSERT INTO workspace_settings (name, value) VALUES ($n, 'secret')", ("$n", "notifications.webhook.secret." + key));
    }

    [Fact]
    public void Rename_moves_the_folder_and_every_row_keyed_by_the_project()
    {
        var workspace = NewWorkspace();
        var registry = Registry(workspace);
        Seed(workspace, "old-key");

        var plan = new ProjectRename(workspace).Apply("old-key", "new-key");

        Assert.False(Directory.Exists(workspace.ProjectFolder("old-key")));
        Assert.True(File.Exists(Path.Combine(workspace.ProjectFolder("new-key"), "autopilot.json")));
        Assert.Null(registry.Get("old-key"));
        Assert.NotNull(registry.Get("new-key"));
        foreach (var table in new[] { "pool_items", "tasks", "task_comments", "task_history" })
        {
            Assert.Equal(0, Count(workspace, table, "old-key"));
            Assert.True(Count(workspace, table, "new-key") > 0, table);
        }

        Assert.Equal(2, Count(workspace, "pool_items", "new-key"));
        Assert.Equal(2, plan.Rows.Single(r => r.Table == "pool_items").Rows);
        Assert.Equal("secret", new WorkspaceSettings(workspace).Get("notifications.webhook.secret.new-key"));
        Assert.Null(new WorkspaceSettings(workspace).Get("notifications.webhook.secret.old-key"));
    }

    [Fact]
    public void Rename_points_the_session_records_of_its_run_folders_to_the_new_folder()
    {
        var workspace = NewWorkspace();
        Registry(workspace);
        var records = Directory.CreateDirectory(Path.Combine(workspace.Root, SessionRecordPaths.FolderName)).FullName;
        string Record(string name, string? folder)
        {
            var file = Path.Combine(records, name + ".json");
            File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new { CheckpointFolder = folder }));
            return file;
        }

        var mine = Record("mine", Path.Combine(workspace.ProjectFolder("old-key"), "out", "runs", "1"));
        var other = Record("other", Path.Combine(workspace.ProjectFolder("old-key-2"), "out", "runs", "1"));
        var broken = Path.Combine(records, "broken.json");
        File.WriteAllText(broken, "not json");
        // A record with a duplicate key makes the JSON parser throw ArgumentException; it must not stop the others.
        var duplicate = Path.Combine(records, "a-duplicate.json");
        File.WriteAllText(duplicate, """{"CheckpointFolder":"x","CheckpointFolder":"y"}""");

        var duplicateLast = Path.Combine(records, "z-duplicate.json");
        File.WriteAllText(duplicateLast, """{"CheckpointFolder":"x","CheckpointFolder":"y"}""");
        var mine2 = Record("mine-2", Path.Combine(workspace.ProjectFolder("old-key"), "out", "runs", "2"));

        // The rename succeeds: it returns its plan and throws nothing.
        var plan = new ProjectRename(workspace).Apply("old-key", "new-key");
        Assert.Equal(workspace.ProjectFolder("new-key"), plan.NewFolder);

        Assert.Equal("""{"CheckpointFolder":"x","CheckpointFolder":"y"}""", File.ReadAllText(duplicate));
        Assert.Equal("""{"CheckpointFolder":"x","CheckpointFolder":"y"}""", File.ReadAllText(duplicateLast));

        static string? Folder(string file) => System.Text.Json.JsonDocument.Parse(File.ReadAllText(file)).RootElement.GetProperty("CheckpointFolder").GetString();
        Assert.Equal(Path.Combine(workspace.ProjectFolder("new-key"), "out", "runs", "2"), Folder(mine2));
        Assert.Equal(Path.Combine(workspace.ProjectFolder("new-key"), "out", "runs", "1"), Folder(mine));
        Assert.Equal(Path.Combine(workspace.ProjectFolder("old-key-2"), "out", "runs", "1"), Folder(other));
        Assert.Equal("not json", File.ReadAllText(broken));
    }

    [Fact]
    public void Removing_a_project_with_its_data_deletes_its_recorded_sessions_and_no_others()
    {
        var workspace = NewWorkspace();
        var registry = Registry(workspace);
        Registry(workspace, "old-key-2");
        var config = Path.Combine(_temp, "claude");
        var slug = Directory.CreateDirectory(Path.Combine(config, "projects", "slug")).FullName;
        var records = Directory.CreateDirectory(Path.Combine(workspace.Root, SessionRecordPaths.FolderName)).FullName;
        string Session(string runFolder)
        {
            var id = Guid.NewGuid().ToString();
            File.WriteAllText(Path.Combine(slug, id + ".jsonl"), "x");
            Directory.CreateDirectory(Path.Combine(slug, id));
            File.WriteAllText(Path.Combine(records, id + ".json"),
                System.Text.Json.JsonSerializer.Serialize(new { ConfigFolders = new[] { config }, CheckpointFolder = runFolder, Owners = Array.Empty<string>() }));
            return id;
        }

        bool Exists(string id) => File.Exists(Path.Combine(slug, id + ".jsonl")) || Directory.Exists(Path.Combine(slug, id)) || File.Exists(Path.Combine(records, id + ".json"));
        var mine = Session(Path.Combine(workspace.ProjectFolder("old-key"), "out", "runs", "1"));
        var sameStart = Session(Path.Combine(workspace.ProjectFolder("old-key-2"), "out", "runs", "1"));

        registry.Remove("old-key", deleteData: false);
        Assert.True(Exists(mine));

        registry.Add(new NewProject("old-key", Path.Combine(_temp, "repo-old-key")));
        Directory.CreateDirectory(workspace.ProjectFolder("old-key"));
        registry.Remove("old-key", deleteData: true);

        Assert.False(Exists(mine));
        Assert.True(Exists(sameStart));
        Assert.False(Directory.Exists(workspace.ProjectFolder("old-key")));
    }

    [Fact]
    public void A_dry_run_plans_the_move_and_the_row_counts_and_changes_nothing()
    {
        var workspace = NewWorkspace();
        var registry = Registry(workspace);
        Seed(workspace, "old-key");

        var plan = new ProjectRename(workspace).Plan("old-key", "new-key");

        Assert.Equal(workspace.ProjectFolder("old-key"), plan.OldFolder);
        Assert.Equal(workspace.ProjectFolder("new-key"), plan.NewFolder);
        Assert.Equal(2, plan.Rows.Single(r => r.Table == "pool_items").Rows);
        Assert.Equal(1, plan.Rows.Single(r => r.Table == "tasks").Rows);
        Assert.True(Directory.Exists(workspace.ProjectFolder("old-key")));
        Assert.False(Directory.Exists(workspace.ProjectFolder("new-key")));
        Assert.NotNull(registry.Get("old-key"));
        Assert.Null(registry.AliasTarget("old-key"));
        Assert.Equal(2, Count(workspace, "pool_items", "old-key"));
    }

    [Fact]
    public void Rename_is_refused_while_a_project_run_is_active()
    {
        var workspace = NewWorkspace();
        var registry = Registry(workspace);
        Seed(workspace, "old-key");
        using var held = new ProjectRunLock(workspace, _ => true, () => 4242).Acquire("old-key", "pool run");

        var ex = Assert.Throws<ProjectRenameException>(() => new ProjectRename(workspace, _ => true).Apply("old-key", "new-key"));

        Assert.Contains("pool run", ex.Message);
        Assert.Contains("old-key", ex.Message);
        Assert.NotNull(registry.Get("old-key"));
        Assert.True(Directory.Exists(workspace.ProjectFolder("old-key")));
        Assert.Equal(2, Count(workspace, "pool_items", "old-key"));
    }

    [Fact]
    public void Rename_is_refused_while_a_pool_run_beats_or_a_task_or_triage_is_locked()
    {
        var workspace = NewWorkspace();
        Registry(workspace);
        new PoolStateStore(workspace, "old-key").Beat(4242, DateTimeOffset.UtcNow);
        Assert.Contains("pool run", Assert.Throws<ProjectRenameException>(() => new ProjectRename(workspace, _ => true).Plan("old-key", "new-key")).Message);
        new PoolStateStore(workspace, "old-key").EndBeat(4242);

        using var task = new TaskRunLock(workspace, _ => true, () => 4242).Acquire("old-key", "7", "pool run");
        Assert.Contains("task 7", Assert.Throws<ProjectRenameException>(() => new ProjectRename(workspace, _ => true).Plan("old-key", "new-key")).Message);
        task.Dispose();

        using var triage = new TaskRunLock(workspace, _ => true, () => 4242).AcquireTriage("old-key", "9", "triage");
        Assert.Contains("triage of task 9", Assert.Throws<ProjectRenameException>(() => new ProjectRename(workspace, _ => true).Plan("old-key", "new-key")).Message);
    }

    [Fact]
    public void A_lock_of_a_process_that_is_gone_does_not_block_the_rename()
    {
        var workspace = NewWorkspace();
        var registry = Registry(workspace);
        using var held = new ProjectRunLock(workspace, _ => true, () => 4242).Acquire("old-key", "pool run");

        new ProjectRename(workspace, _ => false).Apply("old-key", "new-key");

        Assert.NotNull(registry.Get("new-key"));
    }

    [Fact]
    public void The_old_key_is_kept_as_an_alias_that_resolves_to_the_new_project()
    {
        var workspace = NewWorkspace();
        var registry = Registry(workspace);
        new ProjectRename(workspace).Apply("old-key", "new-key");

        var viaAlias = registry.Resolve("old-key");
        var direct = registry.Resolve("new-key");

        Assert.Equal("new-key", viaAlias!.Value.Project.Key);
        Assert.Equal("old-key", viaAlias.Value.ViaAlias);
        Assert.Equal("new-key", direct!.Value.Project.Key);
        Assert.Null(direct.Value.ViaAlias);
        Assert.Null(registry.Resolve("never-existed"));
        Assert.Equal("new-key", registry.AliasTarget("old-key"));
    }

    [Fact]
    public void A_second_rename_keeps_every_older_alias_pointing_to_the_current_key()
    {
        var workspace = NewWorkspace();
        var registry = Registry(workspace);
        new ProjectRename(workspace).Apply("old-key", "middle");
        new ProjectRename(workspace).Apply("middle", "final");

        Assert.Equal("final", registry.Resolve("old-key")!.Value.Project.Key);
        Assert.Equal("final", registry.Resolve("middle")!.Value.Project.Key);
    }

    [Fact]
    public void Rename_to_an_existing_project_or_alias_or_an_invalid_or_unknown_key_is_refused()
    {
        var workspace = NewWorkspace();
        var registry = Registry(workspace);
        Registry(workspace, "other");
        new ProjectRename(workspace).Apply("other", "other-new");
        var rename = new ProjectRename(workspace);

        Assert.Contains("already exists", Assert.Throws<ProjectRenameException>(() => rename.Apply("old-key", "other-new")).Message);
        Assert.Contains("alias", Assert.Throws<ProjectRenameException>(() => rename.Apply("old-key", "other")).Message);
        Assert.Contains("not valid", Assert.Throws<ProjectRenameException>(() => rename.Apply("old-key", "Bad Key")).Message);
        Assert.Contains("There is no project", Assert.Throws<ProjectRenameException>(() => rename.Apply("ghost", "fresh")).Message);
        Assert.Contains("already called", Assert.Throws<ProjectRenameException>(() => rename.Apply("old-key", "old-key")).Message);
        Assert.NotNull(registry.Get("old-key"));
        Assert.True(Directory.Exists(workspace.ProjectFolder("old-key")));
    }

    [Fact]
    public void A_new_project_cannot_take_the_key_of_an_alias()
    {
        var workspace = NewWorkspace();
        var registry = Registry(workspace);
        new ProjectRename(workspace).Apply("old-key", "new-key");
        var repo = Path.Combine(_temp, "repo-again");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));

        Assert.Contains(registry.Validate(new NewProject("old-key", repo)), p => p.Contains("alias", StringComparison.Ordinal));
    }

    [Fact]
    public void A_failure_after_the_folder_moved_leaves_the_rows_and_the_folder_as_they_were()
    {
        var workspace = NewWorkspace();
        var registry = Registry(workspace);
        Seed(workspace, "old-key");
        var rename = new ProjectRename(workspace, afterFolderMove: () => throw new IOException("boom"));

        Assert.Throws<IOException>(() => rename.Apply("old-key", "new-key"));

        Assert.True(File.Exists(Path.Combine(workspace.ProjectFolder("old-key"), "autopilot.json")));
        Assert.False(Directory.Exists(workspace.ProjectFolder("new-key")));
        Assert.NotNull(registry.Get("old-key"));
        Assert.Null(registry.Get("new-key"));
        Assert.Null(registry.AliasTarget("old-key"));
        Assert.Equal(2, Count(workspace, "pool_items", "old-key"));
        Assert.Equal(0, Count(workspace, "pool_items", "new-key"));
        Assert.Equal(1, Count(workspace, "task_comments", "old-key"));
    }
}
