using Autopilot.Core.Git;

namespace Autopilot.Core.Tests.Git;

public sealed class GitClientHooksTests : IDisposable
{
    private const string Secret = "HOOKPROBE_SECRET";
    private const string Passed = "HOOKPROBE_PASSED";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ap-hooks-" + Guid.NewGuid().ToString("N")[..8]);

    public GitClientHooksTests()
    {
        Directory.CreateDirectory(_root);
        Environment.SetEnvironmentVariable(Secret, "owner-secret");
        Environment.SetEnvironmentVariable(Passed, "allowed-value");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Secret, null);
        Environment.SetEnvironmentVariable(Passed, null);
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

    private async Task<string> RepoAsync()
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
        File.WriteAllText(Path.Combine(repo, "a.txt"), "changed\n");
        return repo;
    }

    private static void Hook(string repo, string name, string body)
    {
        var path = Path.Combine(repo, ".git", "hooks", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private string Out(string name) => Path.Combine(_root, name).Replace('\\', '/');

    [Fact]
    public async Task A_pre_commit_hook_sees_the_allow_list_a_fake_profile_and_the_passed_variables_only()
    {
        var repo = await RepoAsync();
        var probe = Out("probe.txt");
        Hook(repo, "pre-commit", $"printf '%s|%s|%s' \"${Secret}\" \"$HOME\" \"${Passed}\" > '{probe}'\n"
            + $"git config --list > '{Out("list.txt")}' || exit 1");

        var git = new GitClient(repo) { PassEnvironment = [Passed] };
        Assert.NotNull(await git.CommitAllAsync(repo, "change"));

        var parts = File.ReadAllText(probe).Split('|');
        Assert.Equal(string.Empty, parts[0]);
        Assert.Contains("autopilot-profiles", parts[1], StringComparison.Ordinal);
        Assert.NotEqual(Environment.GetEnvironmentVariable(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME"), parts[1]);
        Assert.Equal("allowed-value", parts[2]);
    }

    [Fact]
    public async Task A_commit_msg_hook_that_rejects_the_subject_still_rejects_it()
    {
        var repo = await RepoAsync();
        Hook(repo, "commit-msg", "grep -q 'forbidden' \"$1\" && exit 1\nexit 0");

        var git = new GitClient(repo);
        await Assert.ThrowsAsync<GitException>(() => git.CommitAllAsync(repo, "forbidden subject"));
    }

    [Fact]
    public async Task With_hooks_off_no_repository_hook_runs()
    {
        var repo = await RepoAsync();
        var marker = Out("ran.txt");
        Hook(repo, "pre-commit", $"echo ran > '{marker}'");

        var git = new GitClient(repo) { HooksOff = true };
        Assert.NotNull(await git.CommitAllAsync(repo, "change"));

        Assert.False(File.Exists(marker));
    }

    [Fact]
    public void The_global_settings_survive_windows_line_ends_and_lose_credentials()
    {
        var listed = "user.name\r\nOwner\0http.https://git.example/.extraheader\r\nAuthorization: bearer x\0"
            + "url.https://TOKEN@git.example/.insteadof\r\nhttps://git.example/\0core.longpaths\r\ntrue\0credential.helper\r\nstore\0core.bare\0\r\n";

        var text = GlobalGitConfig.Render(GlobalGitConfig.Parse(listed));

        Assert.Contains("[user]\n\tname = \"Owner\"\n", text, StringComparison.Ordinal);
        Assert.Contains("[core]\n\tlongpaths = \"true\"\n", text, StringComparison.Ordinal);
        Assert.Contains("\tbare\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', text);
        Assert.DoesNotContain("Authorization", text, StringComparison.Ordinal);
        Assert.DoesNotContain("TOKEN", text, StringComparison.Ordinal);
        Assert.DoesNotContain("credential", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Hook_and_fsmonitor_settings_continue_the_entries_already_counted()
    {
        var env = new Dictionary<string, string?> { ["GIT_CONFIG_COUNT"] = "1", ["GIT_CONFIG_KEY_0"] = "http.extraHeader", ["GIT_CONFIG_VALUE_0"] = "x" };

        GitHooks.Configure(env, hooksOff: true, inheritCount: false);

        Assert.Equal("3", env["GIT_CONFIG_COUNT"]);
        Assert.Equal("core.fsmonitor", env["GIT_CONFIG_KEY_1"]);
        Assert.Equal("false", env["GIT_CONFIG_VALUE_1"]);
        Assert.Equal("core.hooksPath", env["GIT_CONFIG_KEY_2"]);
        Assert.Equal(GitHooks.EmptyHooksFolder, env["GIT_CONFIG_VALUE_2"]);
    }
}
