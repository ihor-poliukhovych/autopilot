using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Pool;
using Autopilot.Core.Process;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Cli.Tests;

/// <summary>The final merge is bound to the head commit the person reviewed; a commit after the review blocks it.</summary>
[Trait("Category", "E2E")]
public sealed class IntegrationMergeGuardTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string WorkspacePath => _temp.Combine("ws");

    private static AutopilotConfig Config() => new()
    {
        Commands = new CommandsConfig { Build = "echo build", Test = "echo test" },
        Pool = new PoolConfig { Integration = new IntegrationConfig { Branch = "integration/night", Verify = IntegrationVerifyModes.Always } },
    };

    private IntegrationService Service(TestRepo repo, bool draft = true) =>
        new(new Ws(WorkspacePath), "demo", repo.Git, Config() with { Publisher = new PublisherConfig { Draft = draft } }, repo.WorktreeRoot, (_, _) => Task.FromResult((true, string.Empty)));

    private static async Task TaskBranchAsync(TestRepo repo, string name, string file, string content)
    {
        await repo.GitAsync("checkout", "-q", "-b", name, "main");
        repo.Write(file, content);
        await repo.Git.CommitAllAsync(repo.Root, "task " + name);
        await repo.GitAsync("checkout", "-q", "main");
    }

    /// <summary>A fake git/gh: the PR head is the integration branch tip (as if pushed), and every call is recorded.</summary>
    private static Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> Fake(TestRepo repo, List<IReadOnlyList<string>> calls, int mergeExit = 0, bool draft = false, int readyExit = 0) =>
        async (file, args, _) =>
        {
            calls.Add([file, .. args]);
            if (file == "gh" && args[0] == "pr" && args[1] == "view" && args.Contains("isDraft"))
            {
                return new ProcessResult(0, draft ? "true\n" : "false\n", string.Empty, string.Empty, false, TimeSpan.Zero);
            }

            if (file == "gh" && args[0] == "pr" && args[1] == "ready")
            {
                return new ProcessResult(readyExit, string.Empty, readyExit == 0 ? string.Empty : "not allowed", string.Empty, false, TimeSpan.Zero);
            }
            if (file == "gh" && args[0] == "pr" && args[1] == "view")
            {
                var tip = (await repo.GitAsync("rev-parse", "refs/heads/integration/night")).Trim();
                return new ProcessResult(0, tip + "\n", string.Empty, string.Empty, false, TimeSpan.Zero);
            }

            if (file == "gh" && args[0] == "pr" && args[1] == "merge")
            {
                return new ProcessResult(mergeExit, string.Empty, mergeExit == 0 ? string.Empty : "head moved", string.Empty, false, TimeSpan.Zero);
            }

            return new ProcessResult(0, "https://example.test/pr/9\n", string.Empty, string.Empty, false, TimeSpan.Zero);
        };

    private static bool IsGhMerge(IReadOnlyList<string> call) => call.Count > 2 && call[0] == "gh" && call[1] == "pr" && call[2] == "merge";

    private async Task<(IntegrationService Service, List<IReadOnlyList<string>> Calls, Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> Run)> OpenedFinalPrAsync(TestRepo repo)
    {
        var service = Service(repo);
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        await TaskBranchAsync(repo, "autopilot/7", "src/seven.cs", "class Seven {}\n");
        Assert.True((await service.MergeAsync("7", "autopilot/7", default)).Merged);
        var calls = new List<IReadOnlyList<string>>();
        var run = Fake(repo, calls);
        await service.OpenFinalPrAsync(run, default);
        return (service, calls, run);
    }

    [Fact]
    public async Task Review_records_and_returns_the_current_head_of_the_integration_branch()
    {
        using var repo = await TestRepo.CreateAsync();
        var (service, _, run) = await OpenedFinalPrAsync(repo);
        Assert.Null(service.ReviewedHead());

        var sha = await service.RecordReviewAsync(run, default);

        Assert.Equal((await repo.GitAsync("rev-parse", "integration/night")).Trim(), sha);
        Assert.Equal(sha, service.ReviewedHead());
    }

    [Fact]
    public async Task Merge_without_a_recorded_review_is_refused_with_a_clear_message()
    {
        using var repo = await TestRepo.CreateAsync();
        var (service, calls, run) = await OpenedFinalPrAsync(repo);

        var result = await service.MergeFinalPrAsync(run, default);

        Assert.False(result.Merged);
        Assert.Contains("No reviewed commit is recorded", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(calls, IsGhMerge);
    }

    [Fact]
    public async Task A_commit_pushed_after_approval_blocks_the_merge_and_gh_merge_is_never_called()
    {
        using var repo = await TestRepo.CreateAsync();
        var (service, calls, run) = await OpenedFinalPrAsync(repo);
        var reviewed = await service.RecordReviewAsync(run, default);

        // The branch keeps growing after the person looked.
        await TaskBranchAsync(repo, "autopilot/8", "src/eight.cs", "class Eight {}\n");
        Assert.True((await service.MergeAsync("8", "autopilot/8", default)).Merged);
        Assert.NotEqual(reviewed, (await repo.GitAsync("rev-parse", "integration/night")).Trim());

        var result = await service.MergeFinalPrAsync(run, default);

        Assert.False(result.Merged);
        Assert.Contains("changed since you reviewed it", result.Message, StringComparison.Ordinal);
        Assert.Contains("Review the new commits again", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(calls, IsGhMerge);
    }

    [Fact]
    public async Task With_no_new_commit_gh_pr_merge_is_bound_to_the_recorded_sha()
    {
        using var repo = await TestRepo.CreateAsync();
        var (service, calls, run) = await OpenedFinalPrAsync(repo);
        var reviewed = await service.RecordReviewAsync(run, default);

        var result = await service.MergeFinalPrAsync(run, default);

        Assert.True(result.Merged, result.Message);
        var merge = Assert.Single(calls, IsGhMerge);
        Assert.Contains("https://example.test/pr/9", merge);
        var at = merge.ToList().IndexOf("--match-head-commit");
        Assert.True(at > 0, string.Join(' ', merge));
        Assert.Equal(reviewed, merge[at + 1]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_final_pr_is_a_draft_as_set_and_opening_it_never_readies_or_merges(bool draft)
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo, draft);
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        await TaskBranchAsync(repo, "autopilot/7", "src/seven.cs", "x\n");
        Assert.True((await service.MergeAsync("7", "autopilot/7", default)).Merged);
        var calls = new List<IReadOnlyList<string>>();

        await service.OpenFinalPrAsync(Fake(repo, calls), default);

        var create = calls.Single(c => c.Count > 2 && c[0] == "gh" && c[1] == "pr" && c[2] == "create");
        Assert.Equal(draft, create.Contains("--draft"));
        Assert.Equal(draft, service.Info().Draft);
        Assert.DoesNotContain(calls, c => IsGhReady(c) || IsGhMerge(c));
    }

    [Theory]
    [InlineData("src/seven.cs", "code: 1 person needed")]
    [InlineData("docs/seven.md", "docs: 0 people needed")]
    [InlineData("src/Billing/Seven.cs", "sensitive: 2 people needed, one from payments")]
    public async Task The_final_pr_body_names_the_approval_tier_of_the_diff_as_advice(string file, string expected)
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo);
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        await TaskBranchAsync(repo, "autopilot/7", file, "x\n");
        Assert.True((await service.MergeAsync("7", "autopilot/7", default)).Merged);
        var calls = new List<IReadOnlyList<string>>();

        await service.OpenFinalPrAsync(Fake(repo, calls), default);

        var create = calls.Single(c => c.Count > 2 && c[0] == "gh" && c[1] == "pr" && c[2] == "create");
        var body = create[create.ToList().IndexOf("--body") + 1];
        Assert.Contains("## Approval tier (advice only)", body, StringComparison.Ordinal);
        Assert.Contains(expected, body, StringComparison.Ordinal);
        Assert.Contains("A person still merges.", body, StringComparison.Ordinal);
        Assert.Contains("--draft", create);
    }

    private static bool IsGhReady(IReadOnlyList<string> call) => call.Count > 2 && call[0] == "gh" && call[1] == "pr" && call[2] == "ready";

    [Fact]
    public async Task Merging_a_draft_final_pr_at_the_reviewed_head_marks_it_ready_and_then_merges()
    {
        using var repo = await TestRepo.CreateAsync();
        var (service, _, _) = await OpenedFinalPrAsync(repo);
        var calls = new List<IReadOnlyList<string>>();
        var run = Fake(repo, calls, draft: true);
        await service.RecordReviewAsync(run, default);

        var result = await service.MergeFinalPrAsync(run, default);

        Assert.True(result.Merged, result.Message);
        var ready = calls.FindIndex(c => IsGhReady(c));
        var merge = calls.FindIndex(c => IsGhMerge(c));
        Assert.True(ready >= 0 && merge > ready, "gh pr ready must run before gh pr merge");
        Assert.Contains("--match-head-commit", calls[merge]);
    }

    [Fact]
    public async Task A_final_pr_that_is_already_ready_is_not_marked_ready_again()
    {
        using var repo = await TestRepo.CreateAsync();
        var (service, calls, run) = await OpenedFinalPrAsync(repo);
        await service.RecordReviewAsync(run, default);

        Assert.True((await service.MergeFinalPrAsync(run, default)).Merged);
        Assert.DoesNotContain(calls, IsGhReady);
    }

    [Fact]
    public async Task A_moved_head_is_refused_before_the_draft_is_marked_ready()
    {
        using var repo = await TestRepo.CreateAsync();
        var (service, _, _) = await OpenedFinalPrAsync(repo);
        var calls = new List<IReadOnlyList<string>>();
        var run = Fake(repo, calls, draft: true);
        await service.RecordReviewAsync(run, default);
        await TaskBranchAsync(repo, "autopilot/8", "src/eight.cs", "class Eight {}\n");
        Assert.True((await service.MergeAsync("8", "autopilot/8", default)).Merged);

        var result = await service.MergeFinalPrAsync(run, default);

        Assert.False(result.Merged);
        Assert.DoesNotContain(calls, IsGhReady);
        Assert.DoesNotContain(calls, IsGhMerge);
    }

    [Fact]
    public async Task When_gh_pr_ready_fails_the_message_tells_the_person_to_run_it_and_nothing_is_merged()
    {
        using var repo = await TestRepo.CreateAsync();
        var (service, _, _) = await OpenedFinalPrAsync(repo);
        var calls = new List<IReadOnlyList<string>>();
        var run = Fake(repo, calls, draft: true, readyExit: 1);
        await service.RecordReviewAsync(run, default);

        var result = await service.MergeFinalPrAsync(run, default);

        Assert.False(result.Merged);
        Assert.Contains("gh pr ready https://example.test/pr/9", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(calls, IsGhMerge);
    }

    [Fact]
    public async Task When_gh_refuses_because_the_head_moved_the_merge_is_reported_as_refused()
    {
        using var repo = await TestRepo.CreateAsync();
        var (service, _, run) = await OpenedFinalPrAsync(repo);
        await service.RecordReviewAsync(run, default);

        var result = await service.MergeFinalPrAsync(Fake(repo, [], mergeExit: 1), default);

        Assert.False(result.Merged);
        Assert.Contains("head moved", result.Message, StringComparison.Ordinal);
    }

    // ---------- command line ----------

    private async Task<(int Exit, string Out, string Err)> CliAsync(Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> run, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error) { DoctorChecksTools = false, IntegrationRun = run, IsProcessAlive = _ => true };
        var exit = await CliApp.RunAsync([.. args, "--workspace", WorkspacePath], context);
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task The_cli_review_prints_the_sha_and_merge_fails_after_a_new_commit()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n" });
        Assert.Equal(0, (await CliAsync(Fake(repo, []), "project", "add", "demo", "--repo", repo.Root)).Exit);
        var (service, calls, run) = await OpenedFinalPrAsync(repo);

        var review = await CliAsync(run, "pool", "integration", "review", "--project", "demo");
        Assert.True(review.Exit == 0, review.Err);
        var reviewed = (await repo.GitAsync("rev-parse", "integration/night")).Trim();
        Assert.Contains(reviewed, review.Out, StringComparison.Ordinal);
        Assert.Equal(reviewed, service.ReviewedHead());

        await TaskBranchAsync(repo, "autopilot/8", "src/eight.cs", "class Eight {}\n");
        Assert.True((await service.MergeAsync("8", "autopilot/8", default)).Merged);

        var merge = await CliAsync(run, "pool", "integration", "merge", "--project", "demo");
        Assert.NotEqual(0, merge.Exit);
        Assert.Contains("changed since you reviewed it", merge.Err, StringComparison.Ordinal);
        Assert.DoesNotContain(calls, IsGhMerge);
    }

    [Fact]
    public async Task The_cli_merge_succeeds_at_the_reviewed_commit()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n" });
        Assert.Equal(0, (await CliAsync(Fake(repo, []), "project", "add", "demo", "--repo", repo.Root)).Exit);
        var (_, calls, run) = await OpenedFinalPrAsync(repo);
        Assert.Equal(0, (await CliAsync(run, "pool", "integration", "review", "--project", "demo")).Exit);

        var merge = await CliAsync(run, "pool", "integration", "merge", "--project", "demo");

        Assert.True(merge.Exit == 0, merge.Err);
        Assert.Single(calls, IsGhMerge);
    }
}
