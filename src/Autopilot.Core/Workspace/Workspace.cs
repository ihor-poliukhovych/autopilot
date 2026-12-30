using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Workspace;

/// <summary>
/// The per-user folder that holds everything Autopilot knows about its projects: one SQLite
/// database (<c>autopilot.db</c>) and a <c>projects/&lt;key&gt;/</c> folder per project. It is never inside a repository.
/// </summary>
public sealed class Workspace
{
    public const string EnvironmentVariable = "AUTOPILOT_WORKSPACE";
    public const string DefaultFolderName = ".autopilot";
    public const string DatabaseFileName = "autopilot.db";

    private const string MigrationPrefix = "Autopilot.Core.Migrations.";

    public Workspace(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.GetFullPath(root);
    }

    public string Root { get; }

    public string DatabasePath => Path.Combine(Root, DatabaseFileName);

    public string ProjectsFolder => Path.Combine(Root, "projects");

    /// <summary>The folder of one project's settings, tasks and run output.</summary>
    public string ProjectFolder(string key) => Path.Combine(ProjectsFolder, key);

    /// <summary>The explicit path, else <c>AUTOPILOT_WORKSPACE</c>, else <c>.autopilot</c> in the user profile.</summary>
    public static string ResolveRoot(string? explicitPath, Func<string, string?>? getEnvironment = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Path.GetFullPath(explicitPath);
        }

