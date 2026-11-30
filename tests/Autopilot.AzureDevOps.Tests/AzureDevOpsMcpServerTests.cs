using System.IO.Pipelines;
using System.Text.Json;
using Autopilot.AzureDevOps.Mcp;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Autopilot.AzureDevOps.Tests;

/// <summary>
/// An MCP client and the Azure DevOps MCP server in the same process, connected by two in-memory pipes,
/// over a <see cref="FakeAzureDevOpsClient"/>.
/// </summary>
public sealed class AzureDevOpsMcpServerTests
{
    private static readonly string[] WriteToolNames =
    [
        "work_item_create", "work_item_update", "work_item_update_state", "work_item_comment",
        "pull_request_create", "pull_request_update", "pull_request_retarget", "pull_request_abandon",
        "branch_create", "branch_delete",
    ];

    private sealed class Session : IAsyncDisposable
    {
        private readonly CancellationTokenSource _stop;
        private readonly Task _server;

        private Session(McpClient client, Task server, CancellationTokenSource stop)
        {
            Client = client;
            _server = server;
            _stop = stop;
        }

        public McpClient Client { get; }

        public static async Task<Session> StartAsync(FakeAzureDevOpsClient fake, string? repository = "repo")
        {
            var toServer = new Pipe();
            var toClient = new Pipe();
            var stop = new CancellationTokenSource();
            var server = AzureDevOpsMcpServer.RunStreamsAsync(
                fake, repository, toServer.Reader.AsStream(), toClient.Writer.AsStream(), stop.Token);
            var transport = new StreamClientTransport(toServer.Writer.AsStream(), toClient.Reader.AsStream());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token);
            return new Session(client, server, stop);
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            await _stop.CancelAsync();
            try
            {
                await _server;
            }
            catch (OperationCanceledException)
            {
                // The server stops when the test is done.
            }

