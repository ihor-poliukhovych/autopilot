using System.Globalization;
using System.Text;
using Autopilot.Core.Config;

namespace Autopilot.Core.Scheduling;

/// <summary>What the agent of a scheduled run is given: its tools, commands, folders and MCP servers.</summary>
public sealed partial class ScheduledPromptRunner
{
    private AgentRunRequest Request(PromptSchedule schedule, string folder, string preface, List<string> notes, long runId)
    {
        var hasCli = !string.IsNullOrWhiteSpace(buildFolder) && !string.IsNullOrWhiteSpace(projectKey) && !string.IsNullOrWhiteSpace(workspaceRoot);
        var commands = BaseCommands.Concat(allowedCommands ?? []).Concat(schedule.AllowedCommands).Concat(hasCli ? CliCommandsFor(projectKey!) : []).Distinct(StringComparer.Ordinal).ToList();
        // ADR 0280: a picked server that the mcp setting also lists is taken as that setting takes it (the project's own file wins, and
        // a broken one gives no server); any other picked server comes from the repository's file, as before.
        var listed = (projectMcp ?? []).Select(m => m.Server).ToHashSet(StringComparer.Ordinal);
        var picked = Mcp.ProjectMcpFiles.Find(repositoryFolder, dataFolder, [.. schedule.McpServers.Where(listed.Contains)]);
        var others = Mcp.ProjectMcpFiles.Find(repositoryFolder, null, [.. schedule.McpServers.Where(s => !listed.Contains(s))]);
        var servers = new Dictionary<string, McpServerSpec>(others.Servers, StringComparer.Ordinal);
        foreach (var (name, spec) in picked.Servers)
        {
            servers[name] = spec;
        }

        var tools = Tools.Concat(servers.Keys.Select(name => $"mcp__{name}")).ToList();

        // Web tools only when the schedule asks for them (ADR 0224); WebFetch also carries its host list into the policy.
        if (schedule.WebFetch)
        {
            tools.Add("WebFetch");
        }

        if (schedule.WebSearch)
        {
            tools.Add("WebSearch");
        }

        // The project's mcp setting (ADR 0174) adds only the tools it lists for "schedule", by name. A server picked on the schedule
        // keeps the whole server, as before.
        // ADR 0282: a listed server is told the step, the run and the project; a scheduled run has no task.
        var project = Mcp.ProjectMcpAccess.Resolve(projectMcp, "schedule", repositoryFolder, dataFolder: dataFolder)
            .WithContext(new Mcp.McpRunContext(null, null, "schedule", runId.ToString(CultureInfo.InvariantCulture), projectKey));
        if (project.Servers.Count > 0)
        {
            foreach (var (name, spec) in project.Servers)
            {
                servers[name] = spec;
            }

            tools.AddRange(project.Tools.Where(t => !tools.Contains(t, StringComparer.Ordinal)));
        }

        var problems = (picked.Problems ?? new Dictionary<string, string>()).Concat(others.Problems ?? new Dictionary<string, string>())
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);
        foreach (var name in problems.Keys.Concat(project.Problems?.Keys ?? []).Distinct(StringComparer.Ordinal))
        {
            notes.Add($"MCP server \"{name}\" is left out: {(problems.TryGetValue(name, out var why) ? why : project.Problems![name])}");
        }

        // What the run was given goes to its own folder, next to its log.
        project.Write(Path.Combine(folder, "agent"), "schedule");
        var role = new RoleConfig { MaxToolCalls = MaxToolCalls, AllowedTools = tools, AllowedCommands = commands };

        // The path guard takes a read-only folder only as a full path, so the run is told those paths here.
        if (hasCli && readOnlyFolders is { Count: > 0 })
        {
            var header = "Read-only folders you may Read, Grep and Glob (use these full paths; you cannot write there):\n"
                + string.Join("\n", readOnlyFolders.Select(f => $"- {f}")) + "\n";
            // `pool run` leaves a copy of its report in the out folder; the workspace folder itself stays unreadable.
            foreach (var outDir in readOnlyFolders.Where(f => string.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(f)), "out", StringComparison.Ordinal)))
            {
                header += $"The last pool run report (a copy of POOL-REPORT.md): {Path.Combine(outDir, Pool.PoolRunner.ReportFileName)}\n";
            }

            preface = header
                + "\nA search of these folders needs a filter that cannot match a run's mcp.json: give Grep a glob, and Glob a pattern, "
                + "whose last part is a plain file name, \"*.ext\" or \"*.{ext,ext}\" (never json), after folders that are plain names, \"*\" or \"**\", "
                + "such as \"*.log\", \"**/*.md\" or \"**/*.{md,jsonl}\". Any other shape, such as \"run-*.log\", is refused."
                + "\n\n---\n\n" + preface;
        }

        // The run folder is in the workspace, outside the repository, so the agent cannot change its own policy.
        // The path guard allows the repository folder ("**" is all of it) and the schedule's extra write folders; the picked
        // MCP servers are written to the run's mcp.json and their tools are allowed; any other mcp__ tool is denied.
        return new AgentRunRequest(
            AgentRole.Implementer,
            repositoryFolder,
            string.Empty,
            preface + schedule.Prompt,
            role,
            ["**"],
            null,
            Path.Combine(folder, "agent"),
            McpServers: servers.Count == 0 ? null : servers,
            Model: schedule.Model,
            ExtraFolders: schedule.ExtraWriteFolders.Count == 0 ? null : schedule.ExtraWriteFolders,
            ReadOnlyFolders: hasCli && readOnlyFolders is { Count: > 0 } ? readOnlyFolders : null,
            Environment: hasCli ? new AgentEnvironment(buildFolder, Path.Combine(buildFolder!, OperatingSystem.IsWindows() ? "autopilot.exe" : "autopilot"), workspaceRoot) : null,
            CommandLimits: hasCli ? Policy.CommandLimits.For(projectKey!, MaxTaskAdds) : null,
            AllowedUrlHosts: allowedUrlHosts,
            WebFetchHosts: schedule.WebFetch ? schedule.WebHosts : null,
            KnowledgeFolder: knowledgeFolder,
            RunConfigFolders: readOnlyFolders,
            PassEnvironment: PassedNames(schedule, apiKeyVariable));
    }

    /// <summary>
    /// The names this run's agent gets on top of the project's: none for an event trigger (it may not have the setting) and
    /// never the project's <c>apiKeyVariable</c> (ADR 0334). Null when nothing is left.
    /// </summary>
    internal static IReadOnlyList<string>? PassedNames(PromptSchedule schedule, string? apiKeyVariable)
    {
        if (schedule.EventKind is not null)
        {
            return null;
        }

        var names = schedule.PassEnvironment
            .Where(n => !string.Equals(n, apiKeyVariable?.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();
        return names.Count == 0 ? null : names;
    }

    /// <summary>
    /// The stdio servers named in <paramref name="names"/>, read from the repository's <c>.mcp.json</c> (the file the workspace
    /// offers on the Automations page). A name the file does not have, or a server that is not a command, is left out.
    /// </summary>
    public static IReadOnlyDictionary<string, McpServerSpec> McpServersOf(string repositoryFolder, IReadOnlyList<string> names)
        => Mcp.ProjectMcpFiles.Read(Path.Combine(repositoryFolder, Mcp.ProjectMcpFiles.FileName), names);
}
