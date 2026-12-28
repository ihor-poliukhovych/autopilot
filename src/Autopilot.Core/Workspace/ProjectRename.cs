using System.Globalization;
using Autopilot.Core.Pool;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Workspace;

/// <summary>What a rename moves: the folder and the number of rows per table (ADR 0087).</summary>
public sealed record ProjectRenamePlan(
    string OldKey,
    string NewKey,
    string OldFolder,
    string NewFolder,
    bool FolderExists,
    IReadOnlyList<(string Table, int Rows)> Rows);

/// <summary>The project key rename was refused; the message says why.</summary>
public sealed class ProjectRenameException(string message) : Exception(message);

/// <summary>
/// Renames a project key: the folder <c>projects/&lt;old&gt;</c> and every row keyed by the project in the workspace
/// database, in one transaction. The old key stays as an alias (<c>project_aliases</c>) so old links and
/// <c>--project &lt;old&gt;</c> still work. Refused while a pool run, a job or a triage of the project is active.
/// </summary>
public sealed class ProjectRename(Workspace workspace, Func<int, bool>? isProcessAlive = null, TimeProvider? clock = null, Action? afterFolderMove = null)
{
    private const string WebhookSecretPrefix = "notifications.webhook.secret.";
    private const string RunCommandPrefix = "pool.runCommand.";

    private readonly Func<int, bool> _isAlive = isProcessAlive ?? ProjectRunLock.IsAlive;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Checks everything and counts what would move. Changes nothing. Throws <see cref="ProjectRenameException"/>.</summary>
    public ProjectRenamePlan Plan(string oldKey, string newKey)
    {
        var registry = new ProjectRegistry(workspace);
        if (!ProjectRegistry.IsValidKey(newKey))
        {
            throw new ProjectRenameException(ProjectRegistry.InvalidKeyMessage(newKey));
        }

        if (registry.Get(oldKey) is null)
        {
            throw new ProjectRenameException($"There is no project \"{oldKey}\".");
        }

        if (string.Equals(oldKey, newKey, StringComparison.Ordinal))
        {
            throw new ProjectRenameException($"The project is already called \"{newKey}\".");
        }

        if (registry.Get(newKey) is not null)
        {
            throw new ProjectRenameException($"A project with the key \"{newKey}\" already exists.");
        }

        if (registry.AliasTarget(newKey) is { } target)
        {
            throw new ProjectRenameException($"\"{newKey}\" is already an alias of project \"{target}\".");
        }

        var oldFolder = workspace.ProjectFolder(oldKey);
        var newFolder = workspace.ProjectFolder(newKey);
        if (Directory.Exists(newFolder) || File.Exists(newFolder))
        {
            throw new ProjectRenameException($"The folder {newFolder} already exists. Move it away first.");
        }

        if (ActiveWork(oldKey) is { } active)
        {
            throw new ProjectRenameException($"Project \"{oldKey}\" is busy: {active} Stop it (pause the pool) and run the rename again.");
        }

        using var connection = workspace.Open();
        return new ProjectRenamePlan(oldKey, newKey, oldFolder, newFolder, Directory.Exists(oldFolder), CountRows(connection, oldKey));
    }

