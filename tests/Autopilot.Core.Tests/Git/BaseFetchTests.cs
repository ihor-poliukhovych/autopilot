using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Process;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Tests.Git;

/// <summary>The base branch is fetched from the project's remote before triage and implement; a failure only warns.</summary>
public sealed class BaseFetchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ap-fetch-" + Guid.NewGuid().ToString("N")[..8]);

    public BaseFetchTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (Exception)
        {
            // Best effort cleanup of a temp folder.
        }
    }

    private static async Task<string> GitAsync(string dir, params string[] args)
    {
        var result = await GitClient.RunAsync(dir, args);
        Assert.True(result.Succeeded, $"git {string.Join(' ', args)}: {result.StandardError}");
        return result.StandardOutput.Trim();
    }

    private async Task<string> CommitAsync(string repo, string name)
    {
        File.WriteAllText(Path.Combine(repo, name + ".txt"), "x\n");
        await GitAsync(repo, "add", "--all");
        await GitAsync(repo, "commit", "-q", "-m", name);
        return await GitAsync(repo, "rev-parse", "HEAD");
    }

    private static async Task ConfigureAsync(string repo)
    {
        await GitAsync(repo, "config", "--local", "user.name", "t");
        await GitAsync(repo, "config", "--local", "user.email", "t@example.com");
        await GitAsync(repo, "config", "--local", "commit.gpgsign", "false");
    }

    private sealed record Call(string Remote, string Branch);

    private static Func<string, string, CancellationToken, Task<FetchResult>> Stub(List<Call> calls, FetchResult? result = null) =>
        (remote, branch, _) =>
        {
            calls.Add(new Call(remote, branch));
            return Task.FromResult(result ?? new FetchResult(true, string.Empty));
        };

    [Fact]
    public void Fetch_before_run_is_on_by_default()
    {
        Assert.True(new AutopilotConfig().FetchBeforeRun);
    }

    [Fact]
    public async Task The_fetch_gets_the_project_remote_and_the_base_branch()
    {
        var calls = new List<Call>();
        var config = new AutopilotConfig { Remote = "upstream", BaseBranch = "develop" };

        var warning = await BaseFetch.RunAsync(config, new GitClient(_root), Stub(calls), CancellationToken.None);

        Assert.Null(warning);
        Assert.Equal([new Call("upstream", "develop")], calls);
    }

    [Fact]
    public async Task The_fetch_is_skipped_when_it_is_turned_off()
    {
        var calls = new List<Call>();

        var warning = await BaseFetch.RunAsync(new AutopilotConfig { FetchBeforeRun = false }, new GitClient(_root), Stub(calls), CancellationToken.None);

        Assert.Null(warning);
        Assert.Empty(calls);
    }

    [Fact]
    public async Task A_failed_or_throwing_fetch_returns_a_warning_naming_the_remote()
    {
        var config = new AutopilotConfig { Remote = "upstream" };

        var failed = await BaseFetch.RunAsync(config, new GitClient(_root), Stub([], new FetchResult(false, "no route")), CancellationToken.None);
        var thrown = await BaseFetch.RunAsync(config, new GitClient(_root), (_, _, _) => throw new InvalidOperationException("boom"), CancellationToken.None);

        Assert.NotNull(failed);
        Assert.Contains("main from upstream", failed, StringComparison.Ordinal);
        Assert.Contains("no route", failed, StringComparison.Ordinal);
        Assert.Contains("boom", thrown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_local_bare_remote_is_fetched_and_moves_the_remote_tracking_branch()
    {
        var work = Path.Combine(_root, "work");
        var bare = Path.Combine(_root, "remote.git");
        var clone = Path.Combine(_root, "clone");
        Directory.CreateDirectory(work);
        await GitAsync(work, "init", "-q", "-b", "main");
        await ConfigureAsync(work);
        await CommitAsync(work, "c0");
        await GitAsync(_root, "clone", "-q", "--bare", work, bare);
        await GitAsync(_root, "clone", "-q", "-o", "upstream", bare, clone);
        var newest = await CommitAsync(work, "c1");
        await GitAsync(work, "push", "-q", bare, "main");

        var git = new GitClient(clone);
        var result = await git.FetchBranchAsync("upstream", "main");

        Assert.True(result.Succeeded, result.Message);
        Assert.Equal(newest, await GitAsync(clone, "rev-parse", "refs/remotes/upstream/main"));
        var resolution = await git.ResolveBaseAsync("main", "upstream");
        Assert.Equal(newest, resolution!.Branch.Commit);
        Assert.Equal(1, resolution.Behind);
    }

    [Fact]
    public async Task A_fetch_from_a_missing_remote_fails_without_throwing()
    {
        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repo);
        await GitAsync(repo, "init", "-q", "-b", "main");

        var result = await new GitClient(repo).FetchBranchAsync("nowhere", "main");

        Assert.False(result.Succeeded);
        Assert.NotEmpty(result.Message);
    }

    private sealed class Agent : IAgentRunner
    {
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct) =>
            Task.FromResult(new AgentRunResult(true, "done",
                JsonSerializer.SerializeToElement(new { label = "agent-ready", reason = "ok", acceptanceCriteria = new[] { "A" }, risk = "low" }),
                1, TokenUsage.Zero, TimeSpan.FromSeconds(1), "m", null));
    }

    private sealed class FakeFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            Task.FromResult(new GateInput([], new TestFacts(true, true, 1, 2, 0, "log"), evidence));
    }

    private async Task<(AutopilotPipeline Pipeline, StringWriter Log)> PipelineAsync(AutopilotConfig config, List<Call> calls, FetchResult result)
    {
        var repo = Path.Combine(_root, "project");
        Directory.CreateDirectory(Path.Combine(repo, ".autopilot", "tasks"));
        await GitAsync(repo, "init", "-q", "-b", "main");
        await ConfigureAsync(repo);
        File.WriteAllText(Path.Combine(repo, ".gitignore"), ".autopilot/out/\n");
        File.WriteAllText(Path.Combine(repo, ".autopilot", "tasks", "001-a.md"), "# A\nDo A.\n");
        await CommitAsync(repo, "initial");
        var log = new StringWriter();
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo,
            Config = config,
            WorkItems = new LocalWorkItemSource(repo),
            Runner = new Agent(),
            Publisher = new LocalPublisher(repo),
            Git = new GitClient(repo),
            Facts = new FakeFacts(),
            WorktreeRoot = Path.Combine(_root, "wt"),
            Log = log,
            FetchBase = Stub(calls, result),
        });
        return (pipeline, log);
    }

    [Fact]
    public async Task Triage_fetches_first_and_a_failed_fetch_is_a_warning_in_the_log_not_a_stop()
    {
        var calls = new List<Call>();
        var (pipeline, log) = await PipelineAsync(new AutopilotConfig { Remote = "upstream", WritablePaths = ["src/**"] }, calls, new FetchResult(false, "unreachable"));

        var results = await pipeline.TriageAsync("001", CancellationToken.None);

        Assert.Equal(new Call("upstream", "main"), Assert.Single(calls));
        Assert.Contains("Warning: could not fetch main from upstream (unreachable)", log.ToString(), StringComparison.Ordinal);
        var item = Assert.Single(results);
        Assert.Null(item.Error);
        Assert.NotNull(item.Triage);
    }

    [Fact]
    public async Task Triage_does_not_fetch_when_it_is_turned_off()
    {
        var calls = new List<Call>();
        var (pipeline, log) = await PipelineAsync(new AutopilotConfig { FetchBeforeRun = false, WritablePaths = ["src/**"] }, calls, new FetchResult(false, "unreachable"));

        await pipeline.TriageAsync("001", CancellationToken.None);

        Assert.Empty(calls);
        Assert.DoesNotContain("could not fetch", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Implement_fetches_the_base_before_it_resolves_it()
    {
        var calls = new List<Call>();
        var (pipeline, _) = await PipelineAsync(new AutopilotConfig { Remote = "upstream", WritablePaths = ["src/**"] }, calls, new FetchResult(true, string.Empty));
        await pipeline.TriageAsync("001", CancellationToken.None);
        calls.Clear();

        // The agent answers with a triage object, so the implementer result is invalid and the run fails; only the fetch matters here.
        await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.Equal(new Call("upstream", "main"), Assert.Single(calls));
    }
}