        var fromEnvironment = (getEnvironment ?? Environment.GetEnvironmentVariable)(EnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return Path.GetFullPath(fromEnvironment);
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), DefaultFolderName);
    }

    /// <summary>
    /// Like <see cref="ResolveRoot"/>. When the default location is used and only the folder of the old product
    /// name exists, it is moved first (see <see cref="LegacyWorkspaceMigration"/>); <paramref name="notice"/> gets
    /// the message for the person, if any.
    /// </summary>
    public static Workspace Resolve(string? explicitPath, Func<string, string?>? getEnvironment = null, Action<string>? notice = null, string? userProfile = null)
    {
        var root = ResolveRoot(explicitPath, getEnvironment);
        var profile = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(explicitPath)
            && string.IsNullOrWhiteSpace((getEnvironment ?? Environment.GetEnvironmentVariable)(EnvironmentVariable))
            && !string.IsNullOrWhiteSpace(profile))
        {
            var result = LegacyWorkspaceMigration.Apply(profile);
            if (result.Message is not null)
            {
                notice?.Invoke(result.Message);
            }

            if (result.Outcome != LegacyMigrationOutcome.NotNeeded)
            {
                root = result.Root;
            }
        }

        return new Workspace(root);
    }

    /// <summary>How long a connection waits for a lock held by another connection before SQLite reports "database is locked".</summary>
    public static readonly TimeSpan DefaultBusyTimeout = TimeSpan.FromSeconds(30);

    public TimeSpan BusyTimeout { get; init; } = DefaultBusyTimeout;

    /// <summary>
    /// Sets the busy timeout and WAL journal mode (a writer then waits for a short lock and readers do not block it).
    /// The WAL mode is stored in the file, so it is switched only when the file is not in it yet.
    /// </summary>
    public static void ConfigureConnection(SqliteConnection connection, TimeSpan busyTimeout)
    {
        ArgumentNullException.ThrowIfNull(connection);

        // Microsoft.Data.Sqlite retries SQLITE_BUSY itself until the command timeout (0 would mean forever), so the
        // wait that applies is this one, rounded up to whole seconds, not only the PRAGMA.
        connection.DefaultTimeout = Math.Max(1, (int)Math.Ceiling(busyTimeout.TotalSeconds));
        using (var timeout = connection.CreateCommand())
        {
            timeout.CommandText = "PRAGMA busy_timeout = " + ((long)busyTimeout.TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
            timeout.ExecuteNonQuery();
        }

        // The test projects keep the journal in memory (D-099); that mode replaces WAL there.
        if (SqliteJournal.InMemory)
        {
            SqliteJournal.Apply(connection);
            return;
        }

        string? mode;
        using (var read = connection.CreateCommand())
        {
            read.CommandText = "PRAGMA journal_mode";
            mode = read.ExecuteScalar() as string;
        }

        if (!string.Equals(mode, "wal", StringComparison.OrdinalIgnoreCase))
        {
            using var wal = connection.CreateCommand();
            wal.CommandText = "PRAGMA journal_mode = WAL";
            wal.ExecuteNonQuery();
        }
    }

    /// <summary>Starts a write (IMMEDIATE) transaction: it takes the write lock at once, waiting for the busy timeout, instead of failing on a later upgrade.</summary>
    public static SqliteTransaction BeginWrite(SqliteConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return connection.BeginTransaction(deferred: false);
    }

    // The databases this process has migrated or checked (ADR 0201). The migrations run once per process and database;
    // every later open only reads the highest version from schema_version, so a newer build that migrated the
    // database in the meantime is still noticed (ADR 0100).
    private static readonly object MigrationLock = new();
    private static readonly HashSet<string> CheckedDatabases = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>Opens the database, creating the folder and applying the missing migrations first (once per process; see ADR 0201).</summary>
    public SqliteConnection Open()
    {
        Directory.CreateDirectory(Root);
        PrivateFolder.Ensure(Root);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Pooling = false,
        }.ToString());
        connection.Open();
        try
        {
            ConfigureConnection(connection, BusyTimeout);
            lock (MigrationLock)
            {
                var applied = AppliedVersion(connection);
                var latest = LatestVersion;
                if (applied > latest)
                {
                    throw new WorkspaceTooNewException(Updates.AppVersion.Current().Number, applied, latest, DatabasePath);
                }

                if (applied > 0 && applied < latest)
                {
                    BackUp(connection, DatabasePath, applied, latest);
                }

                if (applied != latest || !CheckedDatabases.Contains(DatabasePath))
                {
                    Migrate(connection);
                    CheckedDatabases.Add(DatabasePath);
                }
            }
        }
        catch
        {
            connection.Dispose();
            throw;
        }

        return connection;
    }

    /// <summary>How many migration backups stay next to the database (ADR 0232).</summary>
    public const int BackupsKept = 3;

    /// <summary>The backup file taken before migrating from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public static string BackupPath(string databasePath, int from, int to) =>
        databasePath + ".v" + from.ToString(CultureInfo.InvariantCulture) + "-to-v" + to.ToString(CultureInfo.InvariantCulture) + ".bak";

    /// <summary>The backups next to the database, newest (highest from-version) first.</summary>
    public static IReadOnlyList<(int From, int To, string Path)> Backups(string databasePath)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(databasePath))!;
        var name = Path.GetFileName(databasePath);
        var result = new List<(int, int, string)>();
        if (!Directory.Exists(folder))
        {
            return result;
        }

        foreach (var file in Directory.EnumerateFiles(folder, name + ".v*-to-v*.bak"))
        {
            var rest = Path.GetFileName(file)[(name.Length + 2)..^4];
            var parts = rest.Split("-to-v");
            if (parts.Length == 2
                && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var from)
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var to))
            {
                result.Add((from, to, file));
            }
        }

        return result.OrderByDescending(b => b.Item1).ThenByDescending(b => b.Item2).ToList();
    }

    // Checkpoints the WAL, copies the database next to itself and drops the oldest backups. Nothing restores it by itself.
    private static void BackUp(SqliteConnection connection, string databasePath, int from, int to)
    {
        try
        {
            using (var checkpoint = connection.CreateCommand())
            {
                checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
                checkpoint.ExecuteNonQuery();
            }

            var target = BackupPath(databasePath, from, to);
            using (var source = new FileStream(databasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var copy = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                source.CopyTo(copy);
            }

            foreach (var old in Backups(databasePath).Skip(BackupsKept))
            {
                File.Delete(old.Path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            throw new WorkspaceException($"Autopilot could not back up {databasePath} before migrating it from {from} to {to}, so nothing was changed: {ex.Message}");
        }
    }

    /// <summary>The highest migration number this build records in <c>schema_version</c>.</summary>
    public static int LatestVersion => Migrations().Max(m => m.Version);

    /// <summary>The highest migration recorded in the database of this connection; 0 when there is none, or no <c>schema_version</c> table yet.</summary>
    public static int AppliedVersion(SqliteConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var exists = connection.CreateCommand();
        exists.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'schema_version'";
        if (Convert.ToInt64(exists.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            return 0;
        }

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_version";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Applies the numbered migrations (<c>001-name.sql</c>, and the code steps in <see cref="CodeSteps"/>) not applied
    /// yet, each in one transaction. The schema is made only by them (ADR 0201).
    /// </summary>
    public static void Migrate(SqliteConnection connection, int? upTo = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE IF NOT EXISTS schema_version (version INTEGER NOT NULL PRIMARY KEY, name TEXT NOT NULL, applied_at TEXT NOT NULL)";
            create.ExecuteNonQuery();
        }

        var known = Migrations();
        var applied = new List<(int Version, string Name)>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT version, name FROM schema_version ORDER BY version";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                applied.Add((reader.GetInt32(0), reader.GetString(1)));
            }
        }

        CheckAppliedMigrations(applied, known.Select(m => (m.Version, m.Name)).ToList(), connection.DataSource);
        var current = applied.Count == 0 ? 0 : applied.Max(a => a.Version);

        foreach (var migration in known.Where(m => m.Version > current && (upTo is null || m.Version <= upTo)))
        {
            using var transaction = connection.BeginTransaction();
            if (migration.Code is not null)
            {
                migration.Code(connection, transaction);
            }
            else
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = migration.Sql;
                command.ExecuteNonQuery();
            }

            using (var record = connection.CreateCommand())
            {
                record.Transaction = transaction;
                record.CommandText = "INSERT INTO schema_version (version, name, applied_at) VALUES ($v, $n, $t)";
                record.Parameters.AddWithValue("$v", migration.Version);
                record.Parameters.AddWithValue("$n", migration.Name);
                record.Parameters.AddWithValue("$t", TimeProvider.System.GetUtcNow().ToString("o", CultureInfo.InvariantCulture));
                record.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }

    /// <summary>
    /// Refuses, before anything is changed, a database whose applied migrations are not this build's: a number this
    /// build does not have, or a number with another name (two branches used the same number for different scripts).
    /// </summary>
    public static void CheckAppliedMigrations(IReadOnlyList<(int Version, string Name)> applied, IReadOnlyList<(int Version, string Name)> known, string? databasePath)
    {
        var byVersion = known.ToDictionary(k => k.Version, k => k.Name);
        var latest = known.Count == 0 ? 0 : known.Max(k => k.Version);
        if (applied.Count > 0 && applied.Max(a => a.Version) > latest)
        {
            throw new WorkspaceTooNewException(Updates.AppVersion.Current().Number, applied.Max(a => a.Version), latest, databasePath);
        }

        foreach (var (version, name) in applied)
        {
            if (!byVersion.TryGetValue(version, out var expected))
            {
                throw new WorkspaceException(
                    $"The workspace database {databasePath} has migration {version} ('{name}'), which this build of Autopilot does not have. "
                    + "It was probably changed by another version or a development branch. Nothing was changed. "
                    + "Update Autopilot if this is an older build; otherwise stop Autopilot, back up the database file (copy autopilot.db and its -wal and -shm files) and restore a backup taken before that migration.");
            }

            if (!string.Equals(expected, name, StringComparison.Ordinal))
            {
                throw new WorkspaceException(
                    $"The workspace database {databasePath} has migration {version} named '{name}', but this build has migration {version} named '{expected}'. "
                    + "Two versions used the same number for different changes. Nothing was changed. "
                    + "Stop Autopilot, back up the database file (copy autopilot.db and its -wal and -shm files), and run the build that applied '" + name + "' or restore an earlier backup.");
            }
        }
    }

    // Read once: the list is asked for by every migration run and by the version checks.
    private static readonly Lazy<List<Step>> Scripts = new(ReadMigrations);

    /// <summary>One migration: a script of the embedded <c>.sql</c> files, or a code step registered in <see cref="CodeSteps"/>.</summary>
    private sealed record Step(int Version, string Name, string Sql, Action<SqliteConnection, SqliteTransaction>? Code = null);

    // Steps that cannot be plain SQL, for example "add this column unless the table has it". They are ordered by number
    // with the scripts; a number is used once.
    private static readonly Step[] CodeSteps =
    [
        new(StoreColumnsMigration.Version, StoreColumnsMigration.Name, string.Empty, StoreColumnsMigration.Apply),
        new(RunModelMigration.Version, RunModelMigration.Name, string.Empty, RunModelMigration.Apply),
        new(SchedulePassEnvironmentMigration.Version, SchedulePassEnvironmentMigration.Name, string.Empty, SchedulePassEnvironmentMigration.Apply),
    ];

    private static List<Step> Migrations() => Scripts.Value;

    private static List<Step> ReadMigrations()
    {
        var assembly = typeof(Workspace).Assembly;
        var list = new List<Step>();
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.StartsWith(MigrationPrefix, StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal)))
        {
            var file = resource[MigrationPrefix.Length..];
            var number = file.Split('-')[0];
            if (!int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var version))
            {
                throw new InvalidOperationException($"Migration {file} must start with a number.");
            }

            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            list.Add(new Step(version, file[..^4], reader.ReadToEnd()));
        }

        list.AddRange(CodeSteps);
        var duplicate = list.GroupBy(s => s.Version).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            throw new InvalidOperationException($"Migration number {duplicate.Key} is used twice: {string.Join(", ", duplicate.Select(s => s.Name))}.");
        }

        return list.OrderBy(m => m.Version).ToList();
    }
}

