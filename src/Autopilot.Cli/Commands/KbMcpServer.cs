using System.ComponentModel;
using System.Text.Json.Nodes;
using Autopilot.Core;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Tools;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Autopilot.Cli.Commands;

/// <summary>
/// The read-only knowledge base MCP server of the Ask box (task 728): exactly two tools, kb_search and kb_read, over
/// <see cref="KbToolConnector"/>. kb_list and kb_propose are not offered, so the run cannot write a proposal. The search index
/// is a file in the system temp folder that is deleted when the server ends; nothing is written in the repository or the workspace.
/// </summary>
public sealed class KbMcpServer(KbToolConnector connector)
{
    public const string Instructions = "Read-only search and read of the project's knowledge base entries and decision records. Nothing here changes anything.";

    private readonly ToolRegistry _registry = Registry(connector);

    private static ToolRegistry Registry(KbToolConnector connector)
    {
        var registry = new ToolRegistry();
        registry.AddConnector(connector);
        return registry;
    }

    [Description("Search the knowledge base for entries and decision records. Returns paths with a snippet. Do this first.")]
    public Task<string> KbSearchAsync(
        [Description("Words to search for.")] string query,
        [Description("Only entries of this kind (for example adr, rule, feature).")] string? kind = null,
        [Description("Only entries with this tag.")] string? tag = null,
        [Description("Most hits, 1 to 50. Default 10.")] int? limit = null,
        CancellationToken ct = default) =>
        InvokeAsync("kb_search", new JsonObject { ["query"] = query, ["kind"] = kind, ["tag"] = tag, ["limit"] = limit }, ct);

    [Description("Read one knowledge base entry or decision record by its path. Long entries are cut; pass heading to read one section.")]
    public Task<string> KbReadAsync(
        [Description("The entry path exactly as kb_search gave it.")] string path,
        [Description("Read only the section under this heading.")] string? heading = null,
        CancellationToken ct = default) =>
        InvokeAsync("kb_read", new JsonObject { ["path"] = path, ["heading"] = heading }, ct);

    private async Task<string> InvokeAsync(string tool, JsonObject input, CancellationToken ct)
    {
        var result = await _registry.InvokeAsync(tool, input, ct: ct).ConfigureAwait(false);
        return (result.Output ?? new JsonObject { ["error"] = result.Message ?? "No answer." }).ToJsonString();
    }

    public static McpServerOptions CreateOptions(KbToolConnector connector)
    {
        var tools = new KbMcpServer(connector);
        return new McpServerOptions
        {
            ServerInfo = new Implementation { Name = "autopilot-kb", Version = "1.0.0" },
            ServerInstructions = Instructions,
            ToolCollection = new McpServerPrimitiveCollection<McpServerTool>
            {
                Tool("kb_search", "Search the knowledge base", (Func<string, string?, string?, int?, CancellationToken, Task<string>>)tools.KbSearchAsync),
                Tool("kb_read", "Read a knowledge base entry", (Func<string, string?, CancellationToken, Task<string>>)tools.KbReadAsync),
            },
        };
    }

    public static async Task RunStdioAsync(KbToolConnector connector, CancellationToken ct)
    {
        var options = CreateOptions(connector);
        await using var transport = new StdioServerTransport(options);
        await using var server = McpServer.Create(transport, options);
        await server.RunAsync(ct).ConfigureAwait(false);
    }

    private static McpServerTool Tool(string name, string title, Delegate method) =>
        McpServerTool.Create(method, new McpServerToolCreateOptions { Name = name, Title = title, ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false });
}
