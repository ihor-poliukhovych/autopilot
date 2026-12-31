using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Gate.Detectors;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.PullRequests;

namespace Autopilot.Cli.Tests;

/// <summary>The files a change touches are the same for the gate, the auto-merge rules and the readers of the diff text, whatever git settings the owner has.</summary>
public sealed class ChangedPathsTests
{
    private static readonly AutoMergeOptions On = new(true, [], []);
    private static readonly ChangeRating Low = new(ChangeRating.Low, "small");

    private static async Task<(TestRepo Repo, string Base)> ChangedAsync(string path, string content, params string[] settings)
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["README.md"] = "hello\n", ["CLAUDE.md"] = "rules\n", [".github/workflows/ci.yml"] = "on: push\n" });
        for (var i = 0; i < settings.Length; i += 2)
        {
            await repo.GitAsync("config", settings[i], settings[i + 1]);
        }

        var from = await repo.Git.GetCommitAsync("main");
        repo.Write(path, content);
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "--quiet", "-m", "change");
        return (repo, from);
    }

    private static async Task<string?> WhyNotAsync(TestRepo repo, string from) =>
        AutoMergeRules.WhyNotRated(On, "1", await repo.Git.GetDiffAsync(from, "main"), AutoMergeRules.PathsOf(await repo.Git.GetChangesAsync(from, "main")), string.Empty, string.Empty, Low);

    [Theory]
    [InlineData(".github/workflows/ci.yml", "diff.noprefix", "true")]
    [InlineData("CLAUDE.md", "diff.noprefix", "true")]
    [InlineData("CLAUDE.md", "diff.srcPrefix", "old/", "diff.dstPrefix", "new/")]
    [InlineData(".github/workflows/ci.yml")]
    public async Task A_path_that_needs_a_person_keeps_auto_merge_off_whatever_the_owners_diff_settings_say(string path, params string[] settings)
    {
        var (repo, from) = await ChangedAsync(path, "changed\n", settings);
        using var _ = repo;

        Assert.Contains(path, await WhyNotAsync(repo, from), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_workflow_file_with_a_quote_in_its_name_needs_a_person()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // A file name cannot hold a quote there.
        }

        var (repo, from) = await ChangedAsync(".github/workflows/x\"y.yml", "on: push\n");
        using var _ = repo;

        Assert.Contains("x\"y.yml", await WhyNotAsync(repo, from), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_old_name_of_a_moved_file_counts()
    {
        var (repo, from) = await ChangedAsync("README.md", "hello again\n");
        using var _ = repo;
        Directory.CreateDirectory(Path.Combine(repo.Root, "docs"));
        await repo.GitAsync("mv", ".github/workflows/ci.yml", "docs/ci.yml");
        await repo.GitAsync("commit", "--quiet", "-m", "move");

        Assert.Contains(".github/workflows/ci.yml", await WhyNotAsync(repo, from), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData]
    [InlineData("diff.noprefix", "true")]
    public async Task A_low_risk_change_to_another_file_is_still_auto_merged(params string[] settings)
    {
        var (repo, from) = await ChangedAsync("README.md", "hello again\n", settings);
        using var _ = repo;

        Assert.Null(await WhyNotAsync(repo, from));
    }

    [Theory]
    [InlineData("diff.noprefix", "true")]
    [InlineData("diff.srcPrefix", "old/", "diff.dstPrefix", "new/")]
    public async Task The_diff_text_names_the_files_the_same_way_whatever_the_owners_diff_settings_say(params string[] settings)
    {
        var (repo, from) = await ChangedAsync("src/Keys.cs", "var key = \"AKIA" + "IOSFODNN7EXAMPLQ\";\n", settings);
        using var _ = repo;

        var whole = await repo.Git.GetDiffAsync(from, "main");
        Assert.Contains("diff --git a/src/Keys.cs b/src/Keys.cs", whole, StringComparison.Ordinal);
        Assert.Contains("+++ b/src/Keys.cs", await repo.Git.GetDiffAsync(from, "main", ["src/Keys.cs"]), StringComparison.Ordinal);
        Assert.Equal("src/Keys.cs", Assert.Single(SecurityDetectorGate.InputOf(whole).Files).Path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_moved_submodule_is_listed_whatever_the_settings_leave_out(bool fromGitmodules)
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["README.md"] = "hello\n" });
        var first = await repo.Git.GetCommitAsync("main");
        repo.Write(".gitmodules", "[submodule \"lib\"]\n\tpath = lib\n\turl = ./lib\n" + (fromGitmodules ? "\tignore = all\n" : string.Empty));
        await repo.GitAsync("add", ".gitmodules");
        await repo.GitAsync("update-index", "--add", "--cacheinfo", $"160000,{first},lib");
        await repo.GitAsync("commit", "--quiet", "-m", "add the submodule");
        var from = await repo.Git.GetCommitAsync("main");
        await repo.GitAsync("update-index", "--cacheinfo", $"160000,{from},lib");
        await repo.GitAsync("commit", "--quiet", "-m", "move the submodule");
        if (!fromGitmodules)
        {
            await repo.GitAsync("config", "diff.ignoreSubmodules", "all");
        }

        Assert.Equal(["lib"], AutoMergeRules.PathsOf(await repo.Git.GetChangesAsync(from, "main")));
        Assert.Contains("+++ b/lib", await repo.Git.GetDiffAsync(from, "main"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_local_replacement_of_a_commit_does_not_change_the_list()
    {
        var (repo, from) = await ChangedAsync("CLAUDE.md", "changed\n");
        using var _ = repo;
        await repo.GitAsync("replace", "main", from);

        Assert.Contains("CLAUDE.md", await WhyNotAsync(repo, from), StringComparison.Ordinal);
    }

    private sealed class Facts(TestRepo repo, Action? collected = null) : IGateFactsCollector
    {
        public async Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct)
        {
            var changes = await repo.Git.GetChangesAsync(baseCommit, headCommit, ct);
            collected?.Invoke();
            return new(changes, new TestFacts(true, true, 1, 2, 0, "fake log"), evidence);
        }
    }

    private sealed class Publisher(IPublisher inner) : IPublisher
    {
        public PublishRequest? Request { get; private set; }

        public Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct)
        {
            Request = request;
            return inner.PublishAsync(request, ct);
        }
    }

    [Fact]
    public async Task The_publisher_gets_the_files_the_gate_judged()
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        var publisher = new Publisher(new LocalPublisher(repo.Root));
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = PipelineTests.Config,
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = PipelineTests.ScriptedRunner(reviewerAsksForChanges: false),
            Publisher = publisher,
            Git = repo.Git,
            Facts = new Facts(repo),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
        });
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.True(result.Outcome == ImplementOutcome.Published, result.Message);
        Assert.Equal(["src/Calc.cs", "tests/CalcTests.cs"], publisher.Request!.ChangedPaths!.Order());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("src/Added.cs")]
    [InlineData("docs/adr/0002-mine.md")]
    [InlineData("a second parent")]
    [InlineData("a commit after the gate")]
    public async Task A_record_renumbered_after_the_gate_is_in_the_list_under_its_new_name(string? changed)
    {
        using var repo = await PipelineTests.CreateProjectAsync();
        if (changed is not null and not "a commit after the gate")
        {
            var hook = Path.Combine(repo.Root, ".git", "hooks", changed == "a second parent" ? "post-commit" : "pre-commit");
            Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
            File.WriteAllText(hook, changed == "a second parent"
                ? "#!/bin/sh\nif [ -f docs/adr/0002-mine.md ]; then git update-ref HEAD $(git commit-tree HEAD^{tree} -p HEAD~1 -p main -m x); fi\n"
                : $"#!/bin/sh\nif [ -f docs/adr/0002-mine.md ]; then echo x >> {changed}; git add {changed}; fi\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        var publisher = new Publisher(new LocalPublisher(repo.Root));
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = PipelineTests.Config with { WritablePaths = ["src/**", "docs/**"] },
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = new FakeAgentRunner((request, _) =>
            {
                switch (request.Role)
                {
                    case AgentRole.Triage:
                        return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "A record" }, risk = "low" });
                    case AgentRole.Implementer:
                        Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "docs", "adr"));
                        File.WriteAllText(Path.Combine(request.WorkingDirectory, "docs", "adr", "0001-mine.md"), "# 0001. Mine\n");
                        return FakeAgentRunner.Answer(new { summary = "Done.", testsThatProveIt = new[] { "none" }, doubts = Array.Empty<string>() });
                    default:
                        return FakeAgentRunner.Answer(new { verdict = "approve", findings = Array.Empty<string>() });
                }
            }),
            Publisher = publisher,
            Git = repo.Git,
            Facts = new Facts(repo, () =>
            {
                // Another task takes the number on the base branch while the gate builds.
                repo.Write("docs/adr/0001-theirs.md", "# 0001. Theirs\n");
                repo.GitAsync("add", "-A").GetAwaiter().GetResult();
                repo.GitAsync("commit", "--quiet", "-m", "other task").GetAwaiter().GetResult();
                if (changed == "a commit after the gate")
                {
                    string Git(params string[] args) => Autopilot.Core.Git.GitClient.RunAsync(repo.Root, args).GetAwaiter().GetResult().StandardOutput.Trim();
                    var branch = Git("for-each-ref", "--format=%(refname)", "refs/heads/autopilot");
                    var next = Git("-c", "user.name=t", "-c", "user.email=t@example.com", "commit-tree", branch + "^{tree}", "-p", branch, "-m", "late");
                    repo.GitAsync("update-ref", branch, next).GetAwaiter().GetResult();
                }
            }),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (_, _) => new GateDecision(GateOutcome.Passed, []),
        });
        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);

        var result = await pipeline.ImplementAsync("001", CancellationToken.None);

        Assert.True(result.Outcome == ImplementOutcome.Published, result.Message);
        Assert.Equal(await repo.Git.GetCommitAsync(result.BranchName!), publisher.Request!.HeadCommit);
        // Something the gate did not see: the list counts as not known, so the change is not auto-merged.
        Assert.Equal(changed is null ? ["docs/adr/0002-mine.md"] : null, publisher.Request.ChangedPaths);
    }
}