/// <summary>The workspace cannot be used; the message says why.</summary>
public class WorkspaceException(string message) : Exception(message);

/// <summary>The workspace database has a migration newer than this build knows: this build is the older one and must be updated.</summary>
public sealed class WorkspaceTooNewException(string buildVersion, int databaseVersion, int latestVersion, string? databasePath = null)
    : WorkspaceException(BuildMessage(buildVersion, databaseVersion, latestVersion, databasePath))
{
    private static string BuildMessage(string buildVersion, int databaseVersion, int latestVersion, string? databasePath)
    {
        var text = $"This Autopilot (version {buildVersion}) is older than the workspace database (migration {databaseVersion}). Update with: autopilot update";
        if (databasePath is null)
        {
            return text;
        }

        var backup = Workspace.Backups(databasePath).Where(b => b.From <= latestVersion).Select(b => b.Path).FirstOrDefault();
        return backup is null
            ? text
            : text + $". Or go back to this build: stop Autopilot, then copy {backup} over {databasePath} (the backup taken before the migration; data written since is lost).";
    }

    public string BuildVersion { get; } = buildVersion;

    /// <summary>The highest migration applied in the database.</summary>
    public int DatabaseVersion { get; } = databaseVersion;

    /// <summary>The highest migration this build has.</summary>
    public int LatestVersion { get; } = latestVersion;
}
