using Autopilot.Core.Config;

namespace Autopilot.Core.Investigate;

/// <summary>
/// What an investigation may call outside the repository (ADR 0133): the MCP servers and tools the project listed in
/// <c>investigate.mcp</c>, nothing else. The server's own command comes from the project's <c>.mcp.json</c>.
/// </summary>
public sealed record InvestigateAccess(IReadOnlyDictionary<string, McpServerSpec> Servers, IReadOnlyList<string> Tools, IReadOnlyList<string> Missing)
{
    /// <summary>
    /// The access of an investigation. The <c>investigate</c> entries of the project's <c>mcp</c> setting win; only when it lists none
    /// does <c>investigate.mcp</c> apply (ADR 0174).
    /// </summary>
    public static InvestigateAccess Resolve(InvestigateConfig config, string repositoryFolder, IReadOnlyList<McpServerAccess>? mcp = null, string? dataFolder = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var access = Mcp.ProjectMcpAccess.Resolve(mcp, "investigate", repositoryFolder, config.Mcp, dataFolder);
        return new InvestigateAccess(access.Servers, access.Tools, access.Missing);
    }

    /// <summary>
    /// The role the investigation runs with: no write tool whatever the project's role settings say, the project's own read tools
    /// kept, the allowed MCP tools added, and the project's time and call limits applied.
    /// </summary>
    public RoleConfig Role(RoleConfig configured, InvestigateConfig limits)
    {
        var tools = configured.AllowedTools
            .Where(t => t is not ("Edit" or "Write" or "MultiEdit" or "NotebookEdit") && !t.StartsWith("mcp__", StringComparison.Ordinal))
            .Concat(Tools)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return configured with { AllowedTools = tools, TimeoutMinutes = limits.TimeoutMinutes, MaxToolCalls = limits.MaxToolCalls };
    }

    /// <summary>The prompt section that tells the agent which tools exist and which it lacks.</summary>
    public string PromptSection()
    {
        if (Tools.Count == 0 && Missing.Count == 0)
        {
            return "## Tools\n\nNo MCP tool is available for this investigation: use the code and the git history only, and say in `unavailable` what you could not check.\n";
        }

        var lines = new List<string> { "## Tools", string.Empty, "You may call these read-only tools, and no other MCP tool:" };
        lines.AddRange(Tools.Select(t => $"- `{t}`"));
        if (Missing.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add($"These servers are named in the settings but could not be started, so their tools are missing: {string.Join(", ", Missing)}. Say so in `unavailable`.");
        }

        return string.Join('\n', lines) + "\n";
    }
}
