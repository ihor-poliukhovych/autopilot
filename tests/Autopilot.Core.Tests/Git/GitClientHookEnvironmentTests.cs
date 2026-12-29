using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.TestSupport;

namespace Autopilot.Core.Tests.Git;

// Repository hooks run code of the repository: only the harness commit runs them, from the allow-listed environment with a fake
// profile; every other harness git call runs with hooks off. One test changes HOME, so the class runs alone.
[Collection(ProcessStateCollection.Name)]
public sealed class GitClientHookEnvironmentTests : IDisposable
{
    private const string Probe = "APTEST_HOOK_PROBE_1320";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ap-hooks-" + Guid.NewGuid().ToString("N")[..8]);

    public GitClientHookEnvironmentTests()
    {
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable(Probe, "owner-secret");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Probe, null);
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

    private static async Task GitAsync(string dir, params string[] args)
    {
        var result = await GitClient.RunAsync(dir, args);
        Assert.True(result.Succeeded, $"git {string.Join(' ', args)}: {result.StandardError}");
    }

    private async Task<string> CreateRepoAsync()
    {
        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repo);
        await GitAsync(repo, "init", "-q", "-b", "main");
        await GitAsync(repo, "config", "--local", "user.name", "t");
        await GitAsync(repo, "config", "--local", "user.email", "t@example.com");
        await GitAsync(repo, "config", "--local", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a\n");
        await GitAsync(repo, "add", "--all");
        await GitAsync(repo, "commit", "-q", "-m", "init");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "b\n");
        return repo;
    }

    private static void Hook(string repo, string name, string body, string? folder = null)
    {
        var path = Path.Combine(folder ?? Path.Combine(repo, ".git", "hooks"), name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task A_pre_commit_hook_sees_neither_a_variable_outside_the_allow_list_nor_the_owners_profile()
    {
        var repo = await CreateRepoAsync();
        var seen = Path.Combine(_root, "seen.txt");
        Hook(repo, "pre-commit", $"echo \"probe=[${Probe}]\" > '{seen.Replace('\\', '/')}'\necho \"home=$HOME\" >> '{seen.Replace('\\', '/')}'");

        Assert.NotNull(await new GitClient(repo).CommitAllAsync(repo, "change"));

        var text = File.ReadAllText(seen);
        Assert.Contains("probe=[]", text);
        Assert.DoesNotContain("owner-secret", text);
        Assert.Contains("autopilot-profiles", text);
    }

    [Fact]
    public async Task A_commit_msg_hook_that_rejects_a_subject_still_fails_the_commit()
    {
        var repo = await CreateRepoAsync();
        Hook(repo, "commit-msg", "echo rejected >&2\nexit 1");

        var ex = await Assert.ThrowsAsync<GitException>(() => new GitClient(repo).CommitAllAsync(repo, "bad subject"));

        Assert.Contains("rejected", ex.Message);
    }

    [Fact]
    public async Task With_sandbox_run_as_set_no_repository_hook_runs()
    {
        var repo = await CreateRepoAsync();
        var marker = Path.Combine(_root, "ran.txt");
        Hook(repo, "pre-commit", $"echo ran > '{marker.Replace('\\', '/')}'");
        Hook(repo, "commit-msg", "exit 1");
        var config = new AutopilotConfig { Sandbox = new SandboxConfig { RunAs = "agent-user" } };

        Assert.True(GitHooks.OffFor(config));
        Assert.False(GitHooks.OffFor(new AutopilotConfig()));
        Assert.NotNull(await new GitClient(repo) { HooksOff = GitHooks.OffFor(config) }.CommitAllAsync(repo, "change"));

        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task Only_the_commit_runs_a_hook_even_with_a_relative_hooks_path_in_the_changed_worktree()
    {
        var repo = await CreateRepoAsync();
        var seen = Path.Combine(_root, "seen.txt").Replace('\\', '/');
        foreach (var name in new[] { "post-index-change", "post-checkout", "pre-commit" })
        {
            Hook(repo, name, $"echo \"{name} probe=[${Probe}]\" >> '{seen}'", Path.Combine(repo, "hooks"));
        }

        await GitAsync(repo, "config", "--local", "core.hooksPath", "hooks");
        await GitAsync(repo, "add", "--all");
        await GitAsync(repo, "commit", "-q", "-m", "hooks");
        File.WriteAllText(Path.Combine(repo, "a.txt"), "c\n");

        var git = new GitClient(repo);
        await GitClient.RunAsync(repo, ["add", "--all"]);
        Assert.False(File.Exists(seen));

        // The commit itself starts hooks, from the clean environment; git's own write of the index may start post-index-change.
        Assert.NotNull(await git.CommitAllAsync(repo, "change"));
        var lines = File.ReadAllLines(seen);
        Assert.Single(lines, l => l.StartsWith("pre-commit", StringComparison.Ordinal));
        Assert.All(lines, l => Assert.EndsWith("probe=[]", l));
        Assert.DoesNotContain(lines, l => l.StartsWith("post-checkout", StringComparison.Ordinal));

        File.Delete(seen);
        await git.AddDetachedWorktreeAsync(Path.Combine(_root, "wt"), "HEAD");
        Assert.False(File.Exists(seen));
    }

    [Fact]
    public async Task A_hooks_folder_that_is_not_empty_is_not_used_again_and_its_hook_does_not_run()
    {
        var repo = await CreateRepoAsync();
        var first = GitHooks.EmptyFolder();
        var marker = Path.Combine(_root, "planted.txt");
        File.WriteAllText(Path.Combine(first, "post-index-change"), $"#!/bin/sh\necho planted > '{marker.Replace('\\', '/')}'\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Path.Combine(first, "post-index-change"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var second = GitHooks.EmptyFolder();
        var added = await GitClient.RunAsync(repo, ["add", "--all"]);

        Assert.NotEqual(first, second);
        Assert.Empty(Directory.GetFileSystemEntries(second));
        Assert.True(added.Succeeded);
        Assert.False(File.Exists(marker));
        File.Delete(Path.Combine(first, "post-index-change"));
    }

    [Fact]
    public async Task The_owners_global_settings_reach_a_commit_hook_from_both_files_and_a_tilde_path()
    {
        var repo = await CreateRepoAsync();
        var home = Path.Combine(_root, "home");
        Directory.CreateDirectory(Path.Combine(home, "ghooks"));
        Directory.CreateDirectory(Path.Combine(home, ".config", "git"));
        var seen = Path.Combine(_root, "global.txt").Replace('\\', '/');
        var hook = Path.Combine(home, "ghooks", "pre-commit");
        File.WriteAllText(hook, $"#!/bin/sh\necho \"$(git config --get x.plain) $(git config --get x.xdg) $(git config --get x.included)\" > '{seen}'\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        File.WriteAllText(Path.Combine(home, ".gitconfig"), "[x]\n\tplain = P\n[include]\n\tpath = ~/included.gitconfig\n");
        File.WriteAllText(Path.Combine(home, ".config", "git", "config"), "[x]\n\txdg = X\n");
        File.WriteAllText(Path.Combine(home, "included.gitconfig"), "[x]\n\tincluded = I\n[core]\n\thooksPath = ~/ghooks\n");

        var saved = new Dictionary<string, string?>();
        foreach (var name in new[] { "HOME", "USERPROFILE", "XDG_CONFIG_HOME", "GIT_CONFIG_GLOBAL" })
        {
            saved[name] = Environment.GetEnvironmentVariable(name);
        }

        try
        {
            Environment.SetEnvironmentVariable("HOME", home);
            Environment.SetEnvironmentVariable("USERPROFILE", home);
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", null);
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", null);

            Assert.NotNull(await new GitClient(repo).CommitAllAsync(repo, "change"));
        }
        finally
        {
            foreach (var (name, value) in saved)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }

        Assert.Equal("P X I", File.ReadAllText(seen).Trim());
    }
}
