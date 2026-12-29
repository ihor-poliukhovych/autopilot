using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Pool;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Cli.Tests;

/// <summary>Issue 706: after "pool integration new", a pool run on the same day starts a fresh branch under a free name.</summary>
[Trait("Category", "E2E")]
public sealed class IntegrationNewSameDayTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private static string Today => Now.ToLocalTime().ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);

    private IntegrationService Service(TestRepo repo, string? branch = null) =>
        new(new Ws(_temp.Combine("ws")), "demo", repo.Git,
            new AutopilotConfig
            {
                Commands = new CommandsConfig { Build = "echo build", Test = "echo test" },
                Pool = new PoolConfig { Integration = new IntegrationConfig { Branch = branch } },
            },
            repo.WorktreeRoot, (_, _) => Task.FromResult((true, string.Empty)));

    [Fact]
    public async Task A_run_that_continues_the_stored_branch_reuses_it()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo);
        var first = await service.EnsureBranchAsync(Now, default);

        Assert.Equal(first, await service.EnsureBranchAsync(Now, default));
        Assert.Equal($"integration/{Today}", first);
    }

    [Fact]
    public async Task After_new_the_same_day_starts_a_suffixed_branch_from_the_current_base()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo);
        var first = await service.EnsureBranchAsync(Now, default);
        repo.Write("later.txt", "x\n");
        await repo.Git.CommitAllAsync(repo.Root, "main moves");
        Assert.True(service.StartNew());

        var second = await service.EnsureBranchAsync(Now, default);

        Assert.Equal($"integration/{Today}-2", second);
        Assert.NotEqual(first, second);
        Assert.Equal(second, service.CurrentBranch());
        Assert.Equal(await repo.Git.GetCommitAsync("main"), await repo.Git.GetCommitAsync(second!));
        Assert.True(await repo.Git.BranchExistsAsync(first!));
    }

    [Fact]
    public async Task A_merge_in_a_running_pool_after_new_creates_the_branch_and_merges_into_it()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo);
        var first = await service.EnsureBranchAsync(Now, default);
        await repo.GitAsync("checkout", "-q", "-b", "autopilot/1", "main");
        repo.Write("one.txt", "one\n");
        await repo.Git.CommitAllAsync(repo.Root, "task 1");
        await repo.GitAsync("checkout", "-q", "main");
        Assert.True(service.StartNew());

        var merged = await service.MergeAsync("1", "autopilot/1", default);

        Assert.True(merged.Merged);
        var second = service.CurrentBranch();
        Assert.NotNull(second);
        Assert.NotEqual(first, second);
        Assert.Contains("one", await repo.GitAsync("show", $"{second}:one.txt"), StringComparison.Ordinal);
        Assert.Contains(second!, Assert.Single(merged.SwitchNotes!), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_new_takes_the_next_free_suffix()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo);
        await service.EnsureBranchAsync(Now, default);
        service.StartNew();
        await service.EnsureBranchAsync(Now, default);
        service.StartNew();

        Assert.Equal($"integration/{Today}-3", await service.EnsureBranchAsync(Now, default));
    }

    [Fact]
    public async Task A_name_taken_only_on_the_remote_is_skipped_too()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo);
        var first = await service.EnsureBranchAsync(Now, default);
        service.StartNew();
        await repo.GitAsync("update-ref", $"refs/remotes/origin/{first}-2", await repo.Git.GetCommitAsync("main"));

        Assert.Equal($"integration/{Today}-3", await service.EnsureBranchAsync(Now, default));
    }

    [Fact]
    public async Task A_fixed_configured_name_that_is_taken_after_new_gets_the_suffix()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo, "integration/night");
        await service.EnsureBranchAsync(Now, default);
        service.StartNew();

        Assert.Equal("integration/night-2", await service.EnsureBranchAsync(Now, default));
    }

    [Fact]
    public async Task Release_branches_get_the_suffix_after_new_as_well()
    {
        using var repo = await TestRepo.CreateAsync();
        await repo.GitAsync("branch", "release/1", "main");
        var service = new IntegrationService(new Ws(_temp.Combine("ws")), "demo", repo.Git,
            new AutopilotConfig { Commands = new CommandsConfig { Build = "echo b", Test = "echo t" } },
            repo.WorktreeRoot, null, "1.0", "release/1");
        var first = await service.EnsureBranchAsync(Now, default);
        service.StartNew();

        Assert.Equal(first + "-2", await service.EnsureBranchAsync(Now, default));
    }
}
