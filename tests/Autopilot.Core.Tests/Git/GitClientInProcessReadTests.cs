using Autopilot.Core.Git;

namespace Autopilot.Core.Tests.Git;

/// <summary>
/// The reads GitClient serves in-process (D-101) give what the git command line gives for the same repository:
/// each answer is compared with git.exe's own on local and remote-only branches, tags, short hashes, missing refs,
/// linked and detached worktrees and paths with spaces and non-ASCII names.
/// </summary>
public sealed class GitClientInProcessReadTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-tests", "inproc-" + Guid.NewGuid().ToString("N")[..8]);

    public GitClientInProcessReadTests() => Directory.CreateDirectory(_root);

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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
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

    private static async Task<string?> CliAsync(string dir, params string[] args)
    {
        var result = await GitClient.RunAsync(dir, args);
        return result.Succeeded ? result.StandardOutput.Trim() : null;
    }

    private static async Task CommitAsync(string dir, string message)
    {
        await GitAsync(dir, "add", "--all");
        await GitAsync(dir, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "-m", message);
    }

    /// <summary>
    /// A repository "repo" whose origin has a branch "remote-only" that repo has fetched but not checked out, a branch
    /// "feature" one commit ahead of main, a tag, and files in nested folders with spaces and non-ASCII names.
    /// </summary>
    private async Task<string> CreateAsync()
    {
        var origin = Path.Combine(_root, "origin");
        Directory.CreateDirectory(origin);
        await GitAsync(origin, "init", "-q", "-b", "main");
        Directory.CreateDirectory(Path.Combine(origin, "docs", "sub folder"));
        File.WriteAllText(Path.Combine(origin, "README.md"), "readme\n");
        File.WriteAllText(Path.Combine(origin, "docs", "a.md"), "a\n");
        File.WriteAllText(Path.Combine(origin, "docs", "sub folder", "blåbær ø.md"), "b\n");
        await CommitAsync(origin, "init");
        await GitAsync(origin, "branch", "remote-only");

        var repo = Path.Combine(_root, "repo");
        await GitAsync(_root, "clone", "-q", origin, repo);
        await GitAsync(repo, "tag", "v1");
        await GitAsync(repo, "checkout", "-q", "-b", "feature");
        File.WriteAllText(Path.Combine(repo, "feature.txt"), "f\n");
        await CommitAsync(repo, "feature");
        await GitAsync(repo, "checkout", "-q", "main");
        return repo;
    }

    [Fact]
    public async Task Commit_and_tree_lookups_match_git_rev_parse()
    {
        var repo = await CreateAsync();
        var git = new GitClient(repo);
        var mainHash = await GitAsync(repo, "rev-parse", "main");

        string[] revisions =
        [
            "main", "refs/heads/main", "feature", "HEAD", "HEAD~0", "feature~1", "v1", "refs/tags/v1", "origin/main",
            "refs/remotes/origin/remote-only", "origin", mainHash, mainHash[..10], "no-such-branch", "refs/heads/remote-only",
        ];
        foreach (var revision in revisions)
        {
            var expectedCommit = await CliAsync(repo, "rev-parse", "--verify", "--quiet", revision + "^{commit}");
            Assert.True(expectedCommit == await git.TryGetCommitAsync(revision), $"commit of {revision}");

            var expectedTree = await CliAsync(repo, "rev-parse", "--verify", "--quiet", revision + "^{tree}");
            if (expectedTree is null)
            {
                await Assert.ThrowsAsync<GitException>(() => git.GetTreeAsync(revision));
                await Assert.ThrowsAsync<GitException>(() => git.GetCommitAsync(revision));
            }
            else
            {
                Assert.Equal(expectedTree, await git.GetTreeAsync(revision));
                Assert.Equal(expectedCommit, await git.GetCommitAsync(revision));
            }
        }
    }

    [Fact]
    public async Task Branches_remotes_and_the_current_branch_match_git()
    {
        var repo = await CreateAsync();
        var git = new GitClient(repo);

        Assert.True(await git.BranchExistsAsync("feature"));
        Assert.False(await git.BranchExistsAsync("remote-only"));
        Assert.False(await git.BranchExistsAsync("v1"));
        Assert.Equal(["origin"], await git.ListRemotesAsync());
        Assert.Equal("main", await git.GetCurrentBranchAsync());

        var remoteOnly = await git.ResolveBranchAsync("remote-only");
        Assert.NotNull(remoteOnly);
        Assert.Equal("refs/remotes/origin/remote-only", remoteOnly.Ref);
        Assert.Equal(await GitAsync(repo, "rev-parse", "origin/remote-only"), remoteOnly.Commit);
        Assert.Null(await git.ResolveBranchAsync("no-such-branch"));

        await GitAsync(repo, "checkout", "-q", "--detach", "feature");
        Assert.Null(await git.GetCurrentBranchAsync());
    }

    [Fact]
    public async Task Counts_and_ancestry_match_git_rev_list_and_merge_base()
    {
        var repo = await CreateAsync();
        var git = new GitClient(repo);

        Assert.Equal(1, await git.CountCommitsAsync("main", "feature"));
        Assert.Equal(0, await git.CountCommitsAsync("feature", "main"));
        Assert.Equal(0, await git.CountCommitsAsync("main", "no-such-branch"));
        Assert.True(await git.IsAncestorAsync("main", "feature"));
        Assert.True(await git.IsAncestorAsync("main", "main"));
        Assert.False(await git.IsAncestorAsync("feature", "main"));
        Assert.False(await git.IsAncestorAsync("no-such-branch", "main"));

        await GitAsync(repo, "fetch", "-q", "origin");
        await GitAsync(repo, "reset", "-q", "--hard", "HEAD");
        Assert.Equal(0, await git.GetCommitsBehindOriginAsync("main"));
    }

    [Fact]
    public async Task Files_at_a_path_match_git_ls_tree()
    {
        var repo = await CreateAsync();
        var git = new GitClient(repo);
        var head = await GitAsync(repo, "rev-parse", "HEAD");

        foreach (var path in new[] { "docs", "docs/", "docs\\sub folder", "README.md", "docs/sub folder/blåbær ø.md", "missing", "doc" })
        {
            var normalized = path.Replace('\\', '/').Trim('/');
            var output = await GitAsync(repo, "-c", "core.quotepath=false", "ls-tree", "-r", "-z", "--full-tree", "--name-only", head, "--", normalized);
            var expected = output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Where(f => f == normalized || f.StartsWith(normalized + "/", StringComparison.Ordinal))
                .Order(StringComparer.Ordinal)
                .ToList();

            Assert.Equal(expected, await git.ListFilesAtAsync(head, path));
        }

        await Assert.ThrowsAsync<GitException>(() => git.ListFilesAtAsync("no-such-branch", "docs"));
    }

    [Fact]
    public async Task The_repository_root_and_head_of_a_linked_worktree_match_git()
    {
        var repo = await CreateAsync();
        var git = new GitClient(repo);
        var linked = Path.Combine(_root, "worktrees", "wt ø");
        await git.AddWorktreeAsync(linked, "work", "main");
        Directory.CreateDirectory(Path.Combine(linked, "deep", "er"));

        Assert.Equal(Path.GetFullPath(await GitAsync(linked, "rev-parse", "--show-toplevel")), await GitClient.FindRepositoryRootAsync(Path.Combine(linked, "deep", "er")));
        Assert.Equal(Path.GetFullPath(await GitAsync(repo, "rev-parse", "--show-toplevel")), await new GitClient(Path.Combine(repo, "docs")).GetRepositoryRootAsync());
        Assert.Null(await GitClient.FindRepositoryRootAsync(Path.Combine(_root, "not-a-repo-" + Guid.NewGuid().ToString("N")[..4])));

        File.WriteAllText(Path.Combine(linked, "new.txt"), "n\n");
        var commit = await git.CommitAllAsync(linked, "work");
        Assert.Equal(await GitAsync(linked, "rev-parse", "HEAD"), commit);
        Assert.Equal("work", await new GitClient(linked).GetCurrentBranchAsync());

        var detached = Path.Combine(_root, "worktrees", "detached");
        await git.AddDetachedWorktreeAsync(detached, "feature");
        Assert.Null(await new GitClient(detached).GetCurrentBranchAsync());
        Assert.Equal(await GitAsync(repo, "rev-parse", "feature"), await new GitClient(detached).GetCommitAsync("HEAD"));

        await git.RemoveWorktreeAsync(linked);
        await git.RemoveWorktreeAsync(detached);
        Assert.False(Directory.Exists(linked));
    }

    [Fact]
    public async Task A_fetch_from_a_remote_that_is_not_configured_fails_with_git_s_message()
    {
        var repo = await CreateAsync();
        var git = new GitClient(repo);
        var cli = await GitClient.RunAsync(repo, ["fetch", "upstream", "main"]);

        var result = await git.FetchBranchAsync("upstream", "main");

        Assert.False(cli.Succeeded);
        Assert.False(result.Succeeded);
        Assert.Equal(cli.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0], result.Message);
        Assert.True((await git.FetchBranchAsync("origin", "main")).Succeeded);
    }

    [Fact]
    public async Task Reads_stay_right_in_a_repository_with_an_extension_libgit2_may_not_know()
    {
        // git accepts preciousObjects in a version 1 repository; whichever reader answers, the answers are git's.
        var repo = await CreateAsync();
        await GitAsync(repo, "config", "core.repositoryformatversion", "1");
        await GitAsync(repo, "config", "extensions.preciousObjects", "true");
        var git = new GitClient(repo);

        Assert.Equal(await GitAsync(repo, "rev-parse", "feature"), await git.GetCommitAsync("feature"));
        Assert.True(await git.BranchExistsAsync("feature"));
        Assert.Equal(Path.GetFullPath(await GitAsync(repo, "rev-parse", "--show-toplevel")), await git.GetRepositoryRootAsync());
        Assert.Equal(["README.md"], await git.ListFilesAtAsync("main", "README.md"));
    }
}
