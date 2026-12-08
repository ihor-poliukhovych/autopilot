using Autopilot.Cli.Commands;
using Autopilot.Core.Config;
using Autopilot.Core.Pool;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Cli.Tests;

/// <summary>Task 872: a stored integration branch that is behind its base is reported, and "catch-up" merges the base into it.</summary>
[Trait("Category", "E2E")]
public sealed class IntegrationBehindBaseTests : IDisposable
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

    private IntegrationService Service(TestRepo repo, Func<string, CancellationToken, Task<(bool Ok, string Message)>>? verify = null) =>
        new(new Ws(WorkspacePath), "demo", repo.Git, Config(), repo.WorktreeRoot, verify ?? ((_, _) => Task.FromResult((true, string.Empty))));

    private static async Task CommitOnMainAsync(TestRepo repo, string file, string content)
    {
        repo.Write(file, content);
        await repo.Git.CommitAllAsync(repo.Root, "main " + file);
    }

    private static async Task TaskBranchAsync(TestRepo repo, string name, string file)
    {
        await repo.GitAsync("checkout", "-q", "-b", name, "main");
        repo.Write(file, "class T {}\n");
        await repo.Git.CommitAllAsync(repo.Root, "task " + name);
        await repo.GitAsync("checkout", "-q", "main");
    }

    [Fact]
    public async Task A_branch_that_holds_the_base_has_no_warning()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo);
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);

        Assert.Null(await service.StalenessAsync(default));
    }

    [Fact]
    public async Task A_branch_behind_its_base_says_how_many_commits_and_names_both_ways_out()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo);
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        await TaskBranchAsync(repo, "autopilot/7", "src/seven.cs");
        Assert.True((await service.MergeAsync("7", "autopilot/7", default)).Merged);
        await CommitOnMainAsync(repo, "other1.txt", "1\n");
        await CommitOnMainAsync(repo, "other2.txt", "2\n");

        var stale = await service.StalenessAsync(default);

        Assert.NotNull(stale);
        Assert.Equal(2, stale.Behind);
        Assert.False(stale.LeftOver);
        Assert.Contains("2 commit(s) behind main", stale.Message, StringComparison.Ordinal);
        Assert.Contains("pool integration catch-up", stale.Message, StringComparison.Ordinal);
        Assert.Contains("pool integration new", stale.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_branch_whose_tasks_all_reached_the_base_is_called_left_over()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo);
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        await TaskBranchAsync(repo, "autopilot/7", "src/seven.cs");
        Assert.True((await service.MergeAsync("7", "autopilot/7", default)).Merged);
        // The base takes the integration branch (the final PR), then moves on.
        await repo.GitAsync("merge", "-q", "--ff-only", "integration/night");
        await CommitOnMainAsync(repo, "other.txt", "1\n");

        var stale = await service.StalenessAsync(default);

        Assert.NotNull(stale);
        Assert.True(stale.LeftOver);
        Assert.Contains("left over from an earlier cycle", stale.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Doctor_warns_with_the_distance_and_both_commands()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo);
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        await CommitOnMainAsync(repo, "other.txt", "1\n");

        var check = await DoctorCommand.IntegrationBehindCheckAsync(Config(), repo.Git, "integration/night", [], default);

        Assert.NotNull(check);
        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.Contains("1 commit(s) behind main", check.Detail, StringComparison.Ordinal);
        Assert.Contains("catch-up", check.Fix, StringComparison.Ordinal);
        Assert.Contains("integration new", check.Fix, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Doctor_says_nothing_when_the_branch_is_current_or_integration_is_off()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo);
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        Assert.Null(await DoctorCommand.IntegrationBehindCheckAsync(Config(), repo.Git, "integration/night", [], default));

        await CommitOnMainAsync(repo, "other.txt", "1\n");
        Assert.Null(await DoctorCommand.IntegrationBehindCheckAsync(new AutopilotConfig { Pool = new PoolConfig { Integration = new IntegrationConfig { Enabled = false } } }, repo.Git, "integration/night", [], default));
    }

    [Fact]
    public async Task Catch_up_merges_the_base_into_the_branch()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo);
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        await CommitOnMainAsync(repo, "other.txt", "1\n");

        var result = await service.CatchUpAsync(default);

        Assert.True(result.Merged, result.Message);
        Assert.Null(await service.StalenessAsync(default));
        Assert.Equal("1", (await repo.GitAsync("show", "integration/night:other.txt")).Trim());
    }

    [Fact]
    public async Task Catch_up_leaves_the_branch_as_it_was_when_the_check_fails()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo, (_, _) => Task.FromResult((false, "error: broken")));
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        await CommitOnMainAsync(repo, "other.txt", "1\n");
        var before = (await repo.GitAsync("rev-parse", "integration/night")).Trim();

        var result = await service.CatchUpAsync(default);

        Assert.False(result.Merged);
        Assert.Equal(before, (await repo.GitAsync("rev-parse", "integration/night")).Trim());
    }

    [Fact]
    public async Task Catch_up_on_a_current_branch_changes_nothing()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo);
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        var before = (await repo.GitAsync("rev-parse", "integration/night")).Trim();

        var result = await service.CatchUpAsync(default);

        Assert.True(result.Merged);
        Assert.Contains("nothing to merge", result.Message, StringComparison.Ordinal);
        Assert.Equal(before, (await repo.GitAsync("rev-parse", "integration/night")).Trim());
    }

    [Fact]
    public async Task The_cli_catch_up_command_exists_and_reports_a_current_branch()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { [".gitignore"] = ".autopilot/out/\n" });
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error) { DoctorChecksTools = false, IsProcessAlive = _ => true };
        Assert.Equal(0, await CliApp.RunAsync(["project", "add", "demo", "--repo", repo.Root, "--workspace", WorkspacePath], context));
        await Service(repo).EnsureBranchAsync(DateTimeOffset.UtcNow, default);

        var exit = await CliApp.RunAsync(["pool", "integration", "catch-up", "--project", "demo", "--workspace", WorkspacePath], context);

        Assert.True(exit == 0, error.ToString());
        Assert.Contains("nothing to merge", output.ToString(), StringComparison.Ordinal);
    }
}