            _stop.Dispose();
        }
    }

    private static FakeAzureDevOpsClient Fake() => new()
    {
        Repository = new AdoRepository("repo-id", "repo", "project-id", "https://dev.azure.com/o/p/_git/repo", null, "refs/heads/main"),
        PullRequest = new AdoPullRequest(42, "https://dev.azure.com/o/p/_git/repo/pullrequest/42", IsDraft: true, Status: "active",
            Title: "Add the thing", Description: "Body", SourceBranch: "refs/heads/autopilot/7", TargetBranch: "refs/heads/main"),
        ProjectResult = new AdoProject("project-id", "Project"),
    };

    private static string Text(CallToolResult result) => Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;

    [Fact]
    public async Task Lists_exactly_the_read_tools_with_typed_schemas()
    {
        await using var session = await Session.StartAsync(Fake());

        var tools = await session.Client.ListToolsAsync();

        Assert.Equal(
            ["branch_compare", "branch_list", "project_info", "pull_request_list", "pull_request_show", "pull_request_threads", "repository_info", "work_item_query", "work_item_show"],
            tools.Select(t => t.Name).Order(StringComparer.Ordinal));
        Assert.All(tools, t =>
        {
            Assert.False(string.IsNullOrWhiteSpace(t.Description));
            Assert.True(t.ProtocolTool.Annotations?.ReadOnlyHint);
            Assert.False(t.ProtocolTool.Annotations?.DestructiveHint);
            Assert.Equal("object", t.JsonSchema.GetProperty("type").GetString());
        });

        JsonElement Schema(string name) => tools.Single(t => t.Name == name).JsonSchema;
        static string[] Required(JsonElement schema) =>
            schema.TryGetProperty("required", out var r) ? r.EnumerateArray().Select(e => e.GetString()!).Order(StringComparer.Ordinal).ToArray() : [];
        static string TypeOf(JsonElement schema, string property)
        {
            var type = schema.GetProperty("properties").GetProperty(property).GetProperty("type");
            return type.ValueKind == JsonValueKind.Array
                ? string.Join("|", type.EnumerateArray().Select(e => e.GetString()).Order(StringComparer.Ordinal))
                : type.GetString()!;
        }

        Assert.Equal(["id"], Required(Schema(AzureDevOpsMcpServer.WorkItemShow)));
        Assert.Equal("integer", TypeOf(Schema(AzureDevOpsMcpServer.WorkItemShow), "id"));
        Assert.Equal(["wiql"], Required(Schema(AzureDevOpsMcpServer.WorkItemQuery)));
        Assert.Equal("string", TypeOf(Schema(AzureDevOpsMcpServer.WorkItemQuery), "wiql"));
        Assert.Contains("integer", TypeOf(Schema(AzureDevOpsMcpServer.WorkItemQuery), "top"));
        Assert.Equal(["id"], Required(Schema(AzureDevOpsMcpServer.PullRequestShow)));
        Assert.Equal(["id"], Required(Schema(AzureDevOpsMcpServer.PullRequestThreads)));
        Assert.Empty(Required(Schema(AzureDevOpsMcpServer.PullRequestList)));
        Assert.Empty(Required(Schema(AzureDevOpsMcpServer.BranchList)));
        Assert.Equal(["baseBranch", "target"], Required(Schema(AzureDevOpsMcpServer.BranchCompare)));
        Assert.Empty(Required(Schema(AzureDevOpsMcpServer.RepositoryInfo)));
        Assert.Empty(Required(Schema(AzureDevOpsMcpServer.ProjectInfo)));
    }

    [Fact]
    public async Task Registers_no_write_tool()
    {
        await using var session = await Session.StartAsync(Fake());

        var names = (await session.Client.ListToolsAsync()).Select(t => t.Name).ToList();

        Assert.Equal(AzureDevOpsMcpServer.ToolNames.Order(StringComparer.Ordinal), names.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(names, n => WriteToolNames.Contains(n));
        Assert.DoesNotContain(names, n => n.Contains("create", StringComparison.Ordinal) || n.Contains("update", StringComparison.Ordinal)
            || n.Contains("delete", StringComparison.Ordinal) || n.Contains("comment", StringComparison.Ordinal)
            || n.Contains("retarget", StringComparison.Ordinal) || n.Contains("abandon", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Read_tool_returns_the_fake_clients_data()
    {
        var fake = Fake();
        await using var session = await Session.StartAsync(fake);

        var result = await session.Client.CallToolAsync(AzureDevOpsMcpServer.PullRequestShow, new Dictionary<string, object?> { ["id"] = 42 });

        Assert.NotEqual(true, result.IsError);
        var pull = JsonDocument.Parse(Text(result)).RootElement.GetProperty("pullRequest");
        Assert.Equal(42, pull.GetProperty("id").GetInt32());
        Assert.Equal("Add the thing", pull.GetProperty("title").GetString());
        Assert.Equal("autopilot/7", pull.GetProperty("sourceBranch").GetString());
        Assert.Equal("main", pull.GetProperty("targetBranch").GetString());
        Assert.True(pull.GetProperty("isDraft").GetBoolean());

        // The configured repository name is resolved to its id before the pull request is read.
        Assert.Contains(fake.Calls, c => c.Method == nameof(IAzureDevOpsClient.GetRepositoryAsync) && Equals(c.Arguments[0], "repo"));
        var get = Assert.Single(fake.Calls, c => c.Method == nameof(IAzureDevOpsClient.GetPullRequestAsync));
        Assert.Equal(["repo-id", 42], get.Arguments);
    }

    [Fact]
    public async Task Project_info_reads_the_project()
    {
        await using var session = await Session.StartAsync(Fake(), repository: null);

        var result = await session.Client.CallToolAsync(AzureDevOpsMcpServer.ProjectInfo);

        Assert.NotEqual(true, result.IsError);
        var project = JsonDocument.Parse(Text(result)).RootElement.GetProperty("project");
        Assert.Equal("project-id", project.GetProperty("id").GetString());
        Assert.Equal("Project", project.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Missing_required_id_is_an_error_result_and_the_server_keeps_running()
    {
        var fake = Fake();
        await using var session = await Session.StartAsync(fake);

        var bad = await session.Client.CallToolAsync(AzureDevOpsMcpServer.PullRequestShow, new Dictionary<string, object?>());
        Assert.True(bad.IsError);
        Assert.DoesNotContain(fake.Calls, c => c.Method == nameof(IAzureDevOpsClient.GetPullRequestAsync));

        var wrongType = await session.Client.CallToolAsync(AzureDevOpsMcpServer.WorkItemShow, new Dictionary<string, object?> { ["id"] = "not a number" });
        Assert.True(wrongType.IsError);

        // The same session still answers.
        var good = await session.Client.CallToolAsync(AzureDevOpsMcpServer.ProjectInfo);
        Assert.NotEqual(true, good.IsError);
    }

    [Fact]
    public async Task Repository_tool_without_a_repository_setting_is_an_error_result()
    {
        await using var session = await Session.StartAsync(Fake(), repository: null);

        var result = await session.Client.CallToolAsync(AzureDevOpsMcpServer.PullRequestShow, new Dictionary<string, object?> { ["id"] = 42 });

        Assert.True(result.IsError);
        Assert.Contains("repository", Text(result));
    }

    [Theory]
    [InlineData("pull_request_abandon")]
    [InlineData("work_item_create")]
    [InlineData("branch_delete")]
    [InlineData("no_such_tool")]
    public async Task Write_or_unknown_tool_is_refused(string name)
    {
        var fake = Fake();
        await using var session = await Session.StartAsync(fake);

        var refused = false;
        try
        {
            var result = await session.Client.CallToolAsync(name, new Dictionary<string, object?> { ["id"] = 42 });
            refused = result.IsError == true;
        }
        catch (McpException)
        {
            refused = true;
        }

        Assert.True(refused, $"{name} was not refused.");
        Assert.Empty(fake.Calls);

        // The refusal does not end the session.
        var good = await session.Client.CallToolAsync(AzureDevOpsMcpServer.ProjectInfo);
        Assert.NotEqual(true, good.IsError);
    }
}
