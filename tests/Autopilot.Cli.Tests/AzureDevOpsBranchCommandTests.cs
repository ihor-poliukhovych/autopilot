using System.Net;
using System.Text;
using System.Text.Json;
using Autopilot.AzureDevOps;
using Autopilot.Core.Config;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary><c>ado branch list|create|delete</c> over a fake HTTP handler. No network.</summary>
public sealed class AzureDevOpsBranchCommandTests : IDisposable
{
    private const string RepoId = "5febef5a-833d-4e14-b9c0-14cb638f91e6";
    private const string MainId = "aaaa000000000000000000000000000000000001";
    private const string AgentId = "bbbb000000000000000000000000000000000002";
    private const string OtherId = "cccc000000000000000000000000000000000003";
    private const string PolicyId = "dddd000000000000000000000000000000000004";

    private readonly TempFolder _temp = new();
    private readonly FakeAdo _ado = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string WorkspacePath => _temp.Combine("ws");

    private async Task<(int Exit, string Out, string Err)> RunAsync(TestRepo repo, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error)
        {
            DoctorChecksTools = false,
            AzureDevOps = new AzureDevOpsModuleOptions { Handler = _ado, Tokens = new FixedToken() },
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
    public async Task List_prints_branches_as_text_and_filters_by_prefix()
    {
        using var repo = await SetUpAsync();

        var all = await RunAsync(repo, "ado", "branch", "list");
        var filtered = await RunAsync(repo, "ado", "branch", "list", "autopilot/");

        Assert.Equal(0, all.Exit);
        Assert.Contains("main", all.Out);
        Assert.Contains("autopilot/42", all.Out);
        Assert.Equal(0, filtered.Exit);
        Assert.Contains("autopilot/42", filtered.Out);
        Assert.DoesNotContain("main", filtered.Out);
        Assert.Contains(_ado.Requests, r => r.Contains("filter=heads/autopilot/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task List_json_is_an_array_of_name_and_objectId()
    {
        using var repo = await SetUpAsync();

        var result = await RunAsync(repo, "ado", "branch", "list", "--json");

        Assert.Equal(0, result.Exit);
        using var json = JsonDocument.Parse(result.Out);
        var first = json.RootElement.EnumerateArray().First();
        Assert.Equal(["name", "objectId"], first.EnumerateObject().Select(p => p.Name));
        Assert.Equal("main", first.GetProperty("name").GetString());
        Assert.Equal(MainId, first.GetProperty("objectId").GetString());
        Assert.Equal(4, json.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task Create_without_yes_fails_and_sends_nothing()
    {
        using var repo = await SetUpAsync();

        var result = await RunAsync(repo, "ado", "branch", "create", "autopilot/new");

        Assert.Equal(1, result.Exit);
        Assert.Contains("--yes", result.Err);
        Assert.Empty(_ado.Requests);
    }

    [Fact]
    public async Task Create_uses_the_default_branch_head_and_prints_json()
    {
        using var repo = await SetUpAsync();

        var result = await RunAsync(repo, "ado", "branch", "create", "autopilot/new", "--yes", "--json");

        Assert.Equal(0, result.Exit);
        using var json = JsonDocument.Parse(result.Out);
        Assert.Equal("autopilot/new", json.RootElement.GetProperty("name").GetString());
        Assert.Equal(MainId, json.RootElement.GetProperty("objectId").GetString());
        Assert.Equal("main", json.RootElement.GetProperty("from").GetString());
        Assert.True(json.RootElement.GetProperty("created").GetBoolean());
        var post = Assert.Single(_ado.Posts);
        Assert.Contains("refs/heads/autopilot/new", post);
        Assert.Contains(MainId, post);
    }

    [Fact]
    public async Task Create_with_from_uses_that_branch_head()
    {
        using var repo = await SetUpAsync();

        var result = await RunAsync(repo, "ado", "branch", "create", "autopilot/new", "--from", "autopilot/42", "--yes");

        Assert.Equal(0, result.Exit);
        Assert.Contains("Created autopilot/new from autopilot/42", result.Out);
        Assert.Contains(AgentId, Assert.Single(_ado.Posts));
    }

    [Fact]
    public async Task Delete_without_yes_fails_and_sends_nothing()
    {
        using var repo = await SetUpAsync();

        var result = await RunAsync(repo, "ado", "branch", "delete", "autopilot/42");

        Assert.Equal(1, result.Exit);
        Assert.Contains("--yes", result.Err);
        Assert.Empty(_ado.Requests);
    }

    [Fact]
    public async Task Delete_removes_an_unprotected_autopilot_branch()
    {
        using var repo = await SetUpAsync();

        var result = await RunAsync(repo, "ado", "branch", "delete", "autopilot/42", "--yes", "--json");

        Assert.Equal(0, result.Exit);
        using var json = JsonDocument.Parse(result.Out);
        Assert.Equal("autopilot/42", json.RootElement.GetProperty("name").GetString());
        Assert.Equal(AgentId, json.RootElement.GetProperty("objectId").GetString());
        Assert.True(json.RootElement.GetProperty("deleted").GetBoolean());
        Assert.False(json.RootElement.GetProperty("forced").GetBoolean());
        var post = Assert.Single(_ado.Posts);
        Assert.Contains("refs/heads/autopilot/42", post);
        Assert.Contains(AgentId, post);
    }

    [Theory]
    [InlineData("main", "default branch")]
    [InlineData("autopilot/guarded", "branch policy")]
    [InlineData("feature/x", "does not start with autopilot/")]
    public async Task Delete_refuses_a_protected_branch_and_names_the_reason(string branch, string reason)
    {
        using var repo = await SetUpAsync();

        var result = await RunAsync(repo, "ado", "branch", "delete", branch, "--yes");

        Assert.Equal(1, result.Exit);
        Assert.Contains(reason, result.Err);
        Assert.Empty(_ado.Posts);
    }

    [Theory]
    [InlineData("main")]
    [InlineData("autopilot/guarded")]
    [InlineData("feature/x")]
    public async Task Delete_of_a_protected_branch_works_with_the_exact_force_name(string branch)
    {
        using var repo = await SetUpAsync();

        var result = await RunAsync(repo, "ado", "branch", "delete", branch, "--yes", "--force-name", branch, "--json");

        Assert.Equal(0, result.Exit);
        using var json = JsonDocument.Parse(result.Out);
        Assert.True(json.RootElement.GetProperty("forced").GetBoolean());
        Assert.Single(_ado.Posts);
    }

    [Fact]
    public async Task Delete_with_a_wrong_force_name_is_refused()
    {
        using var repo = await SetUpAsync();

        var result = await RunAsync(repo, "ado", "branch", "delete", "main", "--yes", "--force-name", "Main");

        Assert.Equal(1, result.Exit);
        Assert.Contains("default branch", result.Err);
        Assert.Empty(_ado.Posts);
    }

    [Fact]
    public async Task A_policy_rejection_is_an_error_on_the_error_stream()
    {
        using var repo = await SetUpAsync();
        _ado.RejectWrites = true;

        var result = await RunAsync(repo, "ado", "branch", "delete", "autopilot/42", "--yes");

        Assert.Equal(1, result.Exit);
        Assert.Contains("policy", result.Err, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(result.Out);
    }

    [Fact]
    public async Task Branch_commands_are_listed_in_the_help()
    {
        using var repo = await SetUpAsync();

        Assert.Contains("branch", (await RunAsync(repo, "ado", "--help")).Out);
        var help = (await RunAsync(repo, "ado", "branch", "--help")).Out;
        Assert.Contains("list", help);
        Assert.Contains("create", help);
        Assert.Contains("delete", help);
    }

    private sealed class FixedToken : IAzureDevOpsTokenProvider
    {
        public Task<AzureDevOpsCredential> GetCredentialAsync(CancellationToken ct) => Task.FromResult(AzureDevOpsCredential.FromPat("dummytoken"));

        public string Describe() => "test token";
    }

    private sealed class FakeAdo : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        public List<string> Posts { get; } = [];

        public bool RejectWrites { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.AbsoluteUri);
            Requests.Add(url);
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);

            if (request.Method == HttpMethod.Post && url.Contains("/refs?", StringComparison.Ordinal))
            {
                Posts.Add(body);
                return RejectWrites
                    ? Json("{\"message\":\"TF402455: Pushes to this branch are not permitted; you must use a pull request. branch policy\"}", HttpStatusCode.Forbidden)
                    : Json("{\"value\":[{\"success\":true,\"updateStatus\":\"succeeded\"}]}");
            }

            if (url.Contains("/policy/configurations", StringComparison.Ordinal))
            {
                return Json(url.Contains("refName=refs/heads/autopilot/guarded", StringComparison.Ordinal)
                    ? "{\"value\":[{\"id\":7,\"isEnabled\":true,\"isBlocking\":true,\"isDeleted\":false,\"type\":{\"id\":\"" + PolicyId + "\",\"displayName\":\"Minimum number of reviewers\"},\"settings\":{}}]}"
                    : "{\"value\":[]}");
            }

            if (url.Contains($"/repositories/{RepoId}/refs", StringComparison.Ordinal))
            {
                var filter = url[(url.IndexOf("filter=heads/", StringComparison.Ordinal) + "filter=heads/".Length)..].Split('&')[0];
                var refs = new (string Name, string Id)[]
                {
                    ("main", MainId), ("autopilot/42", AgentId), ("autopilot/guarded", OtherId), ("feature/x", OtherId),
                }.Where(r => r.Name.StartsWith(filter, StringComparison.Ordinal));
                return Json("{\"value\":[" + string.Join(",", refs.Select(r => $"{{\"name\":\"refs/heads/{r.Name}\",\"objectId\":\"{r.Id}\"}}")) + "]}");
            }

            if (url.Contains("/_apis/git/repositories/shop-api", StringComparison.Ordinal))
            {
                return Json($"{{\"id\":\"{RepoId}\",\"name\":\"shop-api\",\"project\":{{\"id\":\"p1\",\"name\":\"Shop\"}},\"defaultBranch\":\"refs/heads/main\",\"webUrl\":\"https://dev.azure.com/contoso/Shop/_git/shop-api\"}}");
            }

            return Json("{\"message\":\"no fake route\"}", HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
