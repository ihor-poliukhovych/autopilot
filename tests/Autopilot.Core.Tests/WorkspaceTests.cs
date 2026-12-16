using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests;

public sealed class WorkspaceTests : IDisposable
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

    private string FakeRepo(string name = "repo")
    {
        var folder = Path.Combine(_temp, name);
        Directory.CreateDirectory(Path.Combine(folder, ".git"));
        return folder;
    }

    [Fact]
    public void Resolve_prefers_the_explicit_path_then_the_environment_then_the_profile()
    {
        var explicitPath = Path.Combine(_temp, "a");
        Assert.Equal(explicitPath, Workspace.Workspace.ResolveRoot(explicitPath, _ => "ignored"));
        var fromEnvironment = Path.Combine(_temp, "b");
        Assert.Equal(fromEnvironment, Workspace.Workspace.ResolveRoot(null, name => name == "AUTOPILOT_WORKSPACE" ? fromEnvironment : null));
        var fallback = Workspace.Workspace.ResolveRoot(null, _ => null);
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".autopilot"), fallback);
    }

    [Fact]
    public void A_test_workspace_keeps_its_journal_in_memory_and_leaves_no_journal_file()
    {
        using (var connection = NewWorkspace().Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA journal_mode";
            Assert.Equal("memory", command.ExecuteScalar() as string);
        }

        Assert.Empty(Directory.GetFiles(Path.Combine(_temp, "ws"), "*-journal"));
    }

    [Fact]
    public void Open_applies_migrations_once_and_records_the_version()
    {
        var workspace = NewWorkspace();
        workspace.Open().Dispose();
        workspace.Open().Dispose();

        using var connection = workspace.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*), MAX(version) FROM schema_version";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(Workspace.Workspace.LatestVersion, reader.GetInt32(1));
        // One row per migration file; numbers may skip while two branches each add one.
        // An "-- additive" script runs on every open and has no row.
        var assembly = typeof(Workspace.Workspace).Assembly;
        Assert.Equal(assembly.GetManifestResourceNames().Count(n => n.StartsWith("Autopilot.Core.Migrations.", StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal)
            && !new StreamReader(assembly.GetManifestResourceStream(n)!).ReadToEnd().StartsWith("-- additive", StringComparison.Ordinal)), reader.GetInt32(0));
        Assert.True(File.Exists(workspace.DatabasePath));
    }

    [Fact]
    public void A_database_that_already_ran_job_kind_upgrades_to_workspace_settings()
    {
        var workspace = NewWorkspace();
        using (var connection = workspace.Open())
        {
            // Put the database back to the state of a build that stopped at migration 004.
            using var command = connection.CreateCommand();
            command.CommandText = Undo006 + "DROP TABLE workspace_settings; DELETE FROM schema_version WHERE version > 4;";
            command.ExecuteNonQuery();
        }

        var settings = new WorkspaceSettings(workspace);
        settings.Set(WorkspaceSettings.UiPort, "5123");
        Assert.Equal(5123, settings.GetInt(WorkspaceSettings.UiPort));
        using var check = workspace.Open();
        using var query = check.CreateCommand();
        query.CommandText = "SELECT MAX(version) FROM schema_version";
        Assert.Equal((long)Workspace.Workspace.LatestVersion, (long)query.ExecuteScalar()!);
    }

    /// <summary>Takes migration 006 back out, so a test can start from a database that stopped before it.</summary>
    private const string Undo006 =
        "DROP TABLE pool_decisions; DROP TABLE pool_parked; DROP TABLE pool_status; DROP TABLE pool_pause; "
        + "DROP TABLE pool_agent_runs; DROP TABLE task_locks; ALTER TABLE project_locks DROP COLUMN token; ALTER TABLE project_locks DROP COLUMN expires_at; DROP TABLE pool_integration; DROP TABLE pool_integration_merges; "
        + "ALTER TABLE schedules DROP COLUMN start_date; ALTER TABLE schedules DROP COLUMN repeat; ALTER TABLE schedules DROP COLUMN until_time; "
        + "ALTER TABLE schedules DROP COLUMN unattended; ALTER TABLE schedules DROP COLUMN last_started_at; "
        + "ALTER TABLE tasks DROP COLUMN parent_number; "
        + "ALTER TABLE pool_overrides DROP COLUMN answer_human_questions; ALTER TABLE pool_overrides DROP COLUMN stay_human; "
        + "ALTER TABLE kb_proposals DROP COLUMN base_commit; ALTER TABLE kb_proposals DROP COLUMN revision; ALTER TABLE kb_proposals DROP COLUMN edited; ALTER TABLE kb_proposals DROP COLUMN keeper_prompt_version; ALTER TABLE kb_proposals DROP COLUMN rewrite_reason; ALTER TABLE projects DROP COLUMN last_intake_note; ALTER TABLE projects DROP COLUMN last_intake_at; ALTER TABLE projects DROP COLUMN last_synced_at; "
        + "DROP INDEX IF EXISTS ix_pool_run_events_project; ALTER TABLE pool_run_events DROP COLUMN project_key; ALTER TABLE runs DROP COLUMN model; ALTER TABLE runs DROP COLUMN model_source; ALTER TABLE runs DROP COLUMN effort; ALTER TABLE runs DROP COLUMN effort_source; ";

    [Fact]
    public void A_database_at_workspace_settings_upgrades_to_the_unattended_pool_tables()
    {
        var workspace = NewWorkspace();
        using (var connection = workspace.Open())
        {
            // Put the database back to the state of a build that stopped at migration 005.
            using var command = connection.CreateCommand();
            command.CommandText = Undo006 + "DELETE FROM schema_version WHERE version > 5;";
            command.ExecuteNonQuery();
        }

        var state = new Pool.PoolStateStore(workspace, "demo");
        state.Park("1", null, "reason", DateTimeOffset.UtcNow);
        Assert.Single(state.Parked());
        using var check = workspace.Open();
        using var query = check.CreateCommand();
        query.CommandText = "SELECT MAX(version) FROM schema_version";
        Assert.Equal((long)Workspace.Workspace.LatestVersion, (long)query.ExecuteScalar()!);
    }

    [Fact]
    public void A_database_from_a_newer_version_is_refused()
    {
        var workspace = NewWorkspace();
        using (var connection = workspace.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO schema_version (version, name, applied_at) VALUES (999, 'future', 'x')";
            command.ExecuteNonQuery();
        }

        Assert.Throws<WorkspaceTooNewException>(() => workspace.Open());
    }

    [Fact]
    public void Add_list_get_update_and_remove()
    {
        var registry = new ProjectRegistry(NewWorkspace());
        Assert.Empty(registry.List());
        Assert.False(File.Exists(registry.Workspace.DatabasePath));

        var repo = FakeRepo();
        var added = registry.Add(new NewProject("shop", repo, "The Shop", "develop"));
        Assert.Equal("The Shop", added.DisplayName);
        Assert.True(Directory.Exists(Path.Combine(registry.Workspace.ProjectFolder("shop"), "tasks")));
        Assert.Equal(["shop"], registry.List().Select(p => p.Key));
        Assert.Equal("develop", registry.Get("shop")!.BaseBranch);

        var updated = registry.Update("shop", new ProjectUpdate(DisplayName: "Shop 2", TaskSource: "azure-devops"));
        Assert.Equal("Shop 2", updated.DisplayName);
        Assert.Equal("azure-devops", registry.Get("shop")!.TaskSource);

        Assert.True(registry.Remove("shop"));
        Assert.Null(registry.Get("shop"));
        Assert.True(Directory.Exists(registry.Workspace.ProjectFolder("shop")));
        Assert.False(registry.Remove("shop"));
    }

    [Fact]
    public void Remove_deletes_workspace_data_only_when_asked_and_never_touches_the_repository()
    {
        var registry = new ProjectRegistry(NewWorkspace());
        var repo = FakeRepo();
        File.WriteAllText(Path.Combine(repo, "keep.txt"), "x");
        registry.Add(new NewProject("one", repo));
        registry.Remove("one", deleteData: true);

        Assert.False(Directory.Exists(registry.Workspace.ProjectFolder("one")));
        Assert.Equal([".git", "keep.txt"], Directory.EnumerateFileSystemEntries(repo).Select(p => Path.GetFileName(p)).Order());
    }

    [Theory]
    [InlineData("shop", true)]
    [InlineData("a1_b-2", true)]
    [InlineData("Shop", false)]
    [InlineData("-x", false)]
    [InlineData("a/b", false)]
    [InlineData("..", false)]
    [InlineData("con", false)]
    [InlineData("", false)]
    public void Keys_must_be_filesystem_safe(string key, bool valid) => Assert.Equal(valid, ProjectRegistry.IsValidKey(key));

    [Fact]
    public void Validate_reports_every_problem()
    {
        var registry = new ProjectRegistry(NewWorkspace());
        var plain = Path.Combine(_temp, "plain");
        Directory.CreateDirectory(plain);
        registry.Add(new NewProject("taken", FakeRepo()));

        Assert.Contains(registry.Validate(new NewProject("taken", FakeRepo("r2"))), p => p.Contains("already exists", StringComparison.Ordinal));
        Assert.Contains(registry.Validate(new NewProject("ok", plain)), p => p.Contains("not the root of a git repository", StringComparison.Ordinal));
        Assert.Contains(registry.Validate(new NewProject("ok", Path.Combine(_temp, "missing"))), p => p.Contains("does not exist", StringComparison.Ordinal));
        Assert.Contains(registry.Validate(new NewProject("Bad Key", FakeRepo("r3"))), p => p.Contains("not valid", StringComparison.Ordinal));
        Assert.Contains(registry.Validate(new NewProject("ok", FakeRepo("r4"), TaskSource: "jira")), p => p.Contains("not known", StringComparison.Ordinal));
        Assert.Contains(registry.Validate(new NewProject("ok", FakeRepo("r5"), SettingsJson: "[1]")), p => p.Contains("JSON object", StringComparison.Ordinal));
        Assert.Empty(registry.Validate(new NewProject("fine", FakeRepo("r6"))));
        Assert.Throws<WorkspaceException>(() => registry.Add(new NewProject("taken", FakeRepo("r7"))));
    }

    [Fact]
    public void Tests_never_resolve_the_workspace_in_the_user_profile()
    {
        var profileDefault = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Workspace.Workspace.DefaultFolderName));
        var resolved = Workspace.Workspace.ResolveRoot(null);
        Assert.NotEqual(profileDefault, resolved, StringComparer.OrdinalIgnoreCase);
        Assert.False(
            resolved.StartsWith(profileDefault + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
            "A test resolved the live workspace folder.");
    }

    [Fact]
    public void Opening_refuses_a_database_with_a_migration_number_under_another_name_and_changes_nothing()
    {
        var workspace = NewWorkspace();
        using (workspace.Open())
        {
        }

        using (var connection = new SqliteConnection($"Data Source={workspace.DatabasePath};Pooling=False"))
        {
            connection.Open();
            Exec(connection, "UPDATE schema_version SET name = 'foreign-change' WHERE version = (SELECT MAX(version) FROM schema_version)");
        }

        var error = Assert.Throws<WorkspaceException>(() => workspace.Open());
        Assert.Contains("foreign-change", error.Message, StringComparison.Ordinal);
        Assert.Contains(workspace.DatabasePath, error.Message, StringComparison.Ordinal);
        Assert.Contains("back up", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Opening_refuses_a_database_with_a_migration_this_build_does_not_have()
    {
        var workspace = NewWorkspace();
        using (workspace.Open())
        {
        }

        var unknown = Workspace.Workspace.LatestVersion + 5;
        long before;
        using (var connection = new SqliteConnection($"Data Source={workspace.DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var rows = connection.CreateCommand();
            rows.CommandText = "SELECT COUNT(*) FROM schema_version";
            before = (long)rows.ExecuteScalar()!;
            Exec(connection, $"INSERT INTO schema_version (version, name, applied_at) VALUES ({unknown}, 'from-a-branch', 'x')");
        }

        var error = Assert.Throws<WorkspaceTooNewException>(() => workspace.Open());
        Assert.Equal(unknown, error.DatabaseVersion);
        Assert.Equal(Workspace.Workspace.LatestVersion, error.LatestVersion);
        Assert.Equal($"This Autopilot (version {error.BuildVersion}) is older than the workspace database (migration {unknown}). Update with: autopilot update", error.Message);

        using var check = new SqliteConnection($"Data Source={workspace.DatabasePath};Pooling=False");
        check.Open();
        using var count = check.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM schema_version";
        Assert.Equal(before + 1, (long)count.ExecuteScalar()!);
    }

    private static void Exec(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
