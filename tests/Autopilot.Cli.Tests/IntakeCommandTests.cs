using Autopilot.Core.Config;
using Autopilot.Core.Intake;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary><c>autopilot intake github</c> over a fake GitHub. No network, no gh.</summary>
public sealed class IntakeCommandTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string WorkspacePath => _temp.Combine("ws");

    private sealed class Reader(params GitHubIssue[] issues) : IGitHubIssueReader
    {
        public Task<IReadOnlyList<GitHubIssue>> ListOpenAsync(string repository, IReadOnlyList<string> labels, CancellationToken ct) => Task.FromResult<IReadOnlyList<GitHubIssue>>(issues);
    }

    private async Task<TestRepo> SetUpAsync(bool on)
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["a.cs"] = "class A {}" });
        var output = new StringWriter();
        Assert.Equal(0, await CliApp.RunAsync(["project", "add", "shop", "--repo", repo.Root, "--workspace", WorkspacePath], new CliContext(TextReader.Null, output, output) { DoctorChecksTools = false }));
        if (on)
        {
            ConfigLoader.Save(new AutopilotConfig { Intake = new IntakeConfig { Github = new GithubIntakeConfig { Enabled = true, Repository = "acme/widgets" } } }, repo.Root, Path.Combine(WorkspacePath, "projects", "shop"));
        }

        return repo;
    }

    private async Task<(int Exit, string Out)> RunAsync(params GitHubIssue[] issues)
    {
        var output = new StringWriter();
        var context = new CliContext(TextReader.Null, output, output) { DoctorChecksTools = false, IssueReader = new Reader(issues) };
        var exit = await CliApp.RunAsync(["intake", "github", "--project", "shop", "--once", "--workspace", WorkspacePath], context);
        return (exit, output.ToString());
    }

    private static GitHubIssue Issue(int n) => new(n, "Bug " + n, "text", ["bug"], $"https://github.com/acme/widgets/issues/{n}", "x");

    [Fact]
    public async Task Imports_once_and_a_second_run_creates_none()
    {
        using var repo = await SetUpAsync(on: true);

        var first = await RunAsync(Issue(1), Issue(2));
        var second = await RunAsync(Issue(1), Issue(2));

        Assert.Equal(0, first.Exit);
        Assert.Contains("2 new issues became tasks", first.Out);
        Assert.Equal(0, second.Exit);
        Assert.Contains("No new issues. 2 already imported.", second.Out);
        var tasks = new LocalTaskService(Workspace.Resolve(WorkspacePath, notice: _ => { }), "shop");
        Assert.Equal(2, tasks.List(includeClosed: true).Count);
    }

    [Fact]
    public async Task While_off_it_reads_nothing_and_says_how_to_switch_it_on()
    {
        using var repo = await SetUpAsync(on: false);

        var result = await RunAsync(Issue(1));

        Assert.NotEqual(0, result.Exit);
        Assert.Contains("intake is off", result.Out);
    }
}
