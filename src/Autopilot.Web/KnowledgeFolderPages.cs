using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;

namespace Autopilot.Web;

/// <summary>
/// The Knowledge folder group of the Knowledge page (ADR 0273): the folder a person set as <c>kb.folder</c> in Settings. It is read
/// fresh on every request (never from the knowledge view cache) and only read: the page has no way to write to it. Entry addresses
/// start with <see cref="FolderKnowledge.PathPrefix"/>.
/// </summary>
public static class KnowledgeFolderPages
{
    public const string ReadOnlyMessage = "The knowledge folder is read only; edit the file in your own editor.";

    /// <summary>The most files the Settings check counts, so a huge folder cannot hold the request.</summary>
    private const int CheckLimit = 20_000;

    public static bool IsFolderPath(string? path) =>
        !string.IsNullOrEmpty(path) && path.Replace('\\', '/').Trim().Trim('/').StartsWith(FolderKnowledge.PathPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>The configured folder of the project, or null when none is set. Read from the settings of the project itself.</summary>
    public static string? Configured(ProjectScope scope)
    {
        try
        {
            var folder = scope.Settings.Read().Config.Kb?.Folder;
            return FolderKnowledge.IsSet(folder) ? folder!.Trim() : null;
        }
        catch (ConfigException)
        {
            return null;
        }
    }

    /// <summary>Returns the scope, or throws (400) when the path is a knowledge folder path of a project that has one: the page may not write it.</summary>
    public static ProjectScope RejectWrite(ProjectScope scope, string? path)
    {
        if (IsFolderPath(path) && Configured(scope) is not null)
        {
            throw new ArgumentException(ReadOnlyMessage);
        }

        return scope;
    }

    /// <summary>The group for the tree; null (no <c>folder</c> key at all) when the project has no knowledge folder.</summary>
    public static object? Group(ProjectScope scope)
    {
        var folder = Configured(scope);
        if (folder is null)
        {
            return null;
        }

        var loaded = FolderKnowledge.Load(folder);
        return new
        {
            path = loaded.Path ?? folder,
            exists = loaded.Exists,
            hash = loaded.Hash.Length == 0 ? null : loaded.Hash,
            warning = loaded.Warning,
            count = loaded.Count,
            nodes = loaded.Nodes.Select(Node).ToList(),
        };
    }

    private static object Node(FolderNode n) => new
    {
        name = n.Name,
        path = n.Path,
        type = n.IsFolder ? "folder" : "entry",
        empty = n.Empty,
        size = n.Size,
        kind = n.Entry?.Kind,
        title = n.Entry?.Title ?? n.Name,
        summary = n.Entry?.Summary,
        tags = n.Entry?.Tags ?? [],
        updated = n.Entry?.Updated?.ToString("yyyy-MM-dd"),
        children = n.Children.Select(Node).ToList(),
    };

    /// <summary>One entry of the folder in the shape of the home entry; 400 for a bad path, 404 for an unknown one.</summary>
    public static object Entry(ProjectScope scope, string? path)
    {
        var folder = Configured(scope) ?? throw new NotFoundException($"There is no knowledge entry '{path}'.");
        var wanted = (path ?? string.Empty).Replace('\\', '/').Trim().Trim('/');
        var file = FolderKnowledge.ResolveFile(folder, wanted, out var bad);
        if (bad)
        {
            throw new ArgumentException("The path is not a knowledge folder entry: it needs the folder/ prefix, no '..' or empty parts, and a .md file.");
        }

        if (file is null)
        {
            throw new NotFoundException($"There is no knowledge entry '{wanted}'.");
        }

        string text;
        try
        {
            text = File.ReadAllText(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new NotFoundException($"The knowledge entry '{wanted}' could not be read: {ex.Message}");
        }

        var hash = FolderKnowledge.Load(folder).Hash;
        var info = new FileInfo(file);
        var empty = FolderKnowledge.IsBlank(text);
        var entry = empty ? null : FrontMatter.Parse(wanted, text, KbKinds.Note);
        return new
        {
            Path = wanted,
            Title = entry?.Title ?? info.Name,
            Kind = string.IsNullOrWhiteSpace(entry?.Kind) ? KbKinds.Note : entry!.Kind,
            Tags = entry?.Tags ?? [],
            Status = entry?.Status,
            updated = entry?.Updated?.ToString("yyyy-MM-dd") ?? info.LastWriteTimeUtc.ToString("yyyy-MM-dd"),
            reviewed = entry?.Reviewed?.ToString("yyyy-MM-dd"),
            Sources = entry?.Sources ?? [],
            Always = entry?.Always ?? false,
            Roles = entry?.Roles ?? [],
            HasFrontMatter = entry?.HasFrontMatter ?? false,
            empty,
            size = info.Length,
            markdown = empty ? string.Empty : entry!.Body,
            version = KnowledgeWriter.VersionOf(file),
            linksTo = Array.Empty<object>(),
            linkedFrom = Array.Empty<object>(),
            folder = new { path = folder, file, hash },
        };
    }

    /// <summary>
    /// The read-only check behind the Settings hint: the same validation as the save, then the numbers of the folder from names and
    /// sizes only (file contents are never read). Only a 0-byte file counts as empty here; the page also marks a file with no text.
    /// </summary>
    public static object Check(ProjectScope scope, string? path)
    {
        var problem = FolderKnowledge.Problem(path, scope.Project.RepositoryFolder);
        if (!FolderKnowledge.IsSet(path))
        {
            return new { ok = true, problem = (string?)null, exists = false, files = 0, folders = 0, empty = 0 };
        }

        if (problem is not null)
        {
            return new { ok = false, problem, exists = false, files = 0, folders = 0, empty = 0 };
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path!.Trim()));
        try
        {
            if (!Directory.Exists(root) || FolderKnowledge.IsLink(root))
            {
                return new { ok = true, problem = (string?)null, exists = false, files = 0, folders = 0, empty = 0 };
            }

            int files = 0, folders = 0, empty = 0;
            Count(root, ref files, ref folders, ref empty);
            return new { ok = true, problem = (string?)null, exists = true, files, folders, empty };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new { ok = true, problem = (string?)null, exists = false, files = 0, folders = 0, empty = 0 };
        }
    }

    private static void Count(string dir, ref int files, ref int folders, ref int empty)
    {
        foreach (var d in Directory.GetDirectories(dir).Where(d => !FolderKnowledge.IsLink(d)))
        {
            if (files >= CheckLimit)
            {
                return;
            }

            folders++;
            try
            {
                Count(d, ref files, ref folders, ref empty);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A folder that cannot be listed is not counted; the page names it when it loads.
            }
        }

        foreach (var f in Directory.GetFiles(dir, "*.md").Where(f => !FolderKnowledge.IsLink(f)))
        {
            files++;
            if (new FileInfo(f).Length == 0)
            {
                empty++;
            }
        }
    }
}
