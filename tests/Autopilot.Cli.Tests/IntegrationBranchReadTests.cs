using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;

namespace Autopilot.Cli.Tests;

[Trait("Category", "E2E")]
public sealed class IntegrationBranchReadTests
{
    private const string Branch = "integration/test";
    private const string OnlyOnIntegration = "src/Tree.cs";

    private sealed class NoFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static async Task<TestRepo> CreateRepoAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            ["README.md"] = "hello\n",
        });
        repo.Write(".autopilot/tasks/001-ui.md", "# Tree list UI\nShow the tree.\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("-c", "user.name=t", "-c", "user.email=t@t", "commit", "--quiet", "-m", "task");
        await repo.GitAsync("checkout", "--quiet", "-b", Branch);
        repo.Write(OnlyOnIntegration, "class Tree { }\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("-c", "user.name=t", "-c", "user.email=t@t", "commit", "--quiet", "-m", "tree endpoint");
        await repo.GitAsync("checkout", "--quiet", "main");
        return repo;
    }

    private static FakeAgentRunner Recording(List<(string Dir, bool HasFile)> seen) => new((request, _) =>
    {
        seen.Add((request.WorkingDirectory, File.Exists(Path.Combine(request.WorkingDirectory, "src", "Tree.cs"))));
        return request.OutputJsonSchema is not null && request.Prompt.Contains("Question", StringComparison.Ordinal)
            ? FakeAgentRunner.Answer(new { decide = true, option = (int?)null, answer = "ok", reason = "r", category = "other", reversible = true })
            : FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "x" }, risk = "low" });
    });

    private static AutopilotPipeline Pipeline(TestRepo repo, IAgentRunner runner, string baseBranch) => new(new AutopilotPipelineOptions
    {
        ProjectRoot = repo.Root,
        Config = new AutopilotConfig
        {
            BaseBranch = baseBranch,
            Commands = new CommandsConfig { Build = "echo build", Test = "echo test" },
            WritablePaths = ["src/**", "tests/**"],
        },
        WorkItems = new LocalWorkItemSource(repo.Root),
        Runner = runner,
        Publisher = new LocalPublisher(repo.Root),
        Git = repo.Git,
        Facts = new NoFacts(),
        WorktreeRoot = repo.WorktreeRoot,
    });

    [Fact]
    public async Task Triage_with_the_integration_branch_as_base_sees_a_file_the_main_branch_lacks()
    {
        using var repo = await CreateRepoAsync();
        var seen = new List<(string Dir, bool HasFile)>();

        var result = Assert.Single(await Pipeline(repo, Recording(seen), Branch).TriageAsync("001", CancellationToken.None));

        Assert.True(result.Succeeded, result.Error);
        Assert.True(Assert.Single(seen).HasFile);
    }

    [Fact]
    public async Task Triage_with_main_as_base_does_not_see_the_integration_file()
    {
        using var repo = await CreateRepoAsync();
        var seen = new List<(string Dir, bool HasFile)>();

        var result = Assert.Single(await Pipeline(repo, Recording(seen), "main").TriageAsync("001", CancellationToken.None));

        Assert.True(result.Succeeded, result.Error);
        Assert.False(Assert.Single(seen).HasFile);
    }

    [Fact]
    public async Task Triage_after_a_merge_into_the_integration_branch_sees_the_merged_file_and_context()
    {
        using var repo = await CreateRepoAsync();
        var seen = new List<(string Dir, bool HasFile)>();
        var prompts = new List<string>();
        var runner = new FakeAgentRunner((request, _) =>
        {
            prompts.Add(request.Prompt);
            seen.Add((request.WorkingDirectory, File.Exists(Path.Combine(request.WorkingDirectory, "src", "Merged.cs"))));
            return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "x" }, risk = "low" });
        });
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = new AutopilotConfig
            {
                BaseBranch = Branch,
                Commands = new CommandsConfig { Build = "echo build", Test = "echo test" },
                WritablePaths = ["src/**", "tests/**"],
                Context = ["README.md"],
            },
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = new NoFacts(),
            WorktreeRoot = repo.WorktreeRoot,
        });

        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);
        Assert.False(seen[0].HasFile);

        // A task is merged into the integration branch after the first triage ran.
        await repo.GitAsync("checkout", "--quiet", Branch);
        repo.Write("src/Merged.cs", "class Merged { }\n");
        repo.Write("README.md", "hello from the merged task\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "--quiet", "-m", "merge task 414");
        await repo.GitAsync("checkout", "--quiet", "main");

        Assert.True(Assert.Single(await pipeline.TriageAsync("001", CancellationToken.None)).Succeeded);
        Assert.Equal(2, seen.Count);
        Assert.True(seen[1].HasFile);
        Assert.Contains("hello from the merged task", prompts[1], StringComparison.Ordinal);
        Assert.DoesNotContain("hello from the merged task", prompts[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_stored_needs_human_triage_is_not_current_once_the_integration_branch_moved()
    {
        using var repo = await CreateRepoAsync();
        var needsHuman = true;
        var runner = new FakeAgentRunner((_, _) => needsHuman
            ? FakeAgentRunner.Answer(new { label = "needs-human", reason = "src/Merged.cs does not exist.", acceptanceCriteria = Array.Empty<string>(), risk = "low" })
            : FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "x" }, risk = "low" }));
        var pipeline = Pipeline(repo, runner, Branch);
        var store = new TriageStore(repo.Root);
        using var workspaceFolder = new TempFolder();
        var state = new PoolStateStore(new Autopilot.Core.Workspace.Workspace(workspaceFolder.Path), "demo");
        var tasks = new PipelinePoolTasks(pipeline, new LocalWorkItemSource(repo.Root), store, null, repo.Git,
            new AutopilotConfig { BaseBranch = Branch }, null, state);

        Assert.Equal(PoolTriageState.NeedsHuman, (await tasks.RetriageAsync("001", CancellationToken.None)).State);
        Assert.Equal(PoolTriageState.NeedsHuman, (await tasks.TriageStateAsync("001", CancellationToken.None)).State);
        Assert.Empty(state.Notes("001")); // the first triage has no earlier result to explain

        await repo.GitAsync("checkout", "--quiet", Branch);
        repo.Write("src/Merged.cs", "class Merged { }\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "--quiet", "-m", "merge task 414");
        await repo.GitAsync("checkout", "--quiet", "main");

        // ADR 0212: a moved branch alone keeps the stored needs-human triage; it waits for a person.
        var moved = await tasks.TriageStateAsync("001", CancellationToken.None);
        Assert.Equal(PoolTriageState.NeedsHuman, moved.State);
        Assert.Equal("src/Merged.cs does not exist.", moved.Detail);
        Assert.Null(moved.Why);

        // What still makes it stale (the old assertion, kept for this case): an edit of the task text.
        repo.Write(".autopilot/tasks/001-ui.md", "# Tree list UI\nShow the tree and sort it.\n");
        moved = await tasks.TriageStateAsync("001", CancellationToken.None);
        Assert.Equal(PoolTriageState.Missing, moved.State);
        repo.Write(".autopilot/tasks/001-ui.md", "# Tree list UI\nShow the tree.\n");

        needsHuman = false;
        var again = await tasks.RetriageAsync("001", CancellationToken.None);
        Assert.Equal(PoolTriageState.AgentReady, again.State);
        Assert.Equal(PoolTriageState.AgentReady, (await tasks.TriageStateAsync("001", CancellationToken.None)).State);

        // ADR 0212: the triage that ran again says why (the pool records it as a Retriage run event), and it is
        // not a task note, which agents read.
        Assert.Equal("a person or an answer asked for it", again.RetriageReason);
        Assert.Empty(state.Notes("001"));
    }

    // Trade-off, on purpose: a needs-human result is re-done after ANY integration move, not only when the new code
    // matters. A result stored before the base commit was kept (no .base file) is left alone, as it was before.
    [Fact]
    public async Task A_stored_needs_human_triage_without_a_base_commit_file_is_kept_after_the_integration_branch_moved()
    {
        using var repo = await CreateRepoAsync();
        var runner = new FakeAgentRunner((_, _) =>
            FakeAgentRunner.Answer(new { label = "needs-human", reason = "Needs a decision.", acceptanceCriteria = Array.Empty<string>(), risk = "low" }));
        var store = new TriageStore(repo.Root);
        var tasks = new PipelinePoolTasks(Pipeline(repo, runner, Branch), new LocalWorkItemSource(repo.Root), store, null, repo.Git,
            new AutopilotConfig { BaseBranch = Branch }, null);
        Assert.Equal(PoolTriageState.NeedsHuman, (await tasks.RetriageAsync("001", CancellationToken.None)).State);
        File.Delete(store.BasePath("001"));

        await repo.GitAsync("checkout", "--quiet", Branch);
        repo.Write("src/Merged.cs", "class Merged { }\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("commit", "--quiet", "-m", "merge task 414");
        await repo.GitAsync("checkout", "--quiet", "main");

        Assert.Equal(PoolTriageState.NeedsHuman, (await tasks.TriageStateAsync("001", CancellationToken.None)).State);
    }

    [Fact]
    public async Task A_dirty_leftover_triage_worktree_does_not_block_the_next_triage()
    {
        using var repo = await CreateRepoAsync();
        var seen = new List<(string Dir, bool HasFile)>();
        var leftover = Path.Combine(repo.WorktreeRoot, AutopilotPipeline.TriageWorktreeName + "-001");
        await repo.Git.AddDetachedWorktreeAsync(leftover, (await repo.Git.ResolveBranchAsync(Branch))!.Commit, CancellationToken.None);
        File.WriteAllText(Path.Combine(leftover, "dirty.txt"), "x");

        var result = Assert.Single(await Pipeline(repo, Recording(seen), Branch).TriageAsync("001", CancellationToken.None));

        Assert.True(result.Succeeded, result.Error);
        Assert.True(Assert.Single(seen).HasFile);
        Assert.False(Directory.Exists(leftover));
    }

    private static ClaudePoolMaster Master(TestRepo repo, FakeAgentRunner runner, string? branch, string runFolder) =>
        new(runner, new PoolMasterConfig(), repo.Root, runFolder, "", repo.Git, () => branch, repo.WorktreeRoot);

    private static readonly MasterQuestion Ask = new("001", "Tree list UI", "text", "Question?");

    [Fact]
    public async Task Master_runs_in_a_worktree_at_the_integration_branch_that_is_removed_afterwards()
    {
        using var repo = await CreateRepoAsync();
        using var runs = new TempFolder();
        var seen = new List<(string Dir, bool HasFile)>();
        var triageDir = Path.Combine(repo.WorktreeRoot, AutopilotPipeline.TriageWorktreeName);
        Directory.CreateDirectory(triageDir);

        var answer = await Master(repo, Recording(seen), Branch, runs.Path).DecideAsync(Ask, CancellationToken.None);

        Assert.True(answer.Decide);
        var (dir, hasFile) = Assert.Single(seen);
        Assert.True(hasFile);
        Assert.NotEqual(Path.GetFullPath(repo.Root), Path.GetFullPath(dir));
        Assert.StartsWith(Path.GetFullPath(repo.WorktreeRoot), Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ClaudePoolMaster.WorktreeNamePrefix, dir, StringComparison.Ordinal);
        Assert.False(Directory.Exists(dir));
        Assert.True(Directory.Exists(triageDir));
    }

    [Fact]
    public async Task The_done_check_of_the_master_reads_the_commit_the_proof_checks()
    {
        using var repo = await CreateRepoAsync();
        using var runs = new TempFolder();
        var seen = new List<(string Dir, bool HasFile)>();
        // The local base is only behind origin/<base>: the remote copy adds a file the local branch lacks.
        await repo.GitAsync("remote", "add", "origin", "https://example.invalid/shop.git");
        await repo.GitAsync("checkout", "--quiet", "-b", "remote-side", Branch);
        repo.Write("src/RemoteOnly.cs", "class RemoteOnly { }\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("-c", "user.name=t", "-c", "user.email=t@t", "commit", "--quiet", "-m", "remote only");
        var remoteCommit = await repo.Git.GetCommitAsync("remote-side");
        await repo.GitAsync("update-ref", "refs/remotes/origin/" + Branch, remoteCommit);
        await repo.GitAsync("checkout", "--quiet", "main");
        await repo.GitAsync("branch", "-D", "remote-side");
        var read = await new ParkEvidenceCollector(repo.Git, new AutopilotConfig { BaseBranch = Branch }, () => Branch, repo.WorktreeRoot)
            .ReadBaseAsync("001", CancellationToken.None);
        var question = new DoneQuestion("001", "Tree list UI", "text", "Done.", ["x"], read!.Commit, read.Ref);
        var runner = new FakeAgentRunner((request, _) =>
        {
            seen.Add((request.WorkingDirectory, File.Exists(Path.Combine(request.WorkingDirectory, "src", "RemoteOnly.cs"))));
            return FakeAgentRunner.Answer(new { criteria = Array.Empty<object>() });
        });

        // No integration branch: before, the done check read the project folder (main), which has no remote-only file.
        await Master(repo, runner, null, runs.Path).VerifyDoneAsync(question, CancellationToken.None);

        var (dir, hasFile) = Assert.Single(seen);
        Assert.True(hasFile);
        Assert.NotEqual(Path.GetFullPath(repo.Root), Path.GetFullPath(dir));
        Assert.Equal(remoteCommit, read.Commit);
        Assert.NotEqual((await repo.Git.ResolveBranchAsync(Branch))!.Commit, remoteCommit);
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public async Task Master_without_an_integration_branch_reads_the_project_folder()
    {
        using var repo = await CreateRepoAsync();
        using var runs = new TempFolder();
        var seen = new List<(string Dir, bool HasFile)>();

        await Master(repo, Recording(seen), null, runs.Path).DecideAsync(Ask, CancellationToken.None);

        var (dir, hasFile) = Assert.Single(seen);
        Assert.Equal(repo.Root, dir);
        Assert.False(hasFile);
        Assert.Empty(Directory.Exists(repo.WorktreeRoot) ? Directory.GetDirectories(repo.WorktreeRoot) : []);
    }

    private static FakeAgentRunner ResearchRecording(List<(string Dir, bool HasFile, bool HasUntracked)> seen) => new((request, _) =>
    {
        seen.Add((request.WorkingDirectory,
            File.Exists(Path.Combine(request.WorkingDirectory, "src", "Tree.cs")),
            File.Exists(Path.Combine(request.WorkingDirectory, "docs", "draft.md"))));
        return FakeAgentRunner.Answer(new { report = "Done.", unreadSources = Array.Empty<string>(), proposals = Array.Empty<object>() });
    });

    [Fact]
    public async Task Research_reads_the_integration_branch_in_its_own_worktree_without_untracked_files()
    {
        using var repo = await CreateRepoAsync();
        using var runs = new TempFolder();
        repo.Write("docs/draft.md", "untracked, only in the project folder\n");
        var seen = new List<(string Dir, bool HasFile, bool HasUntracked)>();
        var research = new Autopilot.Core.Research.ResearchRunner(ResearchRecording(seen), repo.Root,
            Path.Combine(runs.Path, "research"), Path.Combine(runs.Path, "runs"), null, repo.Git, () => Branch, repo.WorktreeRoot);

        await research.RunAsync("1", "Research it", "Question.", CancellationToken.None);

        var (dir, hasFile, hasUntracked) = Assert.Single(seen);
        Assert.True(hasFile);
        Assert.False(hasUntracked);
        Assert.Contains(Autopilot.Core.Research.ResearchRunner.WorktreeNamePrefix, dir, StringComparison.Ordinal);
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public async Task Triage_of_a_task_whose_branch_has_work_reads_that_branch_and_is_told_what_it_changed()
    {
        using var repo = await CreateRepoAsync();
        await repo.GitAsync("checkout", "--quiet", "-b", "autopilot/001");
        repo.Write("src/Done.cs", "class Done { }\n");
        await repo.GitAsync("add", "-A");
        await repo.GitAsync("-c", "user.name=t", "-c", "user.email=t@t", "commit", "--quiet", "-m", "earlier attempt");
        await repo.GitAsync("checkout", "--quiet", "main");
        var prompts = new List<string>();
        var sawDone = false;
        var runner = new FakeAgentRunner((request, _) =>
        {
            prompts.Add(request.Prompt);
            sawDone = File.Exists(Path.Combine(request.WorkingDirectory, "src", "Done.cs"));
            return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "x" }, risk = "low" });
        });

        var result = Assert.Single(await Pipeline(repo, runner, "main").TriageAsync("001", CancellationToken.None));

        Assert.True(result.Succeeded, result.Error);
        Assert.True(sawDone);
        Assert.Contains("## Work already on the task branch", prompts[0], StringComparison.Ordinal);
        Assert.Contains("- src/Done.cs", prompts[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Triage_of_a_task_whose_branch_has_no_own_commits_reads_the_base_without_the_branch_section()
    {
        using var repo = await CreateRepoAsync();
        await repo.GitAsync("branch", "autopilot/001", "main");
        var prompts = new List<string>();
        var runner = new FakeAgentRunner((request, _) =>
        {
            prompts.Add(request.Prompt);
            return FakeAgentRunner.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "x" }, risk = "low" });
        });

        var result = Assert.Single(await Pipeline(repo, runner, Branch).TriageAsync("001", CancellationToken.None));

        Assert.True(result.Succeeded, result.Error);
        Assert.DoesNotContain("Work already on the task branch", prompts[0], StringComparison.Ordinal);
    }
}
