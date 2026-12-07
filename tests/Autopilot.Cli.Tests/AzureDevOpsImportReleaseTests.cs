using System.Net;
using System.Text;
using System.Text.Json;
using Autopilot.AzureDevOps;
using Autopilot.Core.Config;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary><c>ado import --release</c> over a fake HTTP handler. No network.</summary>
public sealed class AzureDevOpsImportReleaseTests : IDisposable
{
    private const string Query = "SELECT [System.Id] FROM WorkItems WHERE [System.State] = 'Active'";

    private readonly TempFolder _temp = new();
    private readonly WiqlHandler _ado = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string WorkspacePath => _temp.Combine("ws");

    private async Task<(int Exit, string Err)> ImportAsync(params string[] extra)
    {
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, new StringWriter(), error)
        {
            DoctorChecksTools = false,
            AzureDevOps = new AzureDevOpsModuleOptions { Handler = _ado, Tokens = new FixedToken() },
        };
        var exit = await CliApp.RunAsync(["ado", "import", .. extra, "--project", "shop", "--workspace", WorkspacePath], context);
        return (exit, error.ToString());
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
                        ["query"] = Query,
                    },
                },
            },
            Releases = new ReleasesConfig
            {
                Items =
                [
                    new ReleaseConfig { Name = "7.14", Branch = "release/7.14", Iteration = "Shop\\7.14" },
                    new ReleaseConfig { Name = "7.15", Branch = "release/7.15" },
                ],
            },
        }, repo.Root, Path.Combine(WorkspacePath, "projects", "shop"));
        return repo;
    }

    [Fact]
    public async Task A_release_with_an_iteration_narrows_the_query_that_runs()
    {
        using var repo = await SetUpAsync();

        var result = await ImportAsync("--release", "7.14");

        Assert.Equal(0, result.Exit);
        Assert.Equal("SELECT [System.Id] FROM WorkItems WHERE ([System.State] = 'Active') AND [System.IterationPath] UNDER 'Shop\\7.14'", Assert.Single(_ado.Queries));
    }

    [Theory]
    [InlineData]
    [InlineData("--release", "7.15")]
    public async Task Otherwise_the_configured_query_runs(params string[] extra)
    {
        using var repo = await SetUpAsync();

        var result = await ImportAsync(extra);

        Assert.Equal(0, result.Exit);
        Assert.Equal(Query, Assert.Single(_ado.Queries));
    }

    [Fact]
    public async Task An_unknown_release_fails_by_name_and_runs_nothing()
    {
        using var repo = await SetUpAsync();

        var result = await ImportAsync("--release", "9.9");

        Assert.NotEqual(0, result.Exit);
        Assert.Contains("9.9", result.Err);
        Assert.Empty(_ado.Queries);
    }

    private sealed class FixedToken : IAzureDevOpsTokenProvider
    {
        public Task<AzureDevOpsCredential> GetCredentialAsync(CancellationToken ct) => Task.FromResult(AzureDevOpsCredential.FromPat("dummytoken"));

        public string Describe() => "test token";
    }

    private sealed class WiqlHandler : HttpMessageHandler
    {
        public List<string> Queries { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Queries.Add(body.RootElement.GetProperty("query").GetString()!);
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"workItems\":[]}", Encoding.UTF8, "application/json") };
        }
    }
}
