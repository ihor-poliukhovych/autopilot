using Autopilot.Core.Git;
using Autopilot.Core.Process;

namespace Autopilot.Core.Tests.Git;

public sealed class GitClientLongPathsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ap-longpaths-" + Guid.NewGuid().ToString("N")[..8]);

    public GitClientLongPathsTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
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

    private static async Task<string?> ConfigAsync(string dir, params string[] args)
    {
        var result = await GitClient.RunAsync(dir, ["config", .. args]);
        return result.Succeeded ? result.StandardOutput.Trim() : null;
    }

    private async Task<GitClient> CreateRepoAsync()
    {
        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repo);
        await GitAsync(repo, "init", "-q", "-b", "main");
        await GitAsync(repo, "config", "--local", "core.longpaths", "false");
        await GitAsync(repo, "config", "--local", "user.name", "t");
        await GitAsync(repo, "config", "--local", "user.email", "t@example.com");
        await GitAsync(repo, "config", "--local", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a\n");
        await GitAsync(repo, "add", "--all");
        await GitAsync(repo, "commit", "-q", "-m", "init");
        return new GitClient(repo);
    }

    [Theory]
    [InlineData("new-branch")]
    [InlineData("on-branch")]
    [InlineData("branch")]
    [InlineData("detached")]
    public async Task Every_way_to_add_a_worktree_makes_its_parent_folder_private_outside_windows(string kind)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var git = await CreateRepoAsync();
        await GitAsync(git.RepositoryPath, "branch", "feature");
        var parent = Path.Combine(_root, "wts-" + kind);
        Directory.CreateDirectory(parent);
        File.SetUnixFileMode(parent, (UnixFileMode)0b111_101_101);
        var path = Path.Combine(parent, "wt");

        switch (kind)
        {
            case "new-branch":
                await git.AddWorktreeAsync(path, "autopilot/1", "main");
                break;
            case "on-branch":
                await git.AddWorktreeOnBranchAsync(path, "feature");
                break;
            case "branch":
                await git.AddBranchWorktreeAsync(path, "feature");
                break;
            default:
                await git.AddDetachedWorktreeAsync(path, "main");
                break;
        }

        Assert.Equal(Autopilot.Core.Workspace.PrivateFolder.OwnerOnly, File.GetUnixFileMode(parent));
    }

    [Fact]
    public async Task Windows_worktree_creation_sets_local_longpaths_and_never_touches_global()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var git = await CreateRepoAsync();
        var globalBefore = await ConfigAsync(_root, "--global", "--get-all", "core.longpaths");

        await git.AddWorktreeAsync(Path.Combine(_root, "wt"), "autopilot/1", "main");

        Assert.Equal("true", await ConfigAsync(git.RepositoryPath, "--local", "--get", "core.longpaths"));
        Assert.Equal(globalBefore, await ConfigAsync(_root, "--global", "--get-all", "core.longpaths"));
    }

    [Fact]
    public async Task Windows_git_add_all_succeeds_in_worktree_with_a_path_over_260_characters()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var git = await CreateRepoAsync();
        var worktree = Path.Combine(_root, "wt");
        await git.AddWorktreeAsync(worktree, "autopilot/2", "main");

        var deep = worktree;
        while (deep.Length < 300)
        {
            deep = Path.Combine(deep, new string('d', 40));
        }

        var longDir = @"\\?\" + deep;
        Directory.CreateDirectory(longDir);
        File.WriteAllText(Path.Combine(longDir, "file.txt"), "x");
        Assert.True(deep.Length > 260);

        var commit = await git.CommitAllAsync(worktree, "add deep file");

        Assert.NotNull(commit);
    }

    [Fact]
    public async Task EnsureLongPaths_on_windows_writes_local_config_and_is_idempotent()
    {
        var git = await CreateRepoAsync();
        var globalBefore = await ConfigAsync(_root, "--global", "--get-all", "core.longpaths");

        Assert.True(await git.EnsureLongPathsAsync(isWindows: true));
        Assert.True(await git.EnsureLongPathsAsync(isWindows: true));

        Assert.Equal("true", await ConfigAsync(git.RepositoryPath, "--local", "--get", "core.longpaths"));
        Assert.Equal(globalBefore, await ConfigAsync(_root, "--global", "--get-all", "core.longpaths"));
    }

    [Fact]
    public async Task EnsureLongPaths_reads_the_setting_once_per_client_and_a_new_client_reads_it_again()
    {
        var git = await CreateRepoAsync();
        Assert.True(await git.EnsureLongPathsAsync(isWindows: true));

        // Turned off by hand after the client saw it on: the same client does not start git to look again.
        await GitAsync(git.RepositoryPath, "config", "--local", "core.longpaths", "false");
        Assert.True(await git.EnsureLongPathsAsync(isWindows: true));
        Assert.Equal("false", await ConfigAsync(git.RepositoryPath, "--local", "--get", "core.longpaths"));

        Assert.True(await new GitClient(git.RepositoryPath).EnsureLongPathsAsync(isWindows: true));
        Assert.Equal("true", await ConfigAsync(git.RepositoryPath, "--local", "--get", "core.longpaths"));
    }

    // Bug #578: parallel pool runs wrote the setting on every worktree and raced for .git/config.lock.
    [Fact]
    public async Task EnsureLongPaths_does_not_write_when_the_setting_is_already_on_so_a_held_config_lock_does_not_fail_it()
    {
        var git = await CreateRepoAsync();
        await GitAsync(git.RepositoryPath, "config", "--local", "core.longpaths", "true");
        var lockFile = Path.Combine(git.RepositoryPath, ".git", "config.lock");
        File.WriteAllText(lockFile, string.Empty);

        Assert.True(await git.EnsureLongPathsAsync(isWindows: true));

        File.Delete(lockFile);
    }

    // Issue #1126: concurrent worktree adds on one repository failed on git's shared metadata.
    [Fact]
    public async Task Several_worktree_adds_at_the_same_time_all_succeed()
    {
        var git = await CreateRepoAsync();
        var adds = Enumerable.Range(0, 6).Select(i => i % 2 == 0
            ? git.AddDetachedWorktreeAsync(Path.Combine(_root, "wt", $"d{i}"), "main")
            : git.AddWorktreeAsync(Path.Combine(_root, "wt", $"b{i}"), $"autopilot/c{i}", "main"));

        await Task.WhenAll(adds);

        var listed = await GitAsync(git.RepositoryPath, "worktree", "list", "--porcelain");
        foreach (var name in new[] { "d0", "b1", "d2", "b3", "d4", "b5" })
        {
            Assert.Contains(name, listed);
        }
    }

    private static ProcessResult Failed(string error) => new(128, string.Empty, error, string.Empty, false, TimeSpan.Zero);

    [Fact]
    public async Task A_commondir_race_cleans_the_half_made_worktree_and_retries_once()
    {
        var repo = (await CreateRepoAsync()).RepositoryPath;
        var path = Path.Combine(_root, "wt", "raced");
        var entry = Path.Combine(repo, ".git", "worktrees", "raced");
        var attempts = new List<int>();
        var git = new GitClient(repo)
        {
            WorktreeAddIntercept = (_, attempt) =>
            {
                attempts.Add(attempt);
                if (attempt > 1)
                {
                    return null;
                }

                Directory.CreateDirectory(path);
                File.WriteAllText(Path.Combine(path, "half.txt"), "x");
                Directory.CreateDirectory(entry);
                return Failed("fatal: failed to read '" + entry + "/commondir': another process is writing it");
            },
        };

        await git.AddWorktreeAsync(path, "autopilot/raced", "main");

        Assert.Equal([1, 2], attempts);
        Assert.False(File.Exists(Path.Combine(path, "half.txt")));
        Assert.Contains("raced", await GitAsync(repo, "worktree", "list"));
        Assert.Contains("gitdir", string.Join(' ', Directory.GetFiles(entry).Select(Path.GetFileName)));
    }

    [Fact]
    public async Task Another_failure_or_a_second_failure_throws_with_gits_error_text()
    {
        var repo = (await CreateRepoAsync()).RepositoryPath;
        var calls = 0;
        var other = new GitClient(repo) { WorktreeAddIntercept = (_, _) => { calls++; return Failed("fatal: invalid reference: nope"); } };
        var ex = await Assert.ThrowsAsync<GitException>(() => other.AddDetachedWorktreeAsync(Path.Combine(_root, "w1"), "nope"));
        Assert.Contains("invalid reference: nope", ex.Message);
        Assert.Equal(1, calls);

        calls = 0;
        var twice = new GitClient(repo) { WorktreeAddIntercept = (_, _) => { calls++; return Failed("fatal: commondir busy"); } };
        ex = await Assert.ThrowsAsync<GitException>(() => twice.AddWorktreeOnBranchAsync(Path.Combine(_root, "w2"), "main"));
        Assert.Contains("commondir busy", ex.Message);
        Assert.Equal(2, calls);
    }

    // Another process removed .git/worktrees between two steps of the add.
    [Fact]
    public async Task A_missing_worktrees_folder_is_retried_once()
    {
        var repo = (await CreateRepoAsync()).RepositoryPath;
        var attempts = new List<int>();
        var git = new GitClient(repo)
        {
            WorktreeAddIntercept = (_, attempt) =>
            {
                attempts.Add(attempt);
                return attempt > 1
                    ? null
                    : Failed("fatal: Could not create directory of '.git/worktrees/@gate-base-002': No such file or directory");
            },
        };

        await git.AddDetachedWorktreeAsync(Path.Combine(_root, "wt", "@gate-base-002"), "main");

        Assert.Equal([1, 2], attempts);
        Assert.Contains("@gate-base-002", await GitAsync(repo, "worktree", "list"));
    }

    [Fact]
    public async Task A_raced_add_leaves_a_live_worktree_with_the_same_leaf_name_working()
    {
        var repo = (await CreateRepoAsync()).RepositoryPath;
        var live = Path.Combine(_root, "a", "wt");
        var raced = Path.Combine(_root, "b", "wt");
        await new GitClient(repo).AddDetachedWorktreeAsync(live, "main");
        var halfMade = Path.Combine(repo, ".git", "worktrees", "wt1");
        var git = new GitClient(repo)
        {
            WorktreeAddIntercept = (_, attempt) =>
            {
                if (attempt > 1)
                {
                    return null;
                }

                Directory.CreateDirectory(halfMade);
                File.WriteAllText(Path.Combine(halfMade, "gitdir"), Path.Combine(raced, ".git") + "\n");
                return Failed("fatal: failed to read '.git/worktrees/wt1/commondir': No such file or directory");
            },
        };

        await git.AddDetachedWorktreeAsync(raced, "main");

        await GitAsync(live, "status", "--porcelain");
        await GitAsync(raced, "status", "--porcelain");
    }

    [Fact]
    public async Task A_retry_keeps_a_folder_that_was_there_before_the_add()
    {
        var repo = (await CreateRepoAsync()).RepositoryPath;
        var path = Path.Combine(_root, "taken");
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "keep.txt"), "x");
        var git = new GitClient(repo)
        {
            WorktreeAddIntercept = (_, attempt) => attempt > 1 ? null : Failed("fatal: commondir busy"),
        };

        await Assert.ThrowsAsync<GitException>(() => git.AddDetachedWorktreeAsync(path, "main"));

        Assert.True(File.Exists(Path.Combine(path, "keep.txt")));
    }

    [Fact]
    public async Task Worktree_adds_and_removes_at_the_same_time_all_succeed()
    {
        var git = await CreateRepoAsync();

        await Task.WhenAll(Enumerable.Range(0, 4).Select(async slot =>
        {
            for (var round = 0; round < 5; round++)
            {
                var path = Path.Combine(_root, "wt", $"s{slot}-{round}");
                await git.AddDetachedWorktreeAsync(path, "main");
                await git.RemoveWorktreeAsync(path);
                Assert.False(Directory.Exists(path));
            }
        }));

        Assert.DoesNotContain("detached", await GitAsync(git.RepositoryPath, "worktree", "list", "--porcelain"));
    }

    [Fact]
    public async Task EnsureLongPaths_on_other_platforms_writes_nothing()
    {
        var git = await CreateRepoAsync();

        Assert.False(await git.EnsureLongPathsAsync(isWindows: false));

        Assert.Equal("false", await ConfigAsync(git.RepositoryPath, "--local", "--get", "core.longpaths"));
    }
}
