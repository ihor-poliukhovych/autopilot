using System.Text.RegularExpressions;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Research;

/// <summary>
/// The private folders a person approved for the research runs of a project (ADR 0117). This is all the research runner
/// can see: it has no way to add a folder.
/// </summary>
public interface IApprovedResearchFolders
{
    /// <summary>The approved folders, as full paths without a trailing separator.</summary>
    IReadOnlyList<string> List();
}

/// <summary>One approved folder: who approved it and when.</summary>
public sealed record ApprovedResearchFolder(string Folder, string ApprovedBy, DateTimeOffset ApprovedAt);

/// <summary>
/// The approved folders of one project (table <c>research_read_folders</c> of the workspace database, ADR 0117). Only a person
/// writes a row: the command <c>autopilot workspace research-folder</c> is the one caller of <see cref="Add"/> and <see cref="Remove"/>.
/// The table lives outside every worktree and outside the project settings, so no agent tool reaches it. Like the goal
/// checks, the store creates its table itself so an older binary that shares the workspace keeps opening it.
/// </summary>
public sealed class ResearchFolderApprovalStore(Workspace.Workspace workspace, string projectKey) : IApprovedResearchFolders
{
    private const string CreateTable = """
        CREATE TABLE IF NOT EXISTS research_read_folders (
            project_key TEXT NOT NULL,
            folder      TEXT NOT NULL,
            approved_by TEXT NOT NULL,
            approved_at TEXT NOT NULL,
            PRIMARY KEY (project_key, folder)
        );
        """;

    IReadOnlyList<string> IApprovedResearchFolders.List() => Approvals().Select(a => a.Folder).ToList();

    public IReadOnlyList<ApprovedResearchFolder> Approvals()
    {
        using var connection = Open();
        return Db.Query(connection,
            r => new ApprovedResearchFolder(r.GetString(0), r.GetString(1), Db.ParseStamp(r.GetString(2))),
            "SELECT folder, approved_by, approved_at FROM research_read_folders WHERE project_key = $k ORDER BY folder",
            ("$k", projectKey));
    }

    /// <summary>
    /// Approves a folder. Throws <see cref="ArgumentException"/> with a sentence a person can act on when the folder is not a full
    /// path, does not exist, is a filesystem root, or contains or lies inside the workspace folder.
    /// </summary>
    public ApprovedResearchFolder Add(string folder, string approvedBy, DateTimeOffset at)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(approvedBy);
        var full = ResearchFolderPaths.Validate(folder, workspace.Root);
        using var connection = Open();
        Db.Execute(connection,
            "INSERT INTO research_read_folders (project_key, folder, approved_by, approved_at) VALUES ($k, $f, $by, $at) "
            + "ON CONFLICT (project_key, folder) DO UPDATE SET approved_by = $by, approved_at = $at",
            ("$k", projectKey), ("$f", full), ("$by", approvedBy.Trim()), ("$at", Db.Stamp(at)));
        return new ApprovedResearchFolder(full, approvedBy.Trim(), at);
    }

    /// <summary>Withdraws an approval. Returns false when the folder was not approved.</summary>
    public bool Remove(string folder)
    {
        var full = ResearchFolderPaths.Normalize(folder);
        using var connection = Open();
        return Db.Execute(connection, "DELETE FROM research_read_folders WHERE project_key = $k AND folder = $f", ("$k", projectKey), ("$f", full)) > 0;
    }

    private SqliteConnection Open()
    {
        var connection = workspace.Open();
        try
        {
            Db.Execute(connection, CreateTable);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}

/// <summary>Path rules of the approved folders and the search of the folders a task names.</summary>
public static partial class ResearchFolderPaths
{
    private static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>A full path without a trailing separator. Throws <see cref="ArgumentException"/> when the text is not a full path.</summary>
    public static string Normalize(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder.Trim()))
        {
            throw new ArgumentException("The folder must be a full path, for example C:\\Users\\me\\notes or /home/me/notes.");
        }

        var full = Path.GetFullPath(folder.Trim());
        var root = Path.GetPathRoot(full);
        return full == root ? full : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    /// <summary>The folder to store: normalised, existing, resolved through a link, never a root and never the workspace folder or a part of it.</summary>
    public static string Validate(string folder, string workspaceRoot)
    {
        var full = Normalize(folder);
        if (!Directory.Exists(full))
        {
            throw new ArgumentException($"The folder {full} does not exist.");
        }

        if (full == Path.GetPathRoot(full))
        {
            throw new ArgumentException($"{full} is the root of a drive or of the filesystem. Approve the one folder that holds the sources.");
        }

        if (new DirectoryInfo(full).ResolveLinkTarget(returnFinalTarget: true) is { } target)
        {
            full = Normalize(target.FullName);
        }

        if (full == Path.GetPathRoot(full))
        {
            throw new ArgumentException($"{full} is the root of a drive or of the filesystem. Approve the one folder that holds the sources.");
        }

        var workspace = Normalize(workspaceRoot);
        if (Contains(full, workspace) || Contains(workspace, full))
        {
            throw new ArgumentException($"{full} contains or lies inside the Autopilot workspace folder ({workspace}), which holds the database and the settings. Approve another folder.");
        }

        return full;
    }

    /// <summary>True when <paramref name="path"/> is the folder itself or lies below it.</summary>
    public static bool Contains(string folder, string path)
    {
        var f = folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var p = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return p.Equals(f, Comparison)
            || (p.StartsWith(f, Comparison) && p.Length > f.Length && (p[f.Length] == Path.DirectorySeparatorChar || p[f.Length] == Path.AltDirectorySeparatorChar));
    }

    /// <summary>
    /// The full paths a task text names that lie outside the repository: a drive path, a network path, <c>~/...</c>, or a path under a
    /// well-known system root (/home, /Users, /mnt, /srv, /opt, /var, /data, /media, /Volumes, /etc, /root). Other text, such as a
    /// URL or a route, is not a named folder.
    /// </summary>
    public static IReadOnlyList<string> Named(string text, string repositoryRoot, string userProfile)
    {
        var found = new List<string>();
        foreach (Match match in NamedPattern().Matches(text ?? string.Empty))
        {
            var raw = match.Value.TrimEnd('.', ',', ';', ':', ')', ']', '}', '\'', '"', '!', '?');
            if (raw.StartsWith("~/", StringComparison.Ordinal) || raw.StartsWith("~\\", StringComparison.Ordinal))
            {
                raw = Path.Combine(userProfile, raw[2..]);
            }

            if (!OperatingSystem.IsWindows() && (raw.StartsWith("\\\\", StringComparison.Ordinal) || (raw.Length > 1 && raw[1] == ':')))
            {
                continue; // A drive or network path means nothing on this system.
            }

            string full;
            try
            {
                full = Path.GetFullPath(raw);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (!Path.IsPathFullyQualified(full) || Contains(repositoryRoot, full) || found.Contains(full, StringComparer.Ordinal))
            {
                continue;
            }

            found.Add(full);
        }

        return found;
    }

    [GeneratedRegex(@"(?<![\w/\\.:~-])(?:[A-Za-z]:[\\/]|\\\\[^\s\\/]+[\\/]|~[\\/]|/(?:home|Users|mnt|srv|opt|var|data|media|Volumes|etc|root)/)[^\s""'<>|*?`]*")]
    private static partial Regex NamedPattern();
}
