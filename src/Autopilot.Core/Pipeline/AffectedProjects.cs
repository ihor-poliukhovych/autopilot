namespace Autopilot.Core.Pipeline;

/// <summary>
/// Finds the .NET projects a change touches: for each changed file, the nearest folder up the tree (up to the worktree
/// root) that holds a .csproj. It only reads the folders and never writes a project file.
/// </summary>
public static class AffectedProjects
{
    /// <summary>
    /// The project files (paths relative to <paramref name="root"/>, with forward slashes, sorted) that own the changed
    /// files. A file with no project above it adds nothing; a deleted file counts through its nearest existing folder.
    /// </summary>
    public static IReadOnlyList<string> Find(string root, IEnumerable<string> changedFiles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(changedFiles);
        var rootFull = Path.GetFullPath(root);
        var found = new SortedSet<string>(StringComparer.Ordinal);
        var checkedFolders = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var file in changedFiles)
        {
            if (string.IsNullOrWhiteSpace(file))
            {
                continue;
            }

            var folder = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(rootFull, file.Replace('/', Path.DirectorySeparatorChar))));
            while (folder is not null && IsInside(rootFull, folder))
            {
                if (!checkedFolders.TryGetValue(folder, out var projects))
                {
                    projects = Directory.Exists(folder)
                        ? [.. Directory.EnumerateFiles(folder, "*.csproj", SearchOption.TopDirectoryOnly)]
                        : [];
                    checkedFolders[folder] = projects;
                }

                if (projects.Length > 0)
                {
                    foreach (var project in projects)
                    {
                        found.Add(Path.GetRelativePath(rootFull, project).Replace('\\', '/'));
                    }

                    break;
                }

                folder = Path.GetDirectoryName(folder);
            }
        }

        return [.. found];
    }

    private static bool IsInside(string root, string folder) =>
        folder.Length >= root.Length && folder.StartsWith(root, StringComparison.OrdinalIgnoreCase);
}
