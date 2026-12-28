using System.Text.Json;
using Autopilot.Core.Config;

namespace Autopilot.Core.Mcp;

/// <summary>What one run, or one step as the sum of its runs, did with one project MCP server (ADR 0283). Names and counts only.</summary>
public sealed record McpServerUse(string Server, int Allowed, int Denied, IReadOnlyList<string> Tools)
{
    /// <summary>The sum of two uses of the same server.</summary>
    public McpServerUse Plus(McpServerUse other) =>
        new(Server, Allowed + other.Allowed, Denied + other.Denied, [.. Tools.Concat(other.Tools).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);
}

/// <summary>Reads the calls of the project's MCP servers from the <c>hook-log.jsonl</c> of a run folder.</summary>
public static class McpUsage
{
    /// <summary>
    /// Per server of the <c>mcp</c> setting, the allowed calls, the denied calls and the distinct tool names of the
    /// <c>mcp__&lt;server&gt;__&lt;tool&gt;</c> calls in the run folder's hook log. Built-in servers, other tools and servers not in the setting
    /// are not counted; a missing or unreadable log gives nothing. A server with no call is not listed. Only the tool name is read, never arguments.
    /// </summary>
    public static IReadOnlyList<McpServerUse> Read(string runFolder, IReadOnlyList<McpServerAccess>? mcp)
    {
        var servers = (mcp ?? []).Select(e => e?.Server).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToHashSet(StringComparer.Ordinal);
        var file = Path.Combine(runFolder, "hook-log.jsonl");
        if (servers.Count == 0 || !File.Exists(file))
        {
            return [];
        }

        var found = new Dictionary<string, (int Allowed, int Denied, SortedSet<string> Tools)>(StringComparer.Ordinal);
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    using var entry = JsonDocument.Parse(line);
                    var root = entry.RootElement;
                    if (!root.TryGetProperty("tool", out var tool) || tool.ValueKind != JsonValueKind.String || tool.GetString() is not { } name
                        || !name.StartsWith("mcp__", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var rest = name["mcp__".Length..];
                    var split = rest.IndexOf("__", StringComparison.Ordinal);
                    if (split <= 0 || split + 2 >= rest.Length || !servers.Contains(rest[..split]))
                    {
                        continue;
                    }

                    var decision = root.TryGetProperty("decision", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                    if (decision is not ("allow" or "deny"))
                    {
                        continue;
                    }

                    var server = rest[..split];
                    var (allowed, denied, tools) = found.TryGetValue(server, out var c) ? c : (0, 0, new SortedSet<string>(StringComparer.Ordinal));
                    tools.Add(rest[(split + 2)..]);
                    found[server] = decision == "allow" ? (allowed + 1, denied, tools) : (allowed, denied + 1, tools);
                }
                catch (JsonException)
                {
                    // A line cut off while the run still writes or was killed.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        // A server that was only denied shows no icon: it did not really call anything.
        return [.. found.Where(f => f.Value.Item1 > 0).OrderBy(f => f.Key, StringComparer.Ordinal)
            .Select(f => new McpServerUse(f.Key, f.Value.Item1, f.Value.Item2, [.. f.Value.Item3]))];
    }
}
