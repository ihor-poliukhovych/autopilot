using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;

namespace Autopilot.Cli.Tests;

[Trait("Category", "E2E")]
public sealed class TriageReleaseBranchTests
{
    private const string Release = "release/1.0";

    private sealed class NoFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    // main lacks src/Earlier.cs; it exists only on release/1.0. Task 001 belongs to the release, task 002 to none.
    private static async Task<TestRepo> CreateRepoAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            ["README.md"] = "hello\n",
        });
        repo.Write(".autopilot/tasks/001-next.md", "# Next step\nlabels: release:1.0\n\nBuild on the earlier task.\n");
        repo.Write(".autopilot/tasks/002-other.md", "# Other\nSomething else.\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("-c", "user.name=t", "-c", "user.email=t@t", "commit", "--quiet", "-m", "tasks");
        await repo.GitAsync("checkout", "--quiet", "-b", Release);
        repo.Write("src/Earlier.cs", "class Earlier { }\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("-c", "user.name=t", "-c", "user.email=t@t", "commit", "--quiet", "-m", "earlier task");
        await repo.GitAsync("checkout", "--quiet", "main");
        return repo;
    }

    private static AutopilotPipeline Pipeline(TestRepo repo, List<bool> seen, List<string> fetched, TextWriter log) => new(new AutopilotPipelineOptions
    {
        ProjectRoot = repo.Root,
        Config = new AutopilotConfig
        {
            BaseBranch = "main",
            Commands = new CommandsConfig { Build = "echo build", Test = "echo test" },
            WritablePaths = ["src/**"],
            Releases = new ReleasesConfig { Items = [new ReleaseConfig { Name = "1.0", Branch = Release }] },
        },
        WorkItems = new LocalWorkItemSource(repo.Root),
        Runner = new FakeAgentRunner((request, _) =>
        {
            seen.Add(File.Exists(Path.Combine(request.WorkingDirectory, "src", "Earlier.cs")));
            return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "x" }, risk = "low" });
        }),
        Publisher = new LocalPublisher(repo.Root),
        Git = repo.Git,
        Facts = new NoFacts(),
        WorktreeRoot = repo.WorktreeRoot,
        ReadTaskRelease = true,
        FetchBase = (_, branch, _) =>
        {
            fetched.Add(branch);
            return Task.FromResult(new Autopilot.Core.Git.FetchResult(true, string.Empty));
        },
        Log = log,
    });

    [Fact]
    public async Task A_task_of_a_release_is_triaged_on_a_fetched_release_branch_and_names_it()
    {
        using var repo = await CreateRepoAsync();
        List<bool> seen = [];
        List<string> fetched = [];
        var log = new StringWriter();
        var commit = (await repo.Git.ResolveBranchAsync(Release))!.Commit;

        var result = Assert.Single(await Pipeline(repo, seen, fetched, log).TriageAsync("001", CancellationToken.None));

        Assert.True(result.Succeeded, result.Error);
        Assert.True(Assert.Single(seen));
        Assert.Equal([Release], fetched);
        var stored = await new TriageStore(repo.Root).LoadAsync("001", CancellationToken.None);
        Assert.Equal(Release, stored!.ReadBranch);
        Assert.Equal(commit, stored.ReadCommit);
        Assert.Contains($"001: triage reads {Release} at {commit[..12]}", log.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_agent_ready_answer_that_writes_under_a_risk_path_becomes_needs_human_and_names_the_path()
    {
        using var repo = await CreateRepoAsync();
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = new AutopilotConfig
            {
                BaseBranch = "main",
                Commands = new CommandsConfig { Build = "echo build", Test = "echo test" },
                WritablePaths = ["src/**"],
                RiskPaths = ["**/Migrations/**"],
            },
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = new FakeAgentRunner((_, _) => FakeAgentRunner.Answer(new
            {
                label = "agent-ready",
                reason = "A person answered: the agent writes the additive migration.",
                acceptanceCriteria = new[] { "x" },
                risk = "low",
                writePaths = new[] { "src/Data/Migrations/**", "src/Data/Model.cs" },
            })),
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = new NoFacts(),
            WorktreeRoot = repo.WorktreeRoot,
            Log = TextWriter.Null,
        });

        var result = Assert.Single(await pipeline.TriageAsync("002", CancellationToken.None));

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(TriageLabel.NeedsHuman, result.Triage!.Label);
        Assert.Contains("src/Data/Migrations/**", result.Triage.Reason, StringComparison.Ordinal);
        Assert.Contains("person must make that change", result.Triage.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_task_of_a_full_triage_is_read_on_its_own_branch()
    {
        using var repo = await CreateRepoAsync();
        List<bool> seen = [];
        List<string> fetched = [];

        var results = await Pipeline(repo, seen, fetched, TextWriter.Null).TriageAsync(null, CancellationToken.None);

        Assert.Equal([Release, "main"], results.Select(r => r.Triage!.ReadBranch));
        Assert.Equal([true, false], seen);
        Assert.Equal([Release, "main"], fetched);
    }
}
