using System.Text.Json;
using Autopilot.AzureDevOps;
using Autopilot.Core.Config;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary><c>ado workitem ...</c> over a fake client defined in this project. No network.</summary>
public sealed class AzureDevOpsWorkItemCommandTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakeWorkItemClient _client = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string WorkspacePath => _temp.Combine("ws");

    private async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error)
        {
            DoctorChecksTools = false,
            AzureDevOps = new AzureDevOpsModuleOptions { Tokens = new FixedToken() },
            AzureDevOpsClient = _client,
        };
        var exit = await CliApp.RunAsync([.. args, "--project", "shop", "--workspace", WorkspacePath], context);
        return (exit, output.ToString(), error.ToString());
    }

    private async Task<TestRepo> SetUpAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["a.cs"] = "class A {}" });
        var output = new StringWriter();
        var add = await CliApp.RunAsync(["project", "add", "shop", "--repo", repo.Root, "--workspace", WorkspacePath], new CliContext(TextReader.Null, output, output) { DoctorChecksTools = false });
        Assert.Equal(0, add);
        ConfigLoader.Save(new AutopilotConfig
        {
            Modules = new ModulesConfig
            {
                WorkItems = new ModuleConfig
                {
                    Type = "azure-devops",
                    Settings = new Dictionary<string, string>
                    {
                        ["organizationUrl"] = "https://dev.azure.com/contoso",
                        ["project"] = "Shop",
                        ["repository"] = "shop-api",
                    },
                },
            },
        }, repo.Root, Path.Combine(WorkspacePath, "projects", "shop"));
        return repo;
    }

    [Fact]
    public async Task Workitem_is_registered_under_ado_with_all_subcommands()
    {
        using var repo = await SetUpAsync();

        Assert.Contains("workitem", (await RunAsync("ado", "--help")).Out);
        var help = (await RunAsync("ado", "workitem", "--help")).Out;
        foreach (var name in new[] { "show", "query", "create", "update", "comment" })
        {
            Assert.Contains(name, help);
        }
    }

    [Fact]
    public async Task Show_prints_readable_text()
    {
        using var repo = await SetUpAsync();

        var result = await RunAsync("ado", "workitem", "show", "7");

        Assert.Equal(0, result.Exit);
        Assert.Contains("Work item 7: Fix login", result.Out);
        Assert.Contains("State:    Active", result.Out);
        Assert.Equal(["GetWorkItemsAsync"], _client.Calls);
    }

    [Fact]
    public async Task Show_json_is_valid_json()
    {
        using var repo = await SetUpAsync();

        var result = await RunAsync("ado", "workitem", "show", "7", "--json");

        Assert.Equal(0, result.Exit);
        using var doc = JsonDocument.Parse(result.Out);
        Assert.Equal(7, doc.RootElement.GetProperty("id").GetInt32());
        Assert.Equal("Fix login", doc.RootElement.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Query_prints_one_line_per_item_and_json()
    {
        using var repo = await SetUpAsync();

        var text = await RunAsync("ado", "workitem", "query", "SELECT [System.Id] FROM WorkItems", "--top", "5");
        Assert.Equal(5, _client.LastTop);
        var json = await RunAsync("ado", "workitem", "query", "SELECT [System.Id] FROM WorkItems", "--json");

        Assert.Equal(0, text.Exit);
        Assert.Contains("Fix login", text.Out);
        Assert.Equal(50, _client.LastTop);
        using var doc = JsonDocument.Parse(json.Out);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(1, doc.RootElement.GetArrayLength());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Create_without_yes_is_a_dry_run(bool asJson)
    {
        using var repo = await SetUpAsync();
        string[] args = asJson ? ["ado", "workitem", "create", "--title", "New", "--json"] : ["ado", "workitem", "create", "--title", "New"];

        var result = await RunAsync(args);

        Assert.Equal(0, result.Exit);
        Assert.Empty(_client.Calls);
        Assert.Contains(asJson ? "\"dryRun\": true" : "Dry run", result.Out);
        if (asJson)
        {
            using var _ = JsonDocument.Parse(result.Out);
        }
    }

    [Fact]
    public async Task Create_with_yes_calls_the_client_and_json_is_valid()
    {
        using var repo = await SetUpAsync();

        var result = await RunAsync("ado", "workitem", "create", "--title", "New", "--type", "Bug", "--description", "<p>d</p>", "--yes", "--json");

        Assert.Equal(0, result.Exit);
        var request = Assert.Single(_client.Created);
        Assert.Equal(("Bug", "New", "<p>d</p>"), (request.Type, request.Title, request.Description));
        using var doc = JsonDocument.Parse(result.Out);
        Assert.True(doc.RootElement.GetProperty("executed").GetBoolean());
    }

    [Fact]
    public async Task Update_without_yes_is_a_dry_run()
    {
        using var repo = await SetUpAsync();

        var text = await RunAsync("ado", "workitem", "update", "7", "--state", "Closed");
        var json = await RunAsync("ado", "workitem", "update", "7", "--state", "Closed", "--json");

        Assert.Equal(0, text.Exit);
        Assert.Contains("Dry run", text.Out);
        Assert.Empty(_client.Calls);
        using var doc = JsonDocument.Parse(json.Out);
        Assert.True(doc.RootElement.GetProperty("dryRun").GetBoolean());
    }

    [Fact]
    public async Task Update_with_yes_patches_only_the_given_fields()
    {
        using var repo = await SetUpAsync();

        var result = await RunAsync("ado", "workitem", "update", "7", "--title", "T2", "--state", "Closed", "--yes", "--json");

        Assert.Equal(0, result.Exit);
        var update = Assert.Single(_client.Updates);
        Assert.Equal(7, update.Id);
        Assert.False(update.ValidateOnly);
        Assert.Equal(["/fields/System.Title", "/fields/System.State"], update.Ops.Select(o => o.Path));
        Assert.Equal(["T2", "Closed"], update.Ops.Select(o => o.Value));
        using var doc = JsonDocument.Parse(result.Out);
        Assert.Equal(9, doc.RootElement.GetProperty("rev").GetInt32());
    }

    [Fact]
    public async Task Update_with_a_description_only_sends_one_op()
    {
        using var repo = await SetUpAsync();

        var result = await RunAsync("ado", "workitem", "update", "7", "--description", "<p>x</p>", "--yes");

        Assert.Equal(0, result.Exit);
        Assert.Equal("/fields/System.Description", Assert.Single(Assert.Single(_client.Updates).Ops).Path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_with_no_field_fails_with_a_message(bool yes)
    {
        using var repo = await SetUpAsync();
        string[] args = yes ? ["ado", "workitem", "update", "7", "--yes"] : ["ado", "workitem", "update", "7"];

        var result = await RunAsync(args);

        Assert.Equal(1, result.Exit);
        Assert.Contains("--title", result.Err);
        Assert.Empty(_client.Calls);
    }

    [Fact]
    public async Task Comment_without_yes_is_a_dry_run_and_with_yes_writes()
    {
        using var repo = await SetUpAsync();

        var dry = await RunAsync("ado", "workitem", "comment", "7", "--text", "hello", "--json");
        Assert.Equal(0, dry.Exit);
        Assert.Empty(_client.Calls);
        using (var doc = JsonDocument.Parse(dry.Out))
        {
            Assert.True(doc.RootElement.GetProperty("dryRun").GetBoolean());
        }

        var done = await RunAsync("ado", "workitem", "comment", "7", "--text", "hello", "--yes", "--json");
        Assert.Equal(0, done.Exit);
        Assert.Equal([(7, "hello")], _client.Comments);
        using var doc2 = JsonDocument.Parse(done.Out);
        Assert.True(doc2.RootElement.GetProperty("executed").GetBoolean());
    }

    [Theory]
    [InlineData("show", "999")]
    [InlineData("comment", "999")]
    public async Task A_client_error_goes_to_stderr_with_a_failure_exit(string verb, string id)
    {
        using var repo = await SetUpAsync();
        string[] args = verb == "comment" ? ["ado", "workitem", "comment", id, "--text", "x", "--yes"] : ["ado", "workitem", verb, id];

        var result = await RunAsync(args);

        Assert.Equal(1, result.Exit);
        Assert.Contains("999", result.Err);
        Assert.Empty(result.Out);
    }

    internal sealed class FixedToken : IAzureDevOpsTokenProvider
    {
        public Task<AzureDevOpsCredential> GetCredentialAsync(CancellationToken ct) => Task.FromResult(AzureDevOpsCredential.FromPat("dummytoken"));

        public string Describe() => "test token";
    }

    internal sealed class FakeWorkItemClient : IAzureDevOpsClient
    {
        public List<string> Calls { get; } = [];

        public int LastTop { get; private set; }

        public List<WorkItemCreate> Created { get; } = [];

        public List<(int Id, IReadOnlyList<WorkItemPatchOp> Ops, bool ValidateOnly)> Updates { get; } = [];

        public List<(int Id, string Text)> Comments { get; } = [];

        private static AdoWorkItem Item(int id) => new(id, 3, new Dictionary<string, JsonElement>
        {
            ["System.Title"] = JsonSerializer.SerializeToElement("Fix login"),
            ["System.State"] = JsonSerializer.SerializeToElement("Active"),
            ["System.WorkItemType"] = JsonSerializer.SerializeToElement("Bug"),
        });

        public Task<IReadOnlyList<AdoWorkItem>> GetWorkItemsAsync(IReadOnlyList<int> ids, CancellationToken ct)
        {
            Calls.Add(nameof(GetWorkItemsAsync));
            return ids.Contains(999)
                ? Task.FromException<IReadOnlyList<AdoWorkItem>>(new AzureDevOpsException("Work item 999 was not found.", null))
                : Task.FromResult<IReadOnlyList<AdoWorkItem>>([.. ids.Select(Item)]);
        }

        public Task<IReadOnlyList<int>> QueryWorkItemIdsAsync(string wiql, int top, CancellationToken ct)
        {
            Calls.Add(nameof(QueryWorkItemIdsAsync));
            LastTop = top;
            return Task.FromResult<IReadOnlyList<int>>([7]);
        }

        public Task<AdoWorkItemChange> CreateWorkItemAsync(WorkItemCreate request, CancellationToken ct)
        {
            Calls.Add(nameof(CreateWorkItemAsync));
            Created.Add(request);
            return Task.FromResult(new AdoWorkItemChange(42, 1, null, new AdoChange("create", ["42"], [])));
        }

        public Task<int> UpdateWorkItemAsync(int workItemId, int? expectedRev, IReadOnlyList<WorkItemPatchOp> ops, bool validateOnly, CancellationToken ct)
        {
            Calls.Add(nameof(UpdateWorkItemAsync));
            Updates.Add((workItemId, ops, validateOnly));
            return Task.FromResult(9);
        }

        public Task AddCommentAsync(int workItemId, string htmlText, CancellationToken ct)
        {
            Calls.Add(nameof(AddCommentAsync));
            if (workItemId == 999)
            {
                return Task.FromException(new AzureDevOpsException("Work item 999 was not found.", null));
            }

            Comments.Add((workItemId, htmlText));
            return Task.CompletedTask;
        }

        public Task<AdoWorkItemChange> LinkWorkItemToPullRequestAsync(int workItemId, string projectId, string repositoryId, int pullRequestId, CancellationToken ct) => throw new NotSupportedException();

        public Task<AdoPullRequest> GetPullRequestAsync(string repositoryId, int pullRequestId, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<AdoPullRequest>> ListPullRequestsAsync(string repositoryId, PullRequestQuery query, CancellationToken ct) => throw new NotSupportedException();

        public Task<AdoPullRequest> CreateDraftPullRequestAsync(string repositoryId, PullRequestCreate request, CancellationToken ct) => throw new NotSupportedException();

        public Task<AdoPullRequestChange> UpdatePullRequestTargetBranchAsync(string repositoryId, int pullRequestId, string targetBranch, CancellationToken ct) => throw new NotSupportedException();

        public Task<AdoPullRequestChange> SetPullRequestDraftAsync(string repositoryId, int pullRequestId, bool isDraft, CancellationToken ct) => throw new NotSupportedException();

        public Task<AdoPullRequestChange> AbandonPullRequestAsync(string repositoryId, int pullRequestId, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<AdoThread>> GetPullRequestThreadsAsync(string repositoryId, int pullRequestId, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<AdoBranch>> ListBranchesAsync(string repositoryId, string? pattern, CancellationToken ct) => throw new NotSupportedException();

        public Task<AdoBranchChange> CreateBranchAsync(string repositoryId, string branch, string fromObjectId, CancellationToken ct) => throw new NotSupportedException();

        public Task<AdoBranchChange> DeleteBranchAsync(string repositoryId, string branch, string currentObjectId, CancellationToken ct) => throw new NotSupportedException();

        public Task<AdoBranchComparison> CompareBranchesAsync(string repositoryId, string baseBranch, string target, CancellationToken ct) => throw new NotSupportedException();

        public Task<AdoRepository> GetRepositoryAsync(string repository, CancellationToken ct) => throw new NotSupportedException();

        public Task<AdoProject> GetProjectAsync(CancellationToken ct) => throw new NotSupportedException();
    }
}
