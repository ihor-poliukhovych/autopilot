using Autopilot.Cli.Commands;
using Autopilot.Core.Config;

namespace Autopilot.Cli.Tests;

/// <summary>A local base branch that is behind origin/&lt;base&gt; is reported and never changed; origin is used when the local branch has no commit of its own.</summary>
public sealed class StaleBaseTests
{
    /// <summary>A repo whose origin/main is <paramref name="ahead"/> commits ahead of the local main.</summary>
    private static async Task<TestRepo> RepoAsync(int? ahead)
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n", ["src/App.cs"] = "class App { }\n" });
        if (ahead is { } n)
        {
            for (var i = 1; i <= n; i++)
            {
                File.WriteAllText(Path.Combine(repo.Root, "src", $"F{i}.cs"), $"class F{i} {{ }}\n");
                await repo.GitAsync("add", "--all");
                await repo.GitAsync("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-m", $"c{i}");
            }

            await repo.GitAsync("update-ref", "refs/remotes/origin/main", "HEAD");
            if (n > 0)
            {
                await repo.GitAsync("reset", "--hard", $"HEAD~{n}");
            }
        }

        ConfigLoader.Save(new AutopilotConfig { WritablePaths = ["src/**"] }, repo.Root);
        Directory.CreateDirectory(Path.Combine(repo.Root, ".autopilot", "tasks"));
        return repo;
    }

    private static Task<IReadOnlyList<CheckResult>> DoctorAsync(TestRepo repo) =>
        DoctorCommand.RunChecksAsync(repo.Root, new DoctorOptions { SkipBuild = true, CheckTools = false, WorktreeRoot = repo.WorktreeRoot },
            TextWriter.Null, CancellationToken.None);

    [Fact]
    public async Task Behind_count_is_the_number_of_origin_commits_the_local_branch_lacks()
    {
        using var repo = await RepoAsync(3);
        Assert.Equal(3, await repo.Git.GetCommitsBehindOriginAsync("main"));
    }

    [Fact]
    public async Task Behind_count_is_zero_when_up_to_date_and_null_without_a_remote_ref_or_branch()
    {
        using (var upToDate = await RepoAsync(0))
        {
            Assert.Equal(0, await upToDate.Git.GetCommitsBehindOriginAsync("main"));
        }

        using var noRemote = await RepoAsync(null);
        Assert.Null(await noRemote.Git.GetCommitsBehindOriginAsync("main"));
        Assert.Null(await noRemote.Git.GetCommitsBehindOriginAsync("no-such-branch"));
        Assert.Null(await noRemote.Git.GetCommitsBehindOriginAsync(""));
    }

    [Fact]
    public async Task Doctor_uses_origin_and_says_so_when_the_local_base_is_only_behind()
    {
        using var repo = await RepoAsync(2);
        var localCommit = await repo.Git.GetCommitAsync("main");
        var originCommit = await repo.Git.GetCommitAsync("origin/main");

        var results = await DoctorAsync(repo);

        var warn = results.Single(r => r.Name == "base freshness");
        Assert.Equal(CheckStatus.Warn, warn.Status);
        Assert.Contains("main is 2 commits behind origin/main", warn.Detail);
        Assert.Contains("use origin/main (" + originCommit[..12], warn.Detail);
        Assert.DoesNotContain("git branch -f", warn.Fix);
        Assert.Contains(originCommit[..12], results.Single(r => r.Name == "base branch").Detail);
        Assert.Equal(CheckStatus.Ok, results.Single(r => r.Name == "base branch").Status);
        Assert.DoesNotContain(results, r => r.Status == CheckStatus.Fail);
        Assert.Equal(localCommit, await repo.Git.GetCommitAsync("main")); // nothing was changed
    }

    [Fact]
    public async Task Doctor_names_the_configured_remote_in_the_behind_warning()
    {
        using var repo = await RepoAsync(2);
        await repo.GitAsync("update-ref", "refs/remotes/upstream/main", "refs/remotes/origin/main");
        await repo.GitAsync("update-ref", "-d", "refs/remotes/origin/main");
        ConfigLoader.Save(new AutopilotConfig { Remote = "upstream", WritablePaths = ["src/**"] }, repo.Root);

        var results = await DoctorAsync(repo);

        var warn = results.Single(r => r.Name == "base freshness");
        Assert.Equal(CheckStatus.Warn, warn.Status);
        Assert.Contains("main is 2 commits behind upstream/main", warn.Detail);
        Assert.DoesNotContain("origin/", warn.Detail);
        Assert.Contains("from upstream/main", results.Single(r => r.Name == "base branch").Detail);
    }

    [Fact]
    public async Task A_new_integration_branch_starts_from_origin_when_the_local_base_is_only_behind()
    {
        // A group run cut its integration branch from a local main 25 merges behind origin/main, so every task of the
        // group was built on old code and triage could not find files that were already merged.
        using var repo = await RepoAsync(2);
        var origin = await repo.Git.GetCommitAsync("origin/main");
        var local = await repo.Git.GetCommitAsync("main");
        var config = new AutopilotConfig { Pool = new PoolConfig { Integration = new IntegrationConfig { Enabled = true, Branch = "integration/x" } } };
        var integration = new Autopilot.Core.Pool.IntegrationService(
            new Autopilot.Core.Workspace.Workspace(Path.Combine(repo.Root, ".autopilot", "ws")), "demo", repo.Git, config, repo.WorktreeRoot);

        var branch = await integration.EnsureBranchAsync(DateTimeOffset.UtcNow, CancellationToken.None, "integration/x-group-7");

        Assert.Equal(origin, await repo.Git.GetCommitAsync(branch!));
        Assert.Equal(local, await repo.Git.GetCommitAsync("main")); // the local branch is not changed
    }

    [Fact]
    public async Task The_base_is_origin_only_when_the_local_branch_has_no_commit_of_its_own()
    {
        using var repo = await RepoAsync(2);
        var origin = await repo.Git.GetCommitAsync("origin/main");

        var behind = await repo.Git.ResolveBaseAsync("main");
        Assert.True(behind!.UsesOrigin);
        Assert.Equal(origin, behind.Branch.Commit);
        Assert.Equal("origin/main", behind.Branch.ShortRef);

        File.WriteAllText(Path.Combine(repo.Root, "src", "Local.cs"), "class Local { }");
        await repo.GitAsync("add", "--all");
        await repo.GitAsync("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-m", "local work");
        var diverged = await repo.Git.ResolveBaseAsync("main");
        Assert.False(diverged!.UsesOrigin);
        Assert.True(diverged.StaleLocal);
        Assert.Equal(await repo.Git.GetCommitAsync("main"), diverged.Branch.Commit);
        Assert.Contains("1 commit(s) of its own", diverged.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_build_on_a_stale_local_base_names_the_stale_base_first()
    {
        using var repo = await RepoAsync(1);
        File.WriteAllText(Path.Combine(repo.Root, "src", "Local.cs"), "class Local { }");
        await repo.GitAsync("add", "--all");
        await repo.GitAsync("-c", "user.name=t", "-c", "user.email=t@t", "commit", "-m", "local work");
        ConfigLoader.Save(new AutopilotConfig { WritablePaths = ["src/**"], Commands = new CommandsConfig { Build = "exit 1", Test = "echo tested" } }, repo.Root);

        var results = await DoctorCommand.RunChecksAsync(repo.Root, new DoctorOptions { CheckTools = false, WorktreeRoot = repo.WorktreeRoot }, TextWriter.Null, CancellationToken.None);

        var build = results.Single(r => r.Name == "build command");
        Assert.Equal(CheckStatus.Fail, build.Status);
        Assert.StartsWith("Likely cause: the local main", build.Detail, StringComparison.Ordinal);
        Assert.Contains("1 commits behind origin/main", build.Detail, StringComparison.Ordinal);
        Assert.StartsWith("Push the local commits or merge origin/main", build.Fix, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Doctor_has_no_freshness_warning_when_up_to_date_or_without_a_remote()
    {
        using (var upToDate = await RepoAsync(0))
        {
            Assert.DoesNotContain(await DoctorAsync(upToDate), r => r.Name == "base freshness");
        }

        using var noRemote = await RepoAsync(null);
        var results = await DoctorAsync(noRemote);
        Assert.DoesNotContain(results, r => r.Name == "base freshness");
        Assert.DoesNotContain(results, r => r.Status == CheckStatus.Fail);
    }
}
