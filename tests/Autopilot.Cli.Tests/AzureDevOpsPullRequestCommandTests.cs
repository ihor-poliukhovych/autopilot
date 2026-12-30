using System.Text.Json;
using Autopilot.AzureDevOps;
using Autopilot.Core.Config;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary><c>ado pr ...</c> over a fake client defined in this project. No network.</summary>
public sealed class AzureDevOpsPullRequestCommandTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly FakePrClient _client = new();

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

    private static string[] Writes(FakePrClient client) =>
        [.. client.Calls.Where(c => c is "CreateDraftPullRequestAsync" or "UpdatePullRequestTargetBranchAsync" or "SetPullRequestDraftAsync" or "AbandonPullRequestAsync")];

    [Fact]
    public async Task Pr_is_registered_under_ado_with_all_subcommands()
    {
        using var repo = await SetUpAsync();

        Assert.Contains("pr", (await RunAsync("ado", "--help")).Out);
        var help = (await RunAsync("ado", "pr", "--help")).Out;
        foreach (var name in new[] { "create", "update", "retarget", "abandon", "list", "show" })
        {
            Assert.Contains(name, help);
        }
    }

    [Fact]
    public async Task Create_refuses_a_title_or_description_with_a_secret_before_any_request_and_passes_an_ordinary_one()
    {
        using var repo = await SetUpAsync();
        var secret = "ghp_" + new string('e', 36);

        var inDescription = await RunAsync("ado", "pr", "create", "--source", "autopilot/1", "--target", "main", "--title", "Fix", "--description", $"log {secret}", "--yes");
        var inTitle = await RunAsync("ado", "pr", "create", "--source", "autopilot/1", "--target", "main", "--title", $"Fix {secret}", "--yes");

        Assert.NotEqual(0, inDescription.Exit);
        Assert.NotEqual(0, inTitle.Exit);
        Assert.Contains("pull request description", inDescription.Err, StringComparison.Ordinal);
        Assert.Contains("pull request title", inTitle.Err, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, inDescription.Err + inTitle.Err + inDescription.Out + inTitle.Out, StringComparison.Ordinal);
        Assert.Empty(_client.Calls);

        var ordinary = await RunAsync("ado", "pr", "create", "--source", "autopilot/1", "--target", "main", "--title", "Fix", "--description", "src/Auth/TokenService.cs:42: finding, cancellationToken: ct", "--yes");

        Assert.Equal(0, ordinary.Exit);
        Assert.Contains("CreateDraftPullRequestAsync", Writes(_client));
    }

    [Fact]
    public async Task Update_has_no_title_or_description_option()
    {
        using var repo = await SetUpAsync();

        var help = (await RunAsync("ado", "pr", "update", "--help")).Out;
        var withTitle = await RunAsync("ado", "pr", "update", "5", "--state", "ready", "--title", "x");
        var withDescription = await RunAsync("ado", "pr", "update", "5", "--state", "ready", "--description", "x");

        Assert.DoesNotContain("--title", help);
        Assert.DoesNotContain("--description", help);
        Assert.NotEqual(0, withTitle.Exit);
        Assert.NotEqual(0, withDescription.Exit);
        Assert.Empty(Writes(_client));
    }

    public static TheoryData<string[], string> WriteCommands => new()
    {
        { ["ado", "pr", "create", "--source", "autopilot/1", "--target", "main", "--title", "T"], "CreateDraftPullRequestAsync" },
        { ["ado", "pr", "update", "5", "--state", "ready"], "SetPullRequestDraftAsync" },
        { ["ado", "pr", "retarget", "5", "release"], "UpdatePullRequestTargetBranchAsync" },
        { ["ado", "pr", "abandon", "5"], "AbandonPullRequestAsync" },
    };

    [Theory]
    [MemberData(nameof(WriteCommands))]
    public async Task Without_yes_it_is_a_dry_run_and_does_not_write(string[] args, string method)
    {
        using var repo = await SetUpAsync();

        var text = await RunAsync(args);
        var json = await RunAsync([.. args, "--json"]);

        Assert.Equal(0, text.Exit);
        Assert.Contains("Dry run", text.Out);
        Assert.Contains("--yes", text.Out);
        Assert.Equal(0, json.Exit);
        using var doc = JsonDocument.Parse(json.Out);
        Assert.True(doc.RootElement.GetProperty("dryRun").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("executed").GetBoolean());
        Assert.DoesNotContain(method, _client.Calls);
        Assert.Empty(Writes(_client));
    }

    [Theory]
    [MemberData(nameof(WriteCommands))]
    public async Task With_yes_it_calls_the_client_write_method(string[] args, string method)
    {
        using var repo = await SetUpAsync();

        var text = await RunAsync([.. args, "--yes"]);
        var json = await RunAsync([.. args, "--yes", "--json"]);

        Assert.Equal(0, text.Exit);
        Assert.NotEmpty(text.Out);
        Assert.Equal(0, json.Exit);
        using var doc = JsonDocument.Parse(json.Out);
        Assert.True(doc.RootElement.GetProperty("executed").GetBoolean());
        Assert.Equal(2, _client.Calls.Count(c => c == method));
        Assert.Equal([method, method], Writes(_client));
    }

    [Fact]
    public async Task Write_calls_pass_the_right_arguments()
    {
        using var repo = await SetUpAsync();

        await RunAsync("ado", "pr", "create", "--source", "refs/heads/autopilot/1", "--target", "main", "--title", "T", "--description", "D", "--yes");
        await RunAsync("ado", "pr", "update", "5", "--state", "ready", "--yes");
        await RunAsync("ado", "pr", "update", "6", "--state", "draft", "--yes");
        await RunAsync("ado", "pr", "retarget", "5", "release", "--yes");
        await RunAsync("ado", "pr", "abandon", "6", "--yes");

        var create = Assert.Single(_client.Created);
        Assert.Equal(new PullRequestCreate("autopilot/1", "main", "T", "D", null), create);
        Assert.Equal([(5, false), (6, true)], _client.Drafts);
        Assert.Equal([(5, "release")], _client.Retargets);
        Assert.Equal([6], _client.Abandoned);
    }

    [Fact]
    public async Task Update_rejects_an_unknown_state()
    {
        using var repo = await SetUpAsync();

        var result = await RunAsync("ado", "pr", "update", "5", "--state", "done", "--yes");

        Assert.Equal(1, result.Exit);
        Assert.Contains("--state", result.Err);
        Assert.Empty(Writes(_client));
    }

    [Fact]
    public async Task List_prints_text_and_json()
    {
        using var repo = await SetUpAsync();

        var text = await RunAsync("ado", "pr", "list");
        var json = await RunAsync("ado", "pr", "list", "--json", "--status", "all");

        Assert.Equal(0, text.Exit);
        Assert.Contains("Add login", text.Out);
        Assert.Contains("autopilot/1 -> main", text.Out);
        Assert.Equal(0, json.Exit);
        using var doc = JsonDocument.Parse(json.Out);
        Assert.Equal(2, doc.RootElement.GetArrayLength());
        Assert.Equal(5, doc.RootElement[0].GetProperty("pullRequestId").GetInt32());
        Assert.Equal("all", _client.LastQuery!.Status);
        Assert.Contains("ListPullRequestsAsync", _client.Calls);
    }

    [Fact]
    public async Task Show_prints_text_and_json()
    {
        using var repo = await SetUpAsync();

        var text = await RunAsync("ado", "pr", "show", "5");
        var json = await RunAsync("ado", "pr", "show", "5", "--json");

        Assert.Equal(0, text.Exit);
        Assert.Contains("Pull request 5: Add login", text.Out);
        Assert.Contains("Adds the login page.", text.Out);
        Assert.Equal(0, json.Exit);
        using var doc = JsonDocument.Parse(json.Out);
        Assert.Equal("Add login", doc.RootElement.GetProperty("title").GetString());
        Assert.Contains("GetPullRequestAsync", _client.Calls);
    }

    [Theory]
    [InlineData("show", false)]
    [InlineData("abandon", true)]
    public async Task A_missing_pull_request_is_a_failure_with_a_message(string command, bool needsYes)
    {
        using var repo = await SetUpAsync();
        string[] args = needsYes ? ["ado", "pr", command, "999", "--yes"] : ["ado", "pr", command, "999"];

        var result = await RunAsync(args);

        Assert.Equal(1, result.Exit);
        Assert.Contains("Pull request 999 was not found", result.Err);
        Assert.Empty(result.Out);
    }

    [Fact]
    public async Task A_non_ado_failure_such_as_http_is_also_a_failure_with_a_message()
    {
        using var repo = await SetUpAsync();
        _client.FailWrites = true;
        _client.WriteFailure = new HttpRequestException("connection reset");

        var result = await RunAsync("ado", "pr", "abandon", "6", "--yes");

        Assert.Equal(1, result.Exit);
        Assert.Contains("connection reset", result.Err);
        Assert.Empty(result.Out);
    }

    [Fact]
    public async Task An_ado_error_on_a_write_is_a_failure_with_a_message()
    {
        using var repo = await SetUpAsync();
        _client.FailWrites = true;

        var result = await RunAsync("ado", "pr", "retarget", "5", "release", "--yes");

        Assert.Equal(1, result.Exit);
        Assert.Contains("policy", result.Err);
    }

    private sealed class FixedToken : IAzureDevOpsTokenProvider
    {
        public Task<AzureDevOpsCredential> GetCredentialAsync(CancellationToken ct) => Task.FromResult(AzureDevOpsCredential.FromPat("dummytoken"));

        public string Describe() => "test token";
    }

    private sealed class FakePrClient : IAzureDevOpsClient
    {
        private static readonly AdoPullRequest Five = new(5, "https://example/pr/5", false, "active", "Add login", "Adds the login page.", "autopilot/1", "main");
        private static readonly AdoPullRequest Six = new(6, "https://example/pr/6", true, "active", "Fix bug", "", "autopilot/2", "main");

        public List<string> Calls { get; } = [];

        public List<PullRequestCreate> Created { get; } = [];

        public List<(int Id, bool IsDraft)> Drafts { get; } = [];

        public List<(int Id, string Target)> Retargets { get; } = [];

        public List<int> Abandoned { get; } = [];

        public PullRequestQuery? LastQuery { get; private set; }

        public bool FailWrites { get; set; }

        public Exception? WriteFailure { get; set; }

        public Task<AdoPullRequest> GetPullRequestAsync(string repositoryId, int pullRequestId, CancellationToken ct) =>
            Record(nameof(GetPullRequestAsync), () => Find(pullRequestId));

        public Task<IReadOnlyList<AdoPullRequest>> ListPullRequestsAsync(string repositoryId, PullRequestQuery query, CancellationToken ct) =>
            Record<IReadOnlyList<AdoPullRequest>>(nameof(ListPullRequestsAsync), () =>
            {
                LastQuery = query;
                return [Five, Six];
            });

        public Task<AdoPullRequest> CreateDraftPullRequestAsync(string repositoryId, PullRequestCreate request, CancellationToken ct) =>
            Record(nameof(CreateDraftPullRequestAsync), () =>
            {
                Created.Add(request);
                return Five with { SourceBranch = request.SourceBranch, TargetBranch = request.TargetBranch, Title = request.Title };
            });

        public Task<AdoPullRequestChange> UpdatePullRequestTargetBranchAsync(string repositoryId, int pullRequestId, string targetBranch, CancellationToken ct) =>
            Record(nameof(UpdatePullRequestTargetBranchAsync), () =>
            {
                Retargets.Add((pullRequestId, targetBranch));
                return Change("retarget", pullRequestId);
            });

        public Task<AdoPullRequestChange> SetPullRequestDraftAsync(string repositoryId, int pullRequestId, bool isDraft, CancellationToken ct) =>
            Record(nameof(SetPullRequestDraftAsync), () =>
            {
                Drafts.Add((pullRequestId, isDraft));
                return Change("draft", pullRequestId);
            });

        public Task<AdoPullRequestChange> AbandonPullRequestAsync(string repositoryId, int pullRequestId, CancellationToken ct) =>
            Record(nameof(AbandonPullRequestAsync), () =>
            {
                Abandoned.Add(pullRequestId);
                return Change("abandon", pullRequestId);
            });

        public Task<AdoRepository> GetRepositoryAsync(string repository, CancellationToken ct) =>
            Record(nameof(GetRepositoryAsync), () => new AdoRepository("repo-1", repository, "p1", null, null, "refs/heads/main"));

        public Task<AdoWorkItemChange> CreateWorkItemAsync(WorkItemCreate request, CancellationToken ct) => throw new NotSupportedException();

        public Task<AdoWorkItemChange> LinkWorkItemToPullRequestAsync(int workItemId, string projectId, string repositoryId, int pullRequestId, CancellationToken ct) => throw new NotSupportedException();

        public Task<int> UpdateWorkItemAsync(int workItemId, int? expectedRev, IReadOnlyList<WorkItemPatchOp> ops, bool validateOnly, CancellationToken ct) => throw new NotSupportedException();

        public Task AddCommentAsync(int workItemId, string htmlText, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<AdoWorkItem>> GetWorkItemsAsync(IReadOnlyList<int> ids, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<int>> QueryWorkItemIdsAsync(string wiql, int top, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<AdoThread>> GetPullRequestThreadsAsync(string repositoryId, int pullRequestId, CancellationToken ct) => throw new NotSupportedException();

        public Task<IReadOnlyList<AdoBranch>> ListBranchesAsync(string repositoryId, string? pattern, CancellationToken ct) => throw new NotSupportedException();

        public Task<AdoBranchChange> CreateBranchAsync(string repositoryId, string branch, string fromObjectId, CancellationToken ct) => throw new NotSupportedException();

        public Task<AdoBranchChange> DeleteBranchAsync(string repositoryId, string branch, string currentObjectId, CancellationToken ct) => throw new NotSupportedException();

        public Task<AdoBranchComparison> CompareBranchesAsync(string repositoryId, string baseBranch, string target, CancellationToken ct) => throw new NotSupportedException();

        public Task<AdoProject> GetProjectAsync(CancellationToken ct) => throw new NotSupportedException();

        private static AdoPullRequest Find(int id) =>
            id == 5 ? Five : id == 6 ? Six : throw new AzureDevOpsException($"Pull request {id} was not found.", null);

        private static AdoPullRequestChange Change(string operation, int id) =>
            new(Find(id), new AdoChange(operation, [id.ToString(System.Globalization.CultureInfo.InvariantCulture)], []));

        private Task<T> Record<T>(string method, Func<T> result)
        {
            Calls.Add(method);
            try
            {
                if (FailWrites && method is not (nameof(GetRepositoryAsync) or nameof(GetPullRequestAsync) or nameof(ListPullRequestsAsync)))
                {
                    throw WriteFailure ?? new AzureDevOpsException("Rejected by a branch policy.", null);
                }

                return Task.FromResult(result());
            }
            catch (Exception ex)
            {
                return Task.FromException<T>(ex);
            }
        }
    }
}