    /// <summary>
    /// Renames the project. The rows change in one transaction that is committed only after the folder moved, so a
    /// failure of either leaves both as they were.
    /// </summary>
    public ProjectRenamePlan Apply(string oldKey, string newKey)
    {
        var plan = Plan(oldKey, newKey);
        using var connection = workspace.Open();
        using var transaction = Workspace.BeginWrite(connection);
        var moved = false;
        try
        {
            // Re-check under the write lock: a run that started since Plan must not be renamed under.
            if (ActiveWork(oldKey) is { } active)
            {
                throw new ProjectRenameException($"Project \"{oldKey}\" is busy: {active} Stop it (pause the pool) and run the rename again.");
            }

            // The task comments and history point to tasks by (project_key, number); both sides change in this transaction.
            Execute(connection, transaction, "PRAGMA defer_foreign_keys = ON");
            foreach (var (table, _) in plan.Rows.Where(r => r.Table is not ("projects" or "workspace_settings")))
            {
                Execute(connection, transaction, $"UPDATE \"{table}\" SET project_key = $n WHERE project_key = $o", ("$n", newKey), ("$o", oldKey));
            }

            Execute(connection, transaction, "UPDATE workspace_settings SET name = $n WHERE name = $o", ("$n", WebhookSecretPrefix + newKey), ("$o", WebhookSecretPrefix + oldKey));
            Execute(connection, transaction, "UPDATE workspace_settings SET name = $n WHERE name = $o", ("$n", RunCommandPrefix + newKey), ("$o", RunCommandPrefix + oldKey));
            Execute(connection, transaction, "UPDATE project_aliases SET key = $n WHERE key = $o", ("$n", newKey), ("$o", oldKey));
            Execute(connection, transaction, "INSERT INTO project_aliases (alias, key, created_at) VALUES ($a, $n, $t)",
                ("$a", oldKey), ("$n", newKey), ("$t", _clock.GetUtcNow().ToString("o", CultureInfo.InvariantCulture)));
            Execute(connection, transaction, "UPDATE projects SET key = $n WHERE key = $o", ("$n", newKey), ("$o", oldKey));

            if (plan.FolderExists)
            {
                Directory.Move(plan.OldFolder, plan.NewFolder);
                moved = true;
            }

            afterFolderMove?.Invoke(); // a test hook: a failure here must undo the rows and the folder

            transaction.Commit();
        }
        catch
        {
            transaction.Rollback();
            if (moved && Directory.Exists(plan.NewFolder) && !Directory.Exists(plan.OldFolder))
            {
                Directory.Move(plan.NewFolder, plan.OldFolder);
            }

            throw;
        }

        if (plan.FolderExists)
        {
            new WorkspaceHistory(workspace.Root).RecordRename(oldKey, newKey);
            SessionRecordPaths.Move(workspace.Root, plan.OldFolder, plan.NewFolder);
        }

        return plan;
    }

    /// <summary>A sentence about what is active for the project, or null when nothing is.</summary>
    private string? ActiveWork(string key)
    {
        if (new ProjectRunLock(workspace, _isAlive, clock: _clock).Holder(key) is { } holder)
        {
            return $"{holder.Owner} is running (process {holder.Pid}).";
        }

        if (new PoolStateStore(workspace, key).IsRunAlive(_clock.GetUtcNow(), PoolStateStore.DefaultStaleAfter, _isAlive, -1))
        {
            return "a pool run is alive.";
        }

        string[] ids;
        using (var connection = workspace.Open())
        {
            ids = Db.Query(connection, r => r.GetString(0), "SELECT work_item_id FROM task_locks WHERE project_key = $k", ("$k", key)).ToArray();
        }

        var tasks = new TaskRunLock(workspace, _isAlive, clock: _clock);
        foreach (var id in ids)
        {
            if (tasks.Holder(key, id) is { } held)
            {
                return id.StartsWith("@triage-", StringComparison.Ordinal)
                    ? $"a triage of task {id["@triage-".Length..]} is running ({held.Owner}, process {held.Pid})."
                    : $"task {id} is being worked on ({held.Owner}, process {held.Pid}).";
            }
        }

        return null;
    }

    /// <summary>Every table with a project_key column, plus the projects row and the keyed settings, with the rows each would change.</summary>
    private static IReadOnlyList<(string Table, int Rows)> CountRows(SqliteConnection connection, string key)
    {
        var rows = new List<(string, int)>();
        foreach (var table in TablesWithProjectKey(connection))
        {
            var count = Convert.ToInt32(Scalar(connection, $"SELECT COUNT(*) FROM \"{table}\" WHERE project_key = $k", ("$k", key)), CultureInfo.InvariantCulture);
            rows.Add((table, count));
        }

        rows.Add(("projects", 1));
        var settings = Convert.ToInt32(Scalar(connection,
            "SELECT COUNT(*) FROM workspace_settings WHERE name IN ($a, $b)", ("$a", WebhookSecretPrefix + key), ("$b", RunCommandPrefix + key)), CultureInfo.InvariantCulture);
        rows.Add(("workspace_settings", settings));
        return rows;
    }

    private static List<string> TablesWithProjectKey(SqliteConnection connection)
    {
        var names = Db.Query(connection, r => r.GetString(0), "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name");
        var result = new List<string>();
        foreach (var name in names)
        {
            var columns = Db.Query(connection, r => r.GetString(1), $"PRAGMA table_info(\"{name}\")");
            if (columns.Contains("project_key", StringComparer.Ordinal))
            {
                result.Add(name);
            }
        }

        return result;
    }

    private static object? Scalar(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Db.Command(connection, sql, parameters);
        return command.ExecuteScalar();
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = Db.Command(connection, sql, parameters);
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }
}
