using System.Reflection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Autopilot.AzureDevOps.Mcp;

/// <summary>
/// The read-only Azure DevOps MCP server of <c>autopilot ado mcp</c> (official ModelContextProtocol C# SDK,
/// low-level API without a host, so nothing but the protocol is written to stdout). It registers only read
/// tools; write tools come in a follow-up that records every write in the shared write-tool audit.
/// </summary>
public static class AzureDevOpsMcpServer
{
    public const string ServerName = "autopilot-ado";

    public const string WorkItemShow = "work_item_show";
    public const string WorkItemQuery = "work_item_query";
    public const string PullRequestList = "pull_request_list";
    public const string PullRequestShow = "pull_request_show";
    public const string PullRequestThreads = "pull_request_threads";
    public const string BranchList = "branch_list";
    public const string BranchCompare = "branch_compare";
    public const string RepositoryInfo = "repository_info";
    public const string ProjectInfo = "project_info";

    public const string Instructions =
        "Read-only access to the project's Azure DevOps work items, pull requests, branches, repository and project. "
        + "Nothing here can change Azure DevOps.";

    /// <summary>Every tool the server lists. All of them only read.</summary>
    public static IReadOnlyList<string> ToolNames { get; } =
        [WorkItemShow, WorkItemQuery, PullRequestList, PullRequestShow, PullRequestThreads, BranchList, BranchCompare, RepositoryInfo, ProjectInfo];

    /// <summary>Server options with the read tools over <paramref name="client"/> and the configured repository.</summary>
    public static McpServerOptions CreateOptions(IAzureDevOpsClient client, string? repository)
    {
        ArgumentNullException.ThrowIfNull(client);
        var tools = new AzureDevOpsMcpTools(client, repository);
        var collection = new McpServerPrimitiveCollection<McpServerTool>
        {
            Tool(WorkItemShow, "Show work item", (Func<int, CancellationToken, Task<string>>)tools.WorkItemShowAsync),
            Tool(WorkItemQuery, "Query work items", (Func<string, int?, CancellationToken, Task<string>>)tools.WorkItemQueryAsync),
            Tool(PullRequestList, "List pull requests", (Func<string?, int?, CancellationToken, Task<string>>)tools.PullRequestListAsync),
            Tool(PullRequestShow, "Show pull request", (Func<int, CancellationToken, Task<string>>)tools.PullRequestShowAsync),
            Tool(PullRequestThreads, "Pull request threads", (Func<int, CancellationToken, Task<string>>)tools.PullRequestThreadsAsync),
            Tool(BranchList, "List branches", (Func<string?, CancellationToken, Task<string>>)tools.BranchListAsync),
            Tool(BranchCompare, "Compare branches", (Func<string, string, CancellationToken, Task<string>>)tools.BranchCompareAsync),
            Tool(RepositoryInfo, "Repository info", (Func<CancellationToken, Task<string>>)tools.RepositoryInfoAsync),
            Tool(ProjectInfo, "Project info", (Func<CancellationToken, Task<string>>)tools.ProjectInfoAsync),
        };

        return new McpServerOptions
        {
            ServerInfo = new Implementation
            {
                Name = ServerName,
                Version = typeof(AzureDevOpsMcpServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0",
            },
            ServerInstructions = Instructions,
            ToolCollection = collection,
        };
    }

    /// <summary>Serves the tools over this process's stdin and stdout until the client disconnects.</summary>
    public static async Task RunStdioAsync(IAzureDevOpsClient client, string? repository, CancellationToken ct)
    {
        var options = CreateOptions(client, repository);
        await using var transport = new StdioServerTransport(options);
        await RunAsync(transport, options, ct).ConfigureAwait(false);
    }

    /// <summary>Serves the tools over the given streams (used by in-process tests).</summary>
    public static async Task RunStreamsAsync(IAzureDevOpsClient client, string? repository, Stream input, Stream output, CancellationToken ct)
    {
        var options = CreateOptions(client, repository);
        await using var transport = new StreamServerTransport(input, output, options.ServerInfo?.Name);
        await RunAsync(transport, options, ct).ConfigureAwait(false);
    }

    private static async Task RunAsync(ITransport transport, McpServerOptions options, CancellationToken ct)
    {
        await using var server = McpServer.Create(transport, options);
        await server.RunAsync(ct).ConfigureAwait(false);
    }

    private static McpServerTool Tool(string name, string title, Delegate method) =>
        McpServerTool.Create(method, new McpServerToolCreateOptions
        {
            Name = name,
            Title = title,
            ReadOnly = true,
            Destructive = false,
            Idempotent = true,
            OpenWorld = true,
        });
}
