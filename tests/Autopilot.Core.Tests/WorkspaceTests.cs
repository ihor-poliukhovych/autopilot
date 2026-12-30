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
    public void Open_makes_a_new_workspace_private_and_repairs_an_existing_one_outside_windows()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(_temp, "ws");
        NewWorkspace().Open().Dispose();
        Assert.Equal(PrivateFolder.OwnerOnly, File.GetUnixFileMode(root));

        File.SetUnixFileMode(root, (UnixFileMode)0b111_101_101);
        NewWorkspace().Open().Dispose();
        Assert.Equal(PrivateFolder.OwnerOnly, File.GetUnixFileMode(root));
    }

    [Fact]
    public void A_failing_chmod_warns_once_and_Open_goes_on()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(_temp, "ws");
        Directory.CreateDirectory(root);
        File.SetUnixFileMode(root, (UnixFileMode)0b111_101_101);
        var warnings = new List<string>();
        using var hooks = PrivateFolder.UseHooks(warnings.Add, (_, _) => throw new UnauthorizedAccessException("not the owner"));

        NewWorkspace().Open().Dispose();
        NewWorkspace().Open().Dispose();

        var warning = Assert.Single(warnings);
        Assert.Contains("not the owner", warning);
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
        // Migrations 040, 042 and 050 are code steps: a row and no file.
        var assembly = typeof(Workspace.Workspace).Assembly;
        Assert.Equal(3 + assembly.GetManifestResourceNames().Count(n => n.StartsWith("Autopilot.Core.Migrations.", StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal)), reader.GetInt32(0));
        Assert.True(File.Exists(workspace.DatabasePath));
    }

    [Fact]
    public void A_new_workspace_has_every_table_and_column_the_stores_use_and_the_latest_schema_version()
    {
        var workspace = NewWorkspace();
        using var connection = workspace.Open();
        string[] tables =
        [
            "pool_decisions", "pool_put_back_undo", "pool_task_waits", "pool_task_idle", "pool_task_failures", "pool_master_reviews",
            "pool_master_review_notes", "pool_outside_triage", "pool_integration_release", "pool_slot_stops", "agent_runs",
            "pipeline_runs", "pipeline_run_events", "runs", "prompt_schedules", "prompt_runs",
            "task_goal_checks", "research_read_folders", "project_aliases", "claude_sign_in_usage",
        ];
        foreach (var table in tables)
        {
            Assert.True(Count(connection, $"SELECT COUNT(*) FROM pragma_table_info('{table}')") > 0, $"table {table} is missing");
        }

        (string Table, string Column)[] columns =
        [
            ("pool_decisions", "outside_pool"), ("pool_put_back_undo", "code"), ("pool_task_waits", "kind"), ("agent_runs", "outcome"),
            ("agent_runs", "slice"), ("agent_runs", "context_tokens"), ("runs", "gated_head"), ("prompt_schedules", "allowed_commands"),
            ("prompt_schedules", "pass_environment"), ("prompt_runs", "once_key"),
        ];
        foreach (var (table, column) in columns)
        {
            Assert.Equal(1, Count(connection, $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}'"));
        }

        Assert.Equal(Workspace.Workspace.LatestVersion, Workspace.Workspace.AppliedVersion(connection));
    }

    [Fact]
    public void A_database_at_042_with_run_leases_drops_the_table_in_043_and_keeps_the_runs()
    {
        var workspace = NewWorkspace();
        using (var connection = workspace.Open())
        {
            Exec(connection, "CREATE TABLE pipeline_run_leases (run_id TEXT PRIMARY KEY, owner TEXT NOT NULL, taken_at TEXT NOT NULL, heartbeat_at TEXT NOT NULL, expires_at TEXT NOT NULL);"
                + "INSERT INTO pipeline_runs (id, project_key, task_id, state, created_at, updated_at) VALUES ('r1', 'p', '1', 'Created', 't', 't');"
                + "INSERT INTO pipeline_run_leases VALUES ('r1', 'o', 't', 't', 't');"
                + "DELETE FROM schema_version WHERE version > 42;");
        }

        using var after = workspace.Open();
        Assert.Equal(0, Count(after, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'pipeline_run_leases'"));
        Assert.Equal(1, Count(after, "SELECT COUNT(*) FROM pipeline_runs"));
        Assert.Equal(Workspace.Workspace.LatestVersion, Workspace.Workspace.AppliedVersion(after));
        Assert.True(Workspace.Workspace.LatestVersion >= 43);
    }

    [Fact]
    public void An_old_shape_database_with_rows_upgrades_without_losing_a_row_and_a_second_open_changes_nothing()
    {
        var workspace = NewWorkspace();
        using (var connection = workspace.Open())
        {
            // The tables as an older build made them: no later columns, filled with rows; migrations 039 and later not recorded.
            Exec(connection, "DROP TABLE pool_task_waits; CREATE TABLE pool_task_waits (project_key TEXT NOT NULL, work_item_id TEXT NOT NULL, started_at TEXT NOT NULL, seconds INTEGER NOT NULL);"
                + "INSERT INTO pool_task_waits VALUES ('p', '1', 't', 5); INSERT INTO pool_task_waits VALUES ('p', '2', 't', 7);"
                + "DROP TABLE agent_runs; CREATE TABLE agent_runs (id INTEGER PRIMARY KEY AUTOINCREMENT, project_key TEXT NOT NULL, task_id TEXT NOT NULL, pipeline_run_id TEXT NULL,"
                + " role TEXT NOT NULL, round INTEGER NULL, attempt INTEGER NULL, started_at TEXT NOT NULL, ended_at TEXT NULL, succeeded INTEGER NULL,"
                + " input_tokens INTEGER NOT NULL DEFAULT 0, output_tokens INTEGER NOT NULL DEFAULT 0, cache_read_tokens INTEGER NOT NULL DEFAULT 0,"
                + " cache_creation_tokens INTEGER NOT NULL DEFAULT 0, cost_usd REAL NULL, model TEXT NULL, error TEXT NULL);"
                + "INSERT INTO agent_runs (project_key, task_id, role, started_at) VALUES ('p', '1', 'builder', 't');"
                + "DROP TABLE prompt_schedules; CREATE TABLE prompt_schedules (project_key TEXT NOT NULL, id TEXT NOT NULL, name TEXT NOT NULL, prompt TEXT NOT NULL, repeat TEXT NOT NULL,"
                + " at_time TEXT NOT NULL, run_date TEXT NULL, model TEXT NULL, time_limit_minutes INTEGER NOT NULL, mcp_servers TEXT NOT NULL, extra_write_folders TEXT NOT NULL,"
                + " enabled INTEGER NOT NULL, imported_from TEXT NULL, created_at TEXT NOT NULL, updated_at TEXT NOT NULL, PRIMARY KEY (project_key, id));"
                + "INSERT INTO prompt_schedules VALUES ('p', 's', 'n', 'x', 'daily', '08:00', NULL, NULL, 10, '', '', 1, NULL, 't', 't');"
                + "INSERT INTO pool_decisions (project_key, work_item_id, kind, question, answer, reason, created_at) VALUES ('p', '1', 'answer', 'q', 'a', 'r', 't');"
                + "ALTER TABLE pool_decisions DROP COLUMN outside_pool;"
                + "DELETE FROM schema_version WHERE version > 38;");
        }

        string Snapshot()
        {
            using var connection = workspace.Open();
            return string.Join('/',
                Count(connection, "SELECT COUNT(*) FROM pool_task_waits"), Count(connection, "SELECT SUM(seconds) FROM pool_task_waits"),
                Count(connection, "SELECT COUNT(*) FROM agent_runs"), Count(connection, "SELECT COUNT(*) FROM prompt_schedules"),
                Count(connection, "SELECT COUNT(*) FROM pool_decisions"),
                Count(connection, "SELECT COUNT(*) FROM pragma_table_info('pool_task_waits') WHERE name = 'kind'"),
                Count(connection, "SELECT COUNT(*) FROM pragma_table_info('agent_runs') WHERE name IN ('outcome', 'slice', 'process')"),
                Count(connection, "SELECT COUNT(*) FROM pragma_table_info('prompt_schedules') WHERE name IN ('why', 'allowed_commands')"),
                Count(connection, "SELECT COUNT(*) FROM pragma_table_info('pool_decisions') WHERE name = 'outside_pool'"),
                Count(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN ('ix_agent_runs_task', 'ux_prompt_runs_once')"),
                Count(connection, "SELECT COUNT(*) FROM schema_version"), Workspace.Workspace.AppliedVersion(connection));
        }

        var first = Snapshot();
        Assert.Equal($"2/12/1/1/1/1/3/2/1/2/{Workspace.Workspace.LatestVersion}/{Workspace.Workspace.LatestVersion}", first);
        Assert.Equal(first, Snapshot());
    }

    [Fact]
    public void An_open_of_an_up_to_date_database_applies_no_migration()
    {
        var workspace = NewWorkspace();
        List<string> Rows()
        {
            using var connection = workspace.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT version || '|' || name || '|' || applied_at FROM schema_version ORDER BY version";
            using var reader = command.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read())
            {
                rows.Add(reader.GetString(0));
            }

            return rows;
        }

        var first = Rows();
        Assert.Equal(Workspace.Workspace.LatestVersion, first.Count);

        // A migration that ran again would put the dropped table back; an open that only checks the version leaves it dropped.
        using (var connection = workspace.Open())
        {
            Exec(connection, "DROP TABLE project_aliases");
        }

        Assert.Equal(first, Rows());
        using var after = workspace.Open();
        Assert.Equal(0, Count(after, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'project_aliases'"));
    }

    [Fact]
    public void Only_the_workspace_migrations_create_tables_indexes_or_columns_in_src()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !root.EnumerateFiles("*.slnx").Any())
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var src = Path.Combine(root.FullName, "src");
        var pattern = new System.Text.RegularExpressions.Regex(@"CREATE\s+(UNIQUE\s+)?(TABLE|INDEX)|ADD\s+COLUMN", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var found = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root.FullName, f).Replace('\\', '/'))
            .Where(f => !f.Contains("/obj/", StringComparison.Ordinal) && !f.Contains("/bin/", StringComparison.Ordinal))
            .Where(f => !f.StartsWith("src/Autopilot.Core/Workspace/Migrations/", StringComparison.Ordinal)
                && f is not "src/Autopilot.Core/Workspace/Workspace.cs" // the schema_version bootstrap
                && f is not "src/Autopilot.Core/Knowledge/KbIndex.cs") // the separate kb-index.db
            .Where(f => pattern.IsMatch(File.ReadAllText(Path.Combine(root.FullName, f))))
            .ToList();

        Assert.True(found.Count == 0, "Tables, indexes and columns are made by numbered migrations (ADR 0201), not here:\n" + string.Join('\n', found));
    }

    private static long Count(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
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
            // An older version number with a foreign name, and the newest one not applied: the open must run the name check.
            Exec(connection, "UPDATE schema_version SET name = 'foreign-change' WHERE version = 38; DELETE FROM schema_version WHERE version > 38");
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

    // The workspace version of the last release. Refresh it when a release ships a migration (ADR 0232).
    private const int PreviousReleaseVersion = 48;

    private Workspace.Workspace WorkspaceAt(int version, string setting)
    {
        var workspace = NewWorkspace();
        Directory.CreateDirectory(workspace.Root);
        using var connection = new SqliteConnection($"Data Source={workspace.DatabasePath};Pooling=False");
        connection.Open();
        Workspace.Workspace.Migrate(connection, version);
        Exec(connection, $"INSERT INTO workspace_settings (name, value) VALUES ('sample', '{setting}')");
        return workspace;
    }

    [Fact]
    public void Migrating_a_database_of_the_previous_release_keeps_a_backup_and_its_data()
    {
        var workspace = WorkspaceAt(PreviousReleaseVersion, "kept");
        Assert.Empty(Workspace.Workspace.Backups(workspace.DatabasePath));

        using (workspace.Open())
        {
        }

        var latest = Workspace.Workspace.LatestVersion;
        Assert.True(latest > PreviousReleaseVersion, "Refresh PreviousReleaseVersion.");
        Assert.Equal("kept", new WorkspaceSettings(workspace).Get("sample"));
        var backup = Assert.Single(Workspace.Workspace.Backups(workspace.DatabasePath));
        Assert.Equal((PreviousReleaseVersion, latest), (backup.From, backup.To));
        Assert.EndsWith($".v{PreviousReleaseVersion}-to-v{latest}.bak", backup.Path, StringComparison.Ordinal);

        // The backup is a database at the old version with the old rows: a rollback can start from it.
        File.Copy(backup.Path, workspace.DatabasePath, overwrite: true);
        using var restored = new SqliteConnection($"Data Source={workspace.DatabasePath};Pooling=False");
        restored.Open();
        Assert.Equal(PreviousReleaseVersion, Workspace.Workspace.AppliedVersion(restored));
        using var read = restored.CreateCommand();
        read.CommandText = "SELECT value FROM workspace_settings WHERE name = 'sample'";
        Assert.Equal("kept", read.ExecuteScalar());
    }

    [Fact]
    public void A_database_of_the_previous_release_gets_the_sign_in_usage_table_with_one_row_per_sign_in()
    {
        using var connection = WorkspaceAt(48, "kept").Open();

        // Asked, but nothing could be read: every value of a reading may be empty.
        Exec(connection, "INSERT INTO claude_sign_in_usage (name, checked_at, error) VALUES ('main', '2026-12-30T10:00:00Z', 'no answer')");
        Assert.Throws<SqliteException>(() => Exec(connection, "INSERT INTO claude_sign_in_usage (name, checked_at) VALUES ('main', '2026-12-30T10:05:00Z')"));
        Assert.Throws<SqliteException>(() => Exec(connection, "INSERT INTO claude_sign_in_usage (name) VALUES ('second')"));

        Exec(connection, "UPDATE claude_sign_in_usage SET session_percent = 19.5, week_percent = 7, read_at = '2026-12-30T10:05:00Z', error = NULL WHERE name = 'main'");
        Assert.Equal(1, Count(connection, "SELECT COUNT(*) FROM claude_sign_in_usage WHERE session_percent = 19.5 AND week_percent = 7 AND error IS NULL"));
    }

    [Fact]
    public void A_schedule_of_an_older_database_keeps_its_row_and_passes_no_environment_variables()
    {
        var workspace = WorkspaceAt(49, "kept");
        using (var old = new SqliteConnection($"Data Source={workspace.DatabasePath};Pooling=False"))
        {
            old.Open();
            Assert.Equal(0, Count(old, "SELECT COUNT(*) FROM pragma_table_info('prompt_schedules') WHERE name = 'pass_environment'"));
            Exec(old, "INSERT INTO prompt_schedules (project_key, id, name, prompt, repeat, at_time, time_limit_minutes, mcp_servers, extra_write_folders, enabled, created_at, updated_at, allowed_commands) "
                + "VALUES ('p', 's', 'n', 'x', 'daily', '08:00', 10, '[]', '[]', 1, 't', 't', '[\"git status\"]')");
        }

        using var connection = workspace.Open();
        Assert.Equal(1, Count(connection, "SELECT COUNT(*) FROM prompt_schedules WHERE id = 's' AND prompt = 'x' AND allowed_commands = '[\"git status\"]' AND pass_environment IS NULL"));

        Exec(connection, "UPDATE prompt_schedules SET pass_environment = '[\"XDG_RUNTIME_DIR\"]' WHERE id = 's'");
        Assert.Equal(1, Count(connection, "SELECT COUNT(*) FROM prompt_schedules WHERE pass_environment = '[\"XDG_RUNTIME_DIR\"]'"));

        // A database put back to the older version number runs the step again: the column and its value stay.
        Exec(connection, "DELETE FROM schema_version WHERE version > 49");
        Workspace.Workspace.Migrate(connection);
        Assert.Equal(1, Count(connection, "SELECT COUNT(*) FROM prompt_schedules WHERE pass_environment = '[\"XDG_RUNTIME_DIR\"]'"));
    }

    [Fact]
    public void A_fresh_database_and_one_at_the_latest_version_make_no_backup_and_only_the_last_few_stay()
    {
        var fresh = NewWorkspace();
        using (fresh.Open())
        {
        }

        using (fresh.Open())
        {
        }

        Assert.Empty(Workspace.Workspace.Backups(fresh.DatabasePath));

        File.Delete(fresh.DatabasePath);
        var workspace = WorkspaceAt(PreviousReleaseVersion, "x");
        foreach (var from in new[] { 1, 2, 3, 4, 5 })
        {
            File.WriteAllText(Workspace.Workspace.BackupPath(workspace.DatabasePath, from, from + 1), "x");
        }

        using (workspace.Open())
        {
        }

        var kept = Workspace.Workspace.Backups(workspace.DatabasePath).Select(b => b.From).ToList();
        Assert.Equal(Workspace.Workspace.BackupsKept, kept.Count);
        Assert.Equal(PreviousReleaseVersion, kept[0]);
        Assert.DoesNotContain(1, kept);
    }

    [Fact]
    public void The_too_new_message_names_the_backup_to_restore_only_when_there_is_one()
    {
        var workspace = WorkspaceAt(PreviousReleaseVersion, "x");
        using (workspace.Open())
        {
        }

        var unknown = Workspace.Workspace.LatestVersion + 5;
        using (var connection = new SqliteConnection($"Data Source={workspace.DatabasePath};Pooling=False"))
        {
            connection.Open();
            Exec(connection, $"INSERT INTO schema_version (version, name, applied_at) VALUES ({unknown}, 'from-a-branch', 'x')");
        }

        var backup = Workspace.Workspace.Backups(workspace.DatabasePath).Single().Path;
        var error = Assert.Throws<WorkspaceTooNewException>(() => workspace.Open());
        Assert.Contains(backup, error.Message, StringComparison.Ordinal);
        Assert.Contains("stop Autopilot", error.Message, StringComparison.Ordinal);
    }

    private static void Exec(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
