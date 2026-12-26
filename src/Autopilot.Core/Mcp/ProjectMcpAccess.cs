using System.Text.Json;
using Autopilot.Core.Config;

namespace Autopilot.Core.Mcp;

/// <summary>
/// What one agent run may call of the project's own MCP servers (ADR 0174): the servers of the <c>mcp</c> setting that the project's
/// <c>.mcp.json</c> has, and for the run's step the exact tools listed, as <c>mcp__&lt;server&gt;__&lt;tool&gt;</c>. A server the file does
/// not have is only reported in <see cref="Missing"/>; the run goes on without it. A step with no listed tool gets no server.
/// </summary>
public sealed record ProjectMcpAccess(IReadOnlyDictionary<string, McpServerSpec> Servers, IReadOnlyList<string> Tools, IReadOnlyList<string> Missing,
    IReadOnlyDictionary<string, McpServerSource>? Sources = null, IReadOnlyDictionary<string, string>? Problems = null)
{
    /// <summary>The file in a run's folder that records what the run was given.</summary>
    public const string FileName = "mcp-access.json";

    public static ProjectMcpAccess None { get; } = new(new Dictionary<string, McpServerSpec>(), [], []);

    /// <summary>True when the run gets nothing and nothing is missing (the file is then not written).</summary>
    public bool IsEmpty => Servers.Count == 0 && Tools.Count == 0 && Missing.Count == 0;

    /// <summary>The step name of the <c>mcp</c> setting for a role, or null for a role that never gets a project server.</summary>
    public static string? StepOf(AgentRole role) => role switch
    {
        AgentRole.Triage => "triage",
        AgentRole.Investigate => "investigate",
        AgentRole.Implementer or AgentRole.RedTest => "build",
        AgentRole.Reviewer => "review",
        _ => null,
    };

    /// <summary>Server name to the tool names listed for <paramref name="step"/>; a server with none for it is left out.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> ToolsOf(IReadOnlyList<McpServerAccess>? mcp, string step)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (var entry in mcp ?? [])
        {
            if (entry?.Tools is { } tools && tools.TryGetValue(step, out var names) && names is { Count: > 0 } && !string.IsNullOrWhiteSpace(entry.Server))
            {
                result[entry.Server] = [.. names.Distinct(StringComparer.Ordinal)];
            }
        }

        return result;
    }

    /// <summary>
    /// The access for <paramref name="step"/>. For <c>investigate</c> the entries of <c>mcp</c> win: only when none lists a tool for
    /// the step does <paramref name="investigateMcp"/> (the older <c>investigate.mcp</c>) apply.
    /// </summary>
    public static ProjectMcpAccess Resolve(IReadOnlyList<McpServerAccess>? mcp, string step, string repositoryFolder,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? investigateMcp = null, string? dataFolder = null)
    {
        var wanted = ToolsOf(mcp, step);
        if (wanted.Count == 0 && step == "investigate" && investigateMcp is { Count: > 0 })
        {
            wanted = investigateMcp;
        }

        return Resolve(wanted, repositoryFolder, dataFolder);
    }

    /// <summary>
    /// The access for the servers and tools in <paramref name="wanted"/>, read against the project's own <c>.mcp.json</c> in
    /// <paramref name="dataFolder"/> first (ADR 0280), then the repository's.
    /// </summary>
    public static ProjectMcpAccess Resolve(IReadOnlyDictionary<string, IReadOnlyList<string>> wanted, string repositoryFolder, string? dataFolder = null)
    {
        if (wanted.Count == 0)
        {
            return None;
        }

        var lookup = ProjectMcpFiles.Find(repositoryFolder, dataFolder, [.. wanted.Keys]);
        var found = lookup.Servers;
        var tools = new List<string>();
        var missing = new List<string>();
        foreach (var (server, names) in wanted)
        {
            if (!found.ContainsKey(server))
            {
                missing.Add(server);
                continue;
            }

            tools.AddRange(names.Select(t => $"mcp__{server}__{t}"));
        }

        return new ProjectMcpAccess(found, tools, missing, lookup.Sources, lookup.Problems);
    }

    /// <summary>This access with the run's variables on every server (ADR 0282). Built-in servers are never part of it.</summary>
    public ProjectMcpAccess WithContext(McpRunContext context)
    {
        if (Servers.Count == 0)
        {
            return this;
        }

        return this with { Servers = context.ApplyTo(Servers) };
    }

    /// <summary>The line for a run's log about a listed server the run does not get.</summary>
    public string WhyMissing(string server) =>
        Problems is not null && Problems.TryGetValue(server, out var reason)
            ? $"the MCP server \"{server}\" is left out ({reason})"
            : $"the MCP server \"{server}\" is listed in the settings but not in .mcp.json";

    /// <summary>The role with the allowed tools of this access added (exact names only).</summary>
    public RoleConfig AddTo(RoleConfig role) =>
        Tools.Count == 0 ? role : role with { AllowedTools = [.. role.AllowedTools.Concat(Tools).Distinct(StringComparer.Ordinal)] };

    /// <summary>The servers of this access added to <paramref name="existing"/> (the built-in servers keep their names).</summary>
    public IReadOnlyDictionary<string, McpServerSpec>? MergeInto(IReadOnlyDictionary<string, McpServerSpec>? existing)
    {
        if (Servers.Count == 0)
        {
            return existing;
        }

        var all = new Dictionary<string, McpServerSpec>(Servers, StringComparer.Ordinal);
        foreach (var (name, spec) in existing ?? new Dictionary<string, McpServerSpec>())
        {
            all[name] = spec;
        }

        return all;
    }

    /// <summary>Writes what the run was given to <c>mcp-access.json</c> in <paramref name="directory"/>. Nothing is written for an empty access.</summary>
    public void Write(string directory, string step)
    {
        if (IsEmpty)
        {
            return;
        }

        // With a project file (ADR 0280) each server also names the file it came from, by kind: never a path, never a value.
        var withSources = Sources is { Count: > 0 };
        var servers = Servers.Keys.Order(StringComparer.Ordinal).Select(s =>
        {
            var entry = new Dictionary<string, object?>
            {
                ["server"] = s,
                ["tools"] = Tools.Where(t => t.StartsWith($"mcp__{s}__", StringComparison.Ordinal)).Select(t => t[$"mcp__{s}__".Length..]).ToList(),
                // Names only, never values (ADR 0245).
                ["env"] = McpEnvironment.NamesOf(Servers[s]),
            };
            if (withSources && Sources!.TryGetValue(s, out var source))
            {
                entry["source"] = source.Kind;
                entry["overridesRepository"] = source.OverridesRepository;
            }

            return entry;
        }).ToList();
        var record = new Dictionary<string, object> { ["step"] = step, ["servers"] = servers, ["missing"] = Missing };
        if (Problems is { Count: > 0 })
        {
            record["problems"] = Problems;
        }

        var json = JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true });
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, FileName), json);
    }

    /// <summary>
    /// A line for the task page from the file of a run folder, for example <c>MCP logs: get_error_groups</c>; null when the run was given
    /// nothing or the file is missing or unreadable.
    /// </summary>
    public static string? Summary(string directory)
    {
        var file = Path.Combine(directory, FileName);
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var parts = new List<string>();
            if (doc.RootElement.TryGetProperty("servers", out var servers) && servers.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in servers.EnumerateArray())
                {
                    var tools = s.TryGetProperty("tools", out var t) && t.ValueKind == JsonValueKind.Array
                        ? string.Join(", ", t.EnumerateArray().Select(x => x.GetString()))
                        : string.Empty;
                    var envNames = s.TryGetProperty("env", out var en) && en.ValueKind == JsonValueKind.Array
                        ? string.Join(", ", en.EnumerateArray().Select(x => x.GetString()))
                        : string.Empty;
                    var local = s.TryGetProperty("source", out var src) && src.ValueKind == JsonValueKind.String && src.GetString() == ProjectMcpFiles.ProjectKind;
                    parts.Add($"{s.GetProperty("server").GetString()}: {tools}" + (envNames.Length > 0 ? $" (env: {envNames})" : string.Empty)
                        + (local ? " (project .mcp.json)" : string.Empty));
                }
            }

            var problems = doc.RootElement.TryGetProperty("problems", out var p) && p.ValueKind == JsonValueKind.Object
                ? p.EnumerateObject().ToDictionary(x => x.Name, x => x.Value.GetString(), StringComparer.Ordinal)
                : [];
            if (doc.RootElement.TryGetProperty("missing", out var missing) && missing.ValueKind == JsonValueKind.Array)
            {
                var absent = missing.EnumerateArray().Select(x => x.GetString()!).Where(n => !problems.ContainsKey(n)).ToList();
                if (absent.Count > 0)
                {
                    parts.Add("not in .mcp.json: " + string.Join(", ", absent));
                }
            }

            parts.AddRange(problems.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"left out {x.Key}: {x.Value}"));

            return parts.Count == 0 ? null : "MCP " + string.Join("; ", parts);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }
}
