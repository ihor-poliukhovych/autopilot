using System.Text.Json.Nodes;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Settings;
using Autopilot.TestSupport;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Cli.Tests;

/// <summary>Task 804: <c>pool run</c> without <c>--release</c> takes the current release and says so; without releases nothing changes.</summary>
public sealed class PoolReleaseCliTests : IDisposable
{
    private readonly TempFolder _temp = new();

    private string WorkspacePath => _temp.Combine("ws");

    public void Dispose() => _temp.Dispose();

    private sealed class PassingFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence));
    }

    private Task<(int Exit, string Out, string Err)> Cli(params string[] args) => RunWithAsync(c => c, args);

    private async Task<(int Exit, string Out, string Err)> RunWithAsync(Func<CliContext, CliContext> adjust, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = adjust(new CliContext(TextReader.Null, output, error)
        {
            DoctorChecksTools = false,
            IsProcessAlive = _ => true,
            Program = ("autopilot", []),
        });
        var exit = await CliApp.RunAsync([.. args, "--workspace", WorkspacePath], context);
        return (exit, output.ToString(), error.ToString());
    }

    private async Task<TestRepo> AddProjectAsync(string releases)
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/a.cs"] = "class A {}\n" });
        await repo.GitAsync("branch", "release/a", "main");
        Assert.Equal(0, (await Cli("project", "add", "demo", "--repo", repo.Root)).Exit);
        new ProjectSettingsService(repo.Root, new Ws(WorkspacePath).ProjectFolder("demo")).Save(JsonNode.Parse(
            $$"""{ "commands": { "build": "echo build", "test": "echo test" }, "writablePaths": ["src/**"], "releases": { "items": [{{releases}}] } }""")!.AsObject());
        return repo;
    }

    [Fact]
    public async Task A_run_without_a_release_takes_the_current_one_and_the_status_names_it()
    {
        using var repo = await AddProjectAsync("""{ "name": "A", "branch": "release/a", "state": "current" }""");
        // A task without a release: the run for A must leave it in the pool.
        Assert.Equal(0, (await Cli("task", "add", "No release", "--project", "demo")).Exit);
        Assert.Equal(0, (await Cli("pool", "add", "1", "--project", "demo")).Exit);

        var run = await Cli("pool", "run", "--project", "demo");

        Assert.Equal(0, run.Exit);
        Assert.Contains("Release: A (only tasks of this release; branch release/a). No --release was given, so this is the current release.", run.Out, StringComparison.Ordinal);
        Assert.Contains("-release-A", run.Out, StringComparison.Ordinal);
        Assert.Equal(["1"], new PoolService(new Ws(WorkspacePath), "demo").List().Select(t => t.WorkItemId));
        Assert.Contains("Release of the latest run: A", (await Cli("pool", "status", "--project", "demo")).Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_final_pr_commands_reach_the_branch_of_a_release()
    {
        using var repo = await AddProjectAsync("""{ "name": "A", "branch": "release/a", "state": "current" }""");
        Assert.Equal(0, (await Cli("pool", "run", "--project", "demo")).Exit);
        var workspace = new Ws(WorkspacePath);
        var branch = Assert.Single(IntegrationService.StoredReleases(workspace, "demo")).Branch;

        var all = await Cli("pool", "integration", "--project", "demo");
        Assert.Contains($"Release A: branch {branch} (final PR into release/a)", all.Out, StringComparison.Ordinal);
        var one = await Cli("pool", "integration", "--release", "a", "--project", "demo");
        Assert.Contains($"Branch {branch} (final PR into release/a)", one.Out, StringComparison.Ordinal);

        var review = await Cli("pool", "integration", "review", "--release", "A", "--project", "demo");
        Assert.Equal(0, review.Exit);
        Assert.Contains("Reviewing commit ", review.Out, StringComparison.Ordinal);
        var merge = await Cli("pool", "integration", "merge", "--release", "A", "--project", "demo");
        Assert.Contains("pool integration pr --release \"A\"", merge.Err, StringComparison.Ordinal);

        Assert.NotEqual(0, (await Cli("pool", "integration", "--release", "C", "--project", "demo")).Exit);
        var fresh = await Cli("pool", "integration", "new", "--release", "A", "--project", "demo");
        Assert.Equal(0, fresh.Exit);
        Assert.Contains("A pool that is running now switches to the new integration branch at its next merge", fresh.Out, StringComparison.Ordinal);
        Assert.Empty(IntegrationService.StoredReleases(workspace, "demo"));
    }

    [Fact]
    public async Task With_integration_off_a_release_run_builds_its_task_on_the_release_branch()
    {
        using var repo = await AddProjectAsync("""{ "name": "A", "branch": "release/a", "state": "current" }, { "name": "B", "branch": "release/b" }""");
        await repo.GitAsync("checkout", "-b", "release/b");
        File.WriteAllText(Path.Combine(repo.Root, "src", "b.cs"), "class B {}\n");
        await repo.GitAsync("add", "src/b.cs");
        await repo.GitAsync("commit", "-m", "only on release b");
        await repo.GitAsync("checkout", "main");
        new ProjectSettingsService(repo.Root, new Ws(WorkspacePath).ProjectFolder("demo"))
            .Save(JsonNode.Parse("""{ "pool": { "integration": { "enabled": false } } }""")!.AsObject());
        Assert.Equal(0, (await Cli("task", "add", "Work for B", "--label", "release:B", "--project", "demo")).Exit);
        Assert.Equal(0, (await Cli("pool", "add", "1", "--project", "demo")).Exit);
        var sawReleaseFile = false;
        var runner = new FakeAgentRunner((request, _) =>
        {
            if (request.Role == AgentRole.Implementer)
            {
                sawReleaseFile = File.Exists(Path.Combine(request.WorkingDirectory, "src", "b.cs"));
                File.WriteAllText(Path.Combine(request.WorkingDirectory, "src", "a.cs"), "class A { int One() => 1; }\n");
                return FakeAgentRunner.Answer(new { summary = "Done.", testsThatProveIt = new[] { "A.One" }, doubts = Array.Empty<string>() });
            }

            return request.Role == AgentRole.Triage
                ? FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "Works" }, risk = "low" })
                : FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() });
        });
        Func<CliContext, CliContext> fake = c => c with
        {
            RunnerFactory = () => runner,
            WorktreeRoot = _temp.Combine("worktrees"),
            FactsCollectorFactory = _ => new PassingFacts(),
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
        };
        Assert.Equal(0, (await RunWithAsync(fake, "triage", "1", "--project", "demo")).Exit);

        var run = await RunWithAsync(fake, "pool", "run", "--release", "B", "--project", "demo");

        Assert.True(run.Exit == 0 && run.Out.Contains("Done 1,", StringComparison.Ordinal), run.Out + run.Err);
        Assert.True(sawReleaseFile);
        // The task branch starts at the release branch, not at main.
        await repo.GitAsync("merge-base", "--is-ancestor", "release/b", "autopilot/1");
    }

    [Fact]
    public async Task A_project_without_releases_runs_as_before()
    {
        using var repo = await AddProjectAsync(string.Empty);

        var run = await Cli("pool", "run", "--project", "demo");

        Assert.Equal(0, run.Exit);
        Assert.DoesNotContain("Release", run.Out, StringComparison.Ordinal);
        Assert.Contains("Integration branch: integration/", run.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("-release-", run.Out, StringComparison.Ordinal);
        Assert.DoesNotContain("Release", (await Cli("pool", "status", "--project", "demo")).Out, StringComparison.Ordinal);
    }
}
