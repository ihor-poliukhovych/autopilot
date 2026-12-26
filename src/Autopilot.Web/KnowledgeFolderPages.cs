using Autopilot.Core.Config;
using Autopilot.Core.Knowledge;

namespace Autopilot.Web;

/// <summary>The body of the Settings check of a knowledge folder path.</summary>
public sealed record KbFolderCheckBody(string? Path);

/// <summary>
/// The Knowledge folder group of the Knowledge page (ADR 0274): the folder a person set as <c>kb.folder</c> in Settings. It is read
/// fresh on every request (never from the knowledge view cache) and only read: the page has no way to write to it. Entry addresses
/// start with <see cref="FolderKnowledge.PathPrefix"/>.
/// </summary>
public static class KnowledgeFolderPages
{
    public const string ReadOnlyMessage = "The knowledge folder is read only; edit the file in your own editor.";

    /// <summary>The most files and folders of any kind the Settings check visits, so a huge folder cannot hold the request.</summary>
    private const int CheckEntryLimit = 20_000;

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
        var problem = FolderKnowledge.Problem(path, scope.Project.RepositoryFolder, dataFolder: scope.DataFolder);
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

            var (files, folders, empty) = Count(root);
            return new { ok = true, problem = (string?)null, exists = true, files, folders, empty };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new { ok = true, problem = (string?)null, exists = false, files = 0, folders = 0, empty = 0 };
        }
    }

    /// <summary>
    /// Counts the folders, the <c>.md</c> files and the 0-byte ones below <paramref name="root"/>. Links are skipped. It stops
    /// after <paramref name="maxEntries"/> entries of any kind, so the numbers of a bigger folder are lower bounds.
    /// </summary>
    internal static (int Files, int Folders, int Empty) Count(string root, int maxEntries = CheckEntryLimit)
    {
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var pending = new Stack<string>([root]);
        int visited = 0, files = 0, folders = 0, empty = 0;
        while (visited < maxEntries && pending.TryPop(out var dir))
        {
            try
            {
                foreach (var entry in new DirectoryInfo(dir).EnumerateFileSystemInfos())
                {
                    if (++visited > maxEntries)
                    {
                        break;
                    }

                    if (FolderKnowledge.IsLink(entry.FullName))
                    {
                        continue;
                    }

                    if (entry is DirectoryInfo)
                    {
                        folders++;
                        pending.Push(entry.FullName);
                    }
                    else if (entry is FileInfo file && file.Name.EndsWith(".md", comparison))
                    {
                        files++;
                        empty += file.Length == 0 ? 1 : 0;
                    }
                }
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && dir != root)
            {
                // A folder that cannot be listed is not counted; the page names it when it loads.
            }
        }

        return (files, folders, empty);
    }
}
