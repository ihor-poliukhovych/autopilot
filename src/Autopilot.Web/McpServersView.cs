using Autopilot.Core.Config;
using Autopilot.Core.Mcp;

namespace Autopilot.Web;

/// <summary>One server of the view and the file it comes from: <c>source</c> is "project" (the project's own .mcp.json) or "repository"; <c>overrides</c> is true when the project's file wins over the repository's.</summary>
public sealed record McpServerOrigin(string Server, string Source, string File, bool Overrides);

/// <summary>
/// What the "MCP servers" section of Settings shows: the servers of the project's own .mcp.json and of the repository's (ADR 0280, the
/// project's file wins), the steps an entry may name, and the listed servers neither file has. Names and files only, never a value.
/// </summary>
public sealed record McpServersView(IReadOnlyList<string> Servers, IReadOnlyList<string> Missing, IReadOnlyList<string> Steps, IReadOnlyList<McpServerOrigin> Origins, string? LocalFile, IReadOnlyList<string> Problems)
{
    public static McpServersView Build(ProjectScope scope)
    {
        var names = ProjectMcpFiles.NamesOf(scope.Project.RepositoryFolder, scope.DataFolder);
        var found = names.Local.Concat(names.Repository).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        IReadOnlyList<McpServerAccess> listed;
        try
        {
            listed = ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder).Mcp ?? [];
        }
        catch (ConfigException)
        {
            listed = [];
        }

        var repositoryFile = Path.Combine(scope.Project.RepositoryFolder, ProjectMcpFiles.FileName);
        var origins = found.Select(name => names.Local.Contains(name, StringComparer.Ordinal)
            ? new McpServerOrigin(name, ProjectMcpFiles.ProjectKind, names.LocalFile!, names.Repository.Contains(name, StringComparer.Ordinal))
            : new McpServerOrigin(name, ProjectMcpFiles.RepositoryKind, repositoryFile, false)).ToList();
        var problems = ProjectMcpFiles.Find(scope.Project.RepositoryFolder, scope.DataFolder, [.. found.Concat(listed.Select(l => l.Server)).Distinct(StringComparer.Ordinal)]).Problems;
        var reasons = (problems ?? new Dictionary<string, string>()).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"\"{p.Key}\" is left out: {p.Value}").ToList();
        return new McpServersView(found, [.. listed.Select(l => l.Server).Where(s => !found.Contains(s, StringComparer.Ordinal))], McpServerAccess.Steps, origins, names.LocalFile, reasons);
    }
}
