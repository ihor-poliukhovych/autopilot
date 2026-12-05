using Autopilot.Core.Config;
using Autopilot.Core.Git;

namespace Autopilot.Core.Tests.Git;

public sealed class ProjectRemoteBaseTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ap-remote-" + Guid.NewGuid().ToString("N")[..8]);

    public ProjectRemoteBaseTests() => Directory.CreateDirectory(_root);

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

    /// <summary>A repo whose only remote is "upstream", 2 commits ahead of the local main.</summary>
    private async Task<(GitClient Git, string Upstream)> RepoAsync()
    {
        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repo);
        await GitAsync(repo, "init", "-q", "-b", "main");
        await GitAsync(repo, "config", "--local", "user.name", "t");
        await GitAsync(repo, "config", "--local", "user.email", "t@example.com");
        await GitAsync(repo, "config", "--local", "commit.gpgsign", "false");
        for (var i = 0; i < 3; i++)
        {
            File.WriteAllText(Path.Combine(repo, $"f{i}.txt"), "x\n");
            await GitAsync(repo, "add", "--all");
            await GitAsync(repo, "commit", "-q", "-m", $"c{i}");
        }

        var upstream = await GitAsync(repo, "rev-parse", "HEAD");
        await GitAsync(repo, "update-ref", "refs/remotes/upstream/main", "HEAD");
        await GitAsync(repo, "remote", "add", "upstream", "https://example.invalid/x.git");
        await GitAsync(repo, "reset", "-q", "--hard", "HEAD~2");
        return (new GitClient(repo), upstream);
    }

    [Fact]
    public void Remote_defaults_to_origin()
    {
        Assert.Equal("origin", new AutopilotConfig().Remote);
    }

    [Fact]
    public async Task A_remote_not_named_origin_is_used_and_the_behind_count_names_it()
    {
        var (git, upstream) = await RepoAsync();

        var resolution = await git.ResolveBaseAsync("main", "upstream");

        Assert.NotNull(resolution);
        Assert.True(resolution.UsesOrigin);
        Assert.Equal(upstream, resolution.Branch.Commit);
        Assert.Equal("upstream/main", resolution.Branch.ShortRef);
        Assert.Equal(2, resolution.Behind);
        Assert.Contains("behind upstream/main", resolution.Note, StringComparison.Ordinal);
        Assert.Equal(2, await git.GetCommitsBehindOriginAsync("main", "upstream"));
        Assert.Null(await git.GetCommitsBehindOriginAsync("main"));
    }
}
