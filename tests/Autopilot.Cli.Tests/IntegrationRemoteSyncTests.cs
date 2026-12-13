using Autopilot.Cli.Commands;
using Autopilot.Core.Config;
using Autopilot.Core.Pool;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Cli.Tests;

/// <summary>Task 916 (ADR 0124): the pool pushes the integration branch after each merge and never overwrites a remote copy that moved. Local bare repositories only.</summary>
[Trait("Category", "E2E")]
public sealed class IntegrationRemoteSyncTests : IDisposable
{
    private const string Branch = "integration/night";

    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private static AutopilotConfig Config() => new()
    {
        Commands = new CommandsConfig { Build = "echo build", Test = "echo test" },
        Pool = new PoolConfig { Integration = new IntegrationConfig { Branch = Branch, Verify = IntegrationVerifyModes.Always } },
    };

    private IntegrationService Service(TestRepo repo) =>
        new(new Ws(_temp.Combine("ws")), "demo", repo.Git, Config(), repo.WorktreeRoot, (_, _) => Task.FromResult((true, string.Empty)));

    private async Task<string> AddBareRemoteAsync(TestRepo repo)
    {
        var bare = _temp.Combine("remote.git");
        Directory.CreateDirectory(bare);
        await repo.GitAsync("init", "--bare", "-q", bare);
        await repo.GitAsync("remote", "add", "origin", bare);
        await repo.GitAsync("push", "-q", "origin", "main");
        return bare;
    }

    private static async Task TaskBranchAsync(TestRepo repo, string name, string file)
    {
        await repo.GitAsync("checkout", "-q", "-b", name, "main");
        repo.Write(file, "class T {}\n");
        await repo.Git.CommitAllAsync(repo.Root, "task " + name);
        await repo.GitAsync("checkout", "-q", "main");
    }

    private static async Task<string> RemoteTipAsync(TestRepo repo) =>
        (await repo.GitAsync("ls-remote", "origin", "refs/heads/" + Branch)).Split('\t')[0].Trim();

    private static async Task<string> LocalTipAsync(TestRepo repo) =>
        (await repo.GitAsync("rev-parse", "refs/heads/" + Branch)).Trim();

    // Someone else pushes a commit to the remote integration branch from a second clone.
    private async Task PushFromOtherCloneAsync(string bare, string file, string content)
    {
        var other = _temp.Combine("other");
        if (!Directory.Exists(other))
        {
            await Git(_temp.Combine("."), "clone", "-q", bare, other);
            await Git(other, "config", "user.name", "Someone");
            await Git(other, "config", "user.email", "someone@localhost");
        }

        await Git(other, "fetch", "-q", "origin");
        await Git(other, "checkout", "-q", "-B", Branch, "origin/" + Branch);
        File.WriteAllText(Path.Combine(other, file), content);
        await Git(other, "add", "-A");
        await Git(other, "commit", "-q", "-m", "someone " + file);
        await Git(other, "push", "-q", "origin", Branch);
    }

    private static async Task Git(string folder, params string[] args)
    {
        var result = await Autopilot.Core.Process.ProcessRunner.RunAsync("git", args, folder);
        Assert.True(result.Succeeded, result.Output);
    }

    [Fact]
    public async Task A_merge_leaves_the_remote_integration_branch_at_the_local_head()
    {
        using var repo = await TestRepo.CreateAsync();
        await AddBareRemoteAsync(repo);
        var service = Service(repo);
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        await TaskBranchAsync(repo, "autopilot/7", "src/seven.cs");

        var result = await service.MergeAsync("7", "autopilot/7", default);

        Assert.True(result.Merged, result.Message);
        Assert.Null(result.RemoteWarning);
        Assert.Contains("Pushed to origin/" + Branch, result.Message, StringComparison.Ordinal);
        Assert.Equal(await LocalTipAsync(repo), await RemoteTipAsync(repo));
    }

