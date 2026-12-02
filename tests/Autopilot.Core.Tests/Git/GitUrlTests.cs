using Autopilot.Core.Git;

namespace Autopilot.Core.Tests.Git;

/// <summary>Task 645: URL detection and the refusals of a URL, and the target folder of a clone.</summary>
public sealed class GitUrlTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ap-clone-" + Guid.NewGuid().ToString("N")[..8]);

    public GitUrlTests() => Directory.CreateDirectory(_root);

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

    [Theory]
    [InlineData("https://github.com/owner/repo.git", true)]
    [InlineData("ssh://git@host/owner/repo.git", true)]
    [InlineData("git@github.com:owner/repo.git", true)]
    [InlineData("ext::sh -c touch /tmp/x", true)]
    [InlineData("file:///srv/repo", true)]
    [InlineData(@"C:\code\my-app", false)]
    [InlineData("C:/code/my-app", false)]
    [InlineData("/home/me/my-app", false)]
    [InlineData("", false)]
    public void A_text_with_a_scheme_or_the_scp_form_is_a_URL_and_a_path_is_not(string text, bool expected) =>
        Assert.Equal(expected, GitUrl.LooksLikeUrl(text));

    [Theory]
    [InlineData("https://github.com/owner/repo.git")]
    [InlineData("https://github.com/owner/repo")]
    [InlineData("ssh://git@host:2222/owner/repo.git")]
    [InlineData("git@github.com:owner/repo.git")]
    [InlineData("https://user@dev.azure.com/org/proj/_git/repo")]
    public void Https_and_ssh_URLs_are_accepted(string url) => Assert.Null(GitUrl.Problem(url));

    [Theory]
    [InlineData("http://github.com/owner/repo.git")]
    [InlineData("git://github.com/owner/repo.git")]
    [InlineData("file:///srv/repo")]
    [InlineData("ext::sh -c touch /tmp/x")]
    [InlineData("--upload-pack=evil")]
    [InlineData("-oProxyCommand=evil")]
    [InlineData("https://github.com/owner/repo.git --config x=y")]
    [InlineData("https://user:token@github.com/owner/repo.git")]
    [InlineData("https://github.com/")]
    [InlineData("")]
    public void Other_URLs_and_option_like_text_are_refused(string url) => Assert.NotNull(GitUrl.Problem(url));

    [Theory]
    [InlineData("https://github.com/owner/repo.git", "repo")]
    [InlineData("https://github.com/owner/repo/", "repo")]
    [InlineData("git@github.com:owner/my-app.git", "my-app")]
    [InlineData("ssh://git@host/owner/App.GIT", "App")]
    public void The_folder_name_is_the_last_part_without_dot_git(string url, string name) => Assert.Equal(name, GitUrl.NameOf(url));

    [Fact]
    public void A_target_that_exists_must_be_empty()
    {
        const string url = "https://github.com/owner/repo.git";
        var (free, none) = RepositoryCloner.Plan(url, _root);
        Assert.Null(none);
        Assert.Equal(Path.Combine(_root, "repo"), free);

        Directory.CreateDirectory(Path.Combine(_root, "repo"));
        Assert.Null(RepositoryCloner.Plan(url, _root).Problem); // an empty folder is fine

        File.WriteAllText(Path.Combine(_root, "repo", "file.txt"), "x");
        var (_, problem) = RepositoryCloner.Plan(url, _root);
        Assert.Contains("is not empty", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void The_parent_folder_must_be_a_full_path()
    {
        Assert.NotNull(RepositoryCloner.Plan("https://github.com/owner/repo.git", "code").Problem);
        Assert.NotNull(RepositoryCloner.Plan("https://github.com/owner/repo.git", "").Problem);
    }

    [Fact]
    public async Task A_repository_is_cloned_into_an_empty_folder_and_a_non_empty_one_is_refused()
    {
        var source = Path.Combine(_root, "source");
        Directory.CreateDirectory(source);
        await GitAsync(source, "init", "-b", "main");
        File.WriteAllText(Path.Combine(source, "a.txt"), "a");
        await GitAsync(source, "add", ".");
        await GitAsync(source, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-m", "first");
        var url = new Uri(source).AbsoluteUri;
        var parent = Path.Combine(_root, "into");
        string[] local = ["file"];

        var done = await RepositoryCloner.CloneAsync(url, parent, CancellationToken.None, local);

        Assert.True(done.Succeeded, done.Problem);
        Assert.True(File.Exists(Path.Combine(done.Folder, "a.txt")));
        var again = await RepositoryCloner.CloneAsync(url, parent, CancellationToken.None, local);
        Assert.False(again.Succeeded);
        Assert.Contains("is not empty", again.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failed_clone_returns_gits_own_message()
    {
        var missing = new Uri(Path.Combine(_root, "nowhere")).AbsoluteUri;

        var result = await RepositoryCloner.CloneAsync(missing, Path.Combine(_root, "into2"), CancellationToken.None, ["file"]);

        Assert.False(result.Succeeded);
        Assert.Contains("fatal:", result.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_default_schemes_never_clone_a_local_repository()
    {
        var result = await RepositoryCloner.CloneAsync(new Uri(_root).AbsoluteUri, Path.Combine(_root, "into3"), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("Only https and ssh", result.Problem, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(_root, "into3")));
    }

    private static async Task GitAsync(string dir, params string[] args)
    {
        var result = await GitClient.RunAsync(dir, args);
        Assert.True(result.Succeeded, result.Output);
    }
}
