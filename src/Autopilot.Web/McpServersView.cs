using Autopilot.Core.Config;

namespace Autopilot.Web;

/// <summary>What the "MCP servers" section of Settings shows: the servers of the project's .mcp.json, the steps an entry may name, and the listed servers the file lacks.</summary>
public sealed record McpServersView(IReadOnlyList<string> Servers, IReadOnlyList<string> Missing, IReadOnlyList<string> Steps)
{
    public static McpServersView Build(ProjectScope scope)
    {
        var found = ScheduleOperations.McpServerNames(scope);
        IReadOnlyList<McpServerAccess> listed;
        try
        {
            listed = ConfigLoader.Load(scope.Project.RepositoryFolder, scope.DataFolder).Mcp ?? [];
        }
        catch (ConfigException)
        {
            listed = [];
        }

        return new McpServersView(found, [.. listed.Select(l => l.Server).Where(s => !found.Contains(s, StringComparer.Ordinal))], McpServerAccess.Steps);
    }
}