    [Fact]
    public async Task A_commit_pushed_by_someone_else_is_noticed_and_never_overwritten()
    {
        using var repo = await TestRepo.CreateAsync();
        var bare = await AddBareRemoteAsync(repo);
        var service = Service(repo);
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        await PushFromOtherCloneAsync(bare, "theirs.txt", "x\n");
        var theirs = await RemoteTipAsync(repo);
        await TaskBranchAsync(repo, "autopilot/8", "src/eight.cs");

        var result = await service.MergeAsync("8", "autopilot/8", default);

        Assert.True(result.Merged, result.Message);
        Assert.NotNull(result.RemoteWarning);
        Assert.Contains("Not pushed", result.Message, StringComparison.Ordinal);
        Assert.Contains("1 commit(s)", result.Message, StringComparison.Ordinal);
        Assert.Equal(theirs, await RemoteTipAsync(repo));
        var state = await service.RemoteStateAsync(default);
        Assert.NotNull(state);
        Assert.True(state.Diverged);
        Assert.Contains("8", state.LocalOnlyTasks);
    }

    [Fact]
    public async Task A_rejected_push_is_reported_and_the_next_merge_pushes_again()
    {
        using var repo = await TestRepo.CreateAsync();
        var bare = await AddBareRemoteAsync(repo);
        var service = Service(repo);
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        var hook = Path.Combine(bare, "hooks", "pre-receive");
        Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
        await File.WriteAllTextAsync(hook, "#!/bin/sh\necho refused-by-test >&2\nexit 1\n");
        if (!OperatingSystem.IsWindows())
        {
            // Git runs a hook only when it is executable; on Windows it runs it through sh anyway.
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        await TaskBranchAsync(repo, "autopilot/9", "src/nine.cs");
        await TaskBranchAsync(repo, "autopilot/10", "src/ten.cs");

        var rejected = await service.MergeAsync("9", "autopilot/9", default);

        Assert.True(rejected.Merged, rejected.Message);
        Assert.NotNull(rejected.RemoteWarning);
        Assert.Contains("Push to origin/" + Branch + " failed", rejected.Message, StringComparison.Ordinal);
        Assert.Contains("not on the remote", rejected.Message, StringComparison.Ordinal);

        File.Delete(hook);
        var retried = await service.MergeAsync("10", "autopilot/10", default);

        Assert.True(retried.Merged, retried.Message);
        Assert.Null(retried.RemoteWarning);
        Assert.Equal(await LocalTipAsync(repo), await RemoteTipAsync(repo));
    }

    [Fact]
    public async Task Without_a_remote_a_merge_says_nothing_about_pushing()
    {
        using var repo = await TestRepo.CreateAsync();
        var service = Service(repo);
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        await TaskBranchAsync(repo, "autopilot/7", "src/seven.cs");

        var result = await service.MergeAsync("7", "autopilot/7", default);

        Assert.True(result.Merged);
        Assert.Null(result.RemoteWarning);
        Assert.DoesNotContain("push", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(await service.RemoteStateAsync(default));
    }

    [Fact]
    public async Task Doctor_passes_when_equal_warns_when_ahead_and_fails_when_diverged()
    {
        using var repo = await TestRepo.CreateAsync();
        var bare = await AddBareRemoteAsync(repo);
        var service = Service(repo);
        await service.EnsureBranchAsync(DateTimeOffset.UtcNow, default);
        await TaskBranchAsync(repo, "autopilot/7", "src/seven.cs");
        Assert.True((await service.MergeAsync("7", "autopilot/7", default)).Merged);

        var equal = await DoctorCommand.IntegrationRemoteCheckAsync(Config(), repo.Git, Branch, service.Info().Merges, default);
        Assert.Equal(CheckStatus.Ok, equal!.Status);

        // A local commit that was not pushed: ahead.
        await repo.GitAsync("checkout", "-q", Branch);
        repo.Write("local.txt", "l\n");
        await repo.Git.CommitAllAsync(repo.Root, "local only");
        await repo.GitAsync("checkout", "-q", "main");
        var ahead = await DoctorCommand.IntegrationRemoteCheckAsync(Config(), repo.Git, Branch, service.Info().Merges, default);
        Assert.Equal(CheckStatus.Warn, ahead!.Status);
        Assert.Contains("1 commit(s) ahead", ahead.Detail, StringComparison.Ordinal);

        // The remote moves too (fetched): diverged.
        await PushFromOtherCloneAsync(bare, "theirs.txt", "x\n");
        await repo.GitAsync("fetch", "-q", "origin");
        var diverged = await DoctorCommand.IntegrationRemoteCheckAsync(Config(), repo.Git, Branch, service.Info().Merges, default);
        Assert.Equal(CheckStatus.Fail, diverged!.Status);
        Assert.Contains("diverged", diverged.Detail, StringComparison.Ordinal);
    }
}
