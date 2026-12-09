using Autopilot.Core.Knowledge;

namespace Autopilot.Web;

/// <summary>Read-only view of the knowledge base for the Knowledge page: the tree and one entry.</summary>
public static class KnowledgeReader
{
    /// <summary>The tree, with how many proposals wait and when the view it was read from was computed (UTC).</summary>
    public static object Tree(ProjectScope scope, int proposals, DateTimeOffset viewAt, object? storage = null)
    {
        var tree = KnowledgeScanner.Scan(scope.Project.RepositoryFolder);
        var roots = new List<object> { Node(tree.Root) };
        if (tree.AdrRoot is not null)
        {
            roots.Add(Node(tree.AdrRoot));
        }

        var computed = viewAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var projectSkill = new { exists = ProjectSkill.Read(scope.Project.RepositoryFolder, scope.DataFolder) is not null };
        return new { roots, system = KnowledgeSystemPages.TreeEntries(), workspace = KnowledgeHomePages.Group(scope), proposals, viewAt = computed, storage, projectSkill };
    }

    public static object Entry(ProjectScope scope, string? path)
    {
        if (KnowledgeSystemPages.IsSystemPath(path))
        {
            return KnowledgeSystemPages.Entry(scope, path!);
        }

        if (KnowledgeHomePages.IsHomePath(path))
        {
            return KnowledgeHomePages.Entry(scope, path);
        }

        var wanted = (path ?? string.Empty).Replace('\\', '/').Trim().Trim('/');
        // Only entries the scanner found are served, so a traversal or any other file is never read.
        var tree = wanted.Length == 0 || wanted.Split('/').Contains("..") ? null : KnowledgeScanner.Scan(scope.Project.RepositoryFolder);
        var entry = tree?.Find(wanted);
        if (tree is null || entry is null)
        {
            throw new NotFoundException($"There is no knowledge entry '{wanted}'.");
        }

        // Links between entries, both ways: only links to entries that exist are listed.
        var byPath = tree.Entries.GroupBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        object Link(string p) => new { path = byPath[p].Path, title = byPath[p].Title, kind = byPath[p].Kind };
        var linksTo = KnowledgeLinks.Targets(entry).Where(p => byPath.ContainsKey(p) && !string.Equals(p, entry.Path, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(Link).ToList();
        var linkedFrom = new KnowledgeLinks(tree.Entries).LinkedFrom(entry.Path).Where(byPath.ContainsKey).Select(Link).ToList();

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
            version = VersionOfEntry(scope, entry.Path),
            linksTo,
            linkedFrom,
        };
    }

    private static string? VersionOfEntry(ProjectScope scope, string path)
    {
        try { return KnowledgeWriter.VersionOf(Path.Combine(scope.Project.RepositoryFolder, path)); }
        catch (IOException) { return null; }
    }

    private static object Node(KbNode n) => n.IsFolder
        ? new
        {
            name = n.Name,
            path = n.Path,
            type = "folder",
            kind = n.Entry?.Kind,
            title = n.Entry?.Title,
            summary = n.Entry?.Summary,
            updated = n.Entry?.Updated?.ToString("yyyy-MM-dd"),
            tags = n.Entry?.Tags ?? [],
            children = n.Children.Select(Node).ToList(),
        }
        : new
        {
            name = n.Name,
            path = n.Path,
            type = "entry",
            kind = n.Entry?.Kind,
            title = n.Entry?.Title,
            summary = n.Entry?.Summary,
            tags = n.Entry?.Tags ?? [],
            updated = n.Entry?.Updated?.ToString("yyyy-MM-dd"),
            reviewed = n.Entry?.Reviewed?.ToString("yyyy-MM-dd"),
            children = n.Children.Select(Node).ToList(),
        };
}
