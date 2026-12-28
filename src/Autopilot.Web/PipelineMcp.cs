using System.Globalization;
using Autopilot.Core.Config;
using Autopilot.Core.Mcp;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Runs;

namespace Autopilot.Web;

/// <summary>Puts the icons of the project MCP servers a step called on the stepper (ADR 0283), read from the hook log of each run folder.</summary>
public static class PipelineMcp
{
    /// <summary>The address of the icon route for a server of a project.</summary>
    public static string IconUrl(string projectKey, string server) =>
        $"/api/projects/{Uri.EscapeDataString(projectKey)}/mcp-icons/{Uri.EscapeDataString(server)}";

    /// <summary>
    /// Adds the badges to the sub-steps whose run called a server of the <c>mcp</c> setting, and to the step the sum of its sub-steps and
    /// (for Triage, which has none) of its runs. A step that was only given a server has no call, so no badge. Nothing changes when there
    /// is no <c>mcp</c> setting, no run folder or no hook log.
    /// </summary>
    public static IReadOnlyList<PipelineStage> Apply(IReadOnlyList<PipelineStage> stages, IReadOnlyList<AgentRunRecord> runs, string? runFolder,
        string taskId, IReadOnlyList<McpServerAccess>? mcp, string projectKey)
    {
        if (runFolder is null || mcp is not { Count: > 0 } || !Directory.Exists(runFolder))
        {
            return stages;
        }

        var dirs = StepLogs.Map(runFolder, taskId, runs, requireLog: false);
        var useOf = new Dictionary<long, IReadOnlyList<McpServerUse>>();
        foreach (var run in runs)
        {
            if (dirs.TryGetValue(run.Id, out var dir) && McpUsage.Read(Path.Combine(runFolder, Path.GetFileName(dir)), mcp) is { Count: > 0 } use)
            {
                useOf[run.Id] = use;
            }
        }

        if (useOf.Count == 0)
        {
            return stages;
        }

        return [.. stages.Select(stage =>
        {
            var chips = stage.SubSteps.Select(c => c.RunId is { } id && useOf.TryGetValue(id, out var use) ? c with { Mcp = Badges(use, mcp, projectKey) } : c).ToList();
            var total = chips.Where(c => c.RunId is { } id && useOf.ContainsKey(id)).Select(c => useOf[c.RunId!.Value]).ToList();
            if (stage.Id == PipelineDisplaySteps.Intake)
            {
                total.AddRange(runs.Where(r => PipelineLiveSteps.StageOfRole(r.Role) == PipelineDisplaySteps.Intake && useOf.ContainsKey(r.Id)).Select(r => useOf[r.Id]));
            }

            var sum = Sum(total);
            return sum.Count == 0 ? stage with { SubSteps = chips } : stage with { SubSteps = chips, Mcp = Badges(sum, mcp, projectKey) };
        })];
    }

    private static IReadOnlyList<McpServerUse> Sum(IEnumerable<IReadOnlyList<McpServerUse>> uses) =>
        [.. uses.SelectMany(u => u).GroupBy(u => u.Server, StringComparer.Ordinal).Select(g => g.Aggregate((a, b) => a.Plus(b)))
            .OrderBy(u => u.Server, StringComparer.Ordinal)];

    private static IReadOnlyList<McpBadge> Badges(IReadOnlyList<McpServerUse> uses, IReadOnlyList<McpServerAccess> mcp, string projectKey) =>
        [.. uses.Select(u => Badge(u, mcp.FirstOrDefault(e => e.Server == u.Server), projectKey))];

    /// <summary>The badge of one server's use: the title (else the server name), "N calls", the denied count and the tool names.</summary>
    public static McpBadge Badge(McpServerUse use, McpServerAccess? entry, string projectKey)
    {
        var title = string.IsNullOrWhiteSpace(entry?.Title) ? use.Server : entry!.Title!.Trim();
        var hasIcon = entry?.Icon is { } icon && ConfigLoader.McpIconProblem(icon) is null;
        var calls = use.Allowed.ToString(CultureInfo.InvariantCulture) + (use.Allowed == 1 ? " call" : " calls");
        var text = $"{title}: {calls}, {use.Denied.ToString(CultureInfo.InvariantCulture)} denied, tools: {string.Join(", ", use.Tools)}";
        return new McpBadge(use.Server, title, title[..1].ToUpperInvariant(), hasIcon ? IconUrl(projectKey, use.Server) : null, use.Allowed, use.Denied, use.Tools, text);
    }
}
