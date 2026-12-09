using Autopilot.Core.Knowledge;

namespace Autopilot.Web;

/// <summary>
/// The Workspace group of the Knowledge page (ADR 0129): the entries of the workspace home folder, <c>home/</c> inside the
/// workspace. They are shown with their folder and content hash, and edited in place, because the folder belongs to Autopilot
/// and has no repository and no pull request. Entry addresses start with <see cref="HomeKnowledge.PathPrefix"/>; each maps to
/// one file: <c>home/AGENTS.md</c> (or <c>CLAUDE.md</c>) is the index file, every other one lies in <c>knowledge/</c>.
/// </summary>
public static class KnowledgeHomePages
{
    public static bool IsHomePath(string? path) =>
        !string.IsNullOrEmpty(path) && path.Replace('\\', '/').Trim().Trim('/').StartsWith(HomeKnowledge.PathPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The home folder of the workspace the page runs in.</summary>
    public static string Folder(ProjectScope scope) => Path.Combine(scope.Workspace.Root, HomeKnowledge.FolderName);

    /// <summary>The group for the tree: where the entries come from, their content hash, a warning when the folder cannot be read, and the entries.</summary>
    public static object Group(ProjectScope scope)
    {
        var folder = Folder(scope);
        var loaded = HomeKnowledge.Load(true, folder);
        return new
        {
            folder,
            exists = Directory.Exists(folder),
            hash = loaded.Hash.Length == 0 ? null : loaded.Hash,
            warning = loaded.Warning,
            entries = loaded.Entries.OrderBy(e => e.Path, StringComparer.Ordinal)
                .Select(e => new { name = Path.GetFileName(e.Path), path = e.Path, type = "entry", kind = e.Kind, title = e.Title, tags = e.Tags }).ToList(),
        };
    }

    /// <summary>One home entry in the shape of GET /kb/entry; throws <see cref="NotFoundException"/> when there is none.</summary>
    public static object Entry(ProjectScope scope, string? path)
    {
        var wanted = Normalize(path);
        var folder = Folder(scope);
        var loaded = HomeKnowledge.Load(true, folder);
        var entry = loaded.Entries.FirstOrDefault(e => string.Equals(e.Path, wanted, StringComparison.OrdinalIgnoreCase))
            ?? throw new NotFoundException($"There is no knowledge entry '{wanted}'.");
        var file = FileOf(folder, entry.Path);
        return new
        {
            entry.Path,
            entry.Title,
            entry.Kind,
            entry.Tags,
            entry.Status,
            updated = entry.Updated?.ToString("yyyy-MM-dd"),
            reviewed = entry.Reviewed?.ToString("yyyy-MM-dd"),
            entry.Sources,
            entry.Always,
            entry.Roles,
            entry.HasFrontMatter,
            markdown = entry.Body,
            version = KnowledgeWriter.VersionOf(file),
            linksTo = Array.Empty<object>(),
            linkedFrom = Array.Empty<object>(),
            home = new { folder, file, hash = loaded.Hash },
        };
    }

    public static object Create(ProjectScope scope, KnowledgeBody b)
    {
        var (rel, abs) = Resolve(scope, b.Path, mustBeInKnowledge: true);
        var text = KnowledgeWriter.Render(rel, b);
        Directory.CreateDirectory(Path.GetDirectoryName(abs)!);
        try
        {
            using var stream = new FileStream(abs, FileMode.CreateNew, FileAccess.Write);
            stream.Write(new System.Text.UTF8Encoding(false).GetBytes(text));
        }
        catch (IOException) when (File.Exists(abs))
        {
            throw new ConflictException($"There is already a knowledge entry '{rel}'.");
        }

        return Entry(scope, rel);
    }

    public static object Update(ProjectScope scope, KnowledgeBody b)
    {
        var (rel, abs) = Resolve(scope, b.Path, mustBeInKnowledge: false);
        var text = KnowledgeWriter.Render(rel, b);
        KnowledgeWriter.CheckVersion(rel, abs, b.Version);
        KnowledgeWriter.WriteAtomically(abs, text);
        return Entry(scope, rel);
    }

    public static object Delete(ProjectScope scope, string? path, string? version)
    {
        var (rel, abs) = Resolve(scope, path, mustBeInKnowledge: false);
        KnowledgeWriter.CheckVersion(rel, abs, version);
        File.Delete(abs);
        return new { deleted = true, path = rel };
    }

    private static string Normalize(string? path) => (path ?? string.Empty).Replace('\\', '/').Trim().Trim('/');

    // home/AGENTS.md and home/CLAUDE.md are the index files; every other entry is in knowledge/ inside the folder.
    private static string FileOf(string folder, string homePath)
    {
        var rest = homePath[HomeKnowledge.PathPrefix.Length..];
        return HomeKnowledge.IndexFiles.Contains(rest, StringComparer.Ordinal)
            ? Path.Combine(folder, rest)
            : Path.Combine(folder, HomeKnowledge.KnowledgeFolder, rest.Replace('/', Path.DirectorySeparatorChar));
    }

    private static (string Rel, string Abs) Resolve(ProjectScope scope, string? path, bool mustBeInKnowledge)
    {
        var raw = (path ?? string.Empty).Trim();
        if (raw.Length == 0) throw new ArgumentException("A path is required.");
        if (raw.Contains('\0')) throw new ArgumentException("The path is not valid.");
        var slashed = raw.Replace('\\', '/');
        if (Path.IsPathRooted(raw) || slashed.StartsWith('/') || slashed.Contains(':'))
            throw new ArgumentException("The path must be relative to the workspace.");
        if (!slashed.StartsWith(HomeKnowledge.PathPrefix, StringComparison.Ordinal))
            throw new ArgumentException($"The path must start with '{HomeKnowledge.PathPrefix}'.");
        var rest = slashed[HomeKnowledge.PathPrefix.Length..];
        if (rest.Split('/').Any(p => p is ".." or "." or ""))
            throw new ArgumentException("The path must not contain '..' or empty parts.");
        if (!rest.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Only .md files can be knowledge entries.");
        var isIndex = HomeKnowledge.IndexFiles.Contains(rest, StringComparer.Ordinal);
        if (isIndex && mustBeInKnowledge)
            throw new ArgumentException($"The index file of the home folder cannot be created here; new entries go under '{HomeKnowledge.PathPrefix}'.");

        var folder = Path.GetFullPath(Folder(scope));
        var abs = Path.GetFullPath(FileOf(folder, slashed));
        var allowed = Path.GetFullPath(Path.Combine(folder, HomeKnowledge.KnowledgeFolder)).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        if (!isIndex && !abs.StartsWith(allowed, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The path must be inside the home folder.");

        // Never write through a link: the folders and the file itself must not be reparse points.
        for (var cur = abs; cur.Length > folder.Length; cur = Path.GetDirectoryName(cur) ?? folder)
        {
            if ((File.Exists(cur) || Directory.Exists(cur)) && (File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("The path goes through a link.");
        }

        return (slashed, abs);
    }
}
