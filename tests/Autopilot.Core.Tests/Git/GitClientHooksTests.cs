using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Process;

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

    private static void WriteHook(string path, string body)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void Hook(string repo, string name, string body) => WriteHook(Path.Combine(repo, ".git", "hooks", name), body);

    private string Out(string name) => Path.Combine(_root, name).Replace('\\', '/');

    // What a hook saw: the secret variable, and HOME.
    private string Probe(string file) => $"printf '%s|%s' \"${Secret}\" \"$HOME\" > '{Out(file)}'";

    [Fact]
    public async Task A_pre_commit_hook_sees_the_allow_list_a_fake_profile_and_the_passed_variables_only()
    {
        var repo = await RepoAsync();
        var probe = Out("probe.txt");
        Hook(repo, "pre-commit", $"printf '%s|%s|%s' \"${Secret}\" \"$HOME\" \"${Passed}\" > '{probe}'");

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
    public async Task With_a_relative_hooks_path_only_the_commit_hook_runs_and_the_other_calls_run_no_hook()
    {
        var repo = await RepoAsync();
        await GitAsync(repo, "config", "--local", "core.hooksPath", "hooks");
        var hooks = Path.Combine(repo, "hooks");
        WriteHook(Path.Combine(hooks, "pre-commit"), Probe("pre-commit.txt"));
        WriteHook(Path.Combine(hooks, "post-index-change"), Probe("post-index-change.txt"));
        WriteHook(Path.Combine(hooks, "post-checkout"), Probe("post-checkout.txt"));

        // add, checkout and the other calls start with today's environment but with hooks off.
        await GitAsync(repo, "add", "--all");
        await GitAsync(repo, "checkout", "HEAD", "--", "a.txt");
        Assert.False(File.Exists(Out("post-index-change.txt")));
        Assert.False(File.Exists(Out("post-checkout.txt")));

        File.WriteAllText(Path.Combine(repo, "a.txt"), "changed again\n");
        Assert.NotNull(await new GitClient(repo).CommitAllAsync(repo, "change"));

        // The commit hook ran, and every hook that ran saw neither the secret nor the owner's profile.
        Assert.True(File.Exists(Out("pre-commit.txt")));
        foreach (var name in new[] { "pre-commit.txt", "post-index-change.txt", "post-checkout.txt" }.Where(n => File.Exists(Out(n))))
        {
            var parts = File.ReadAllText(Out(name)).Split('|');
            Assert.Equal(string.Empty, parts[0]);
            Assert.Contains("autopilot-profiles", parts[1], StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_hook_planted_in_the_empty_hooks_folder_does_not_run_and_a_new_folder_is_used()
    {
        var repo = await RepoAsync();
        var first = GitHooks.EmptyHooksFolder();
        Assert.Equal(first, GitHooks.EmptyHooksFolder());
        // The folder is shared by every git call of the process, so a call of another test may meet the hook: it writes only for this test's repository.
        var mine = Path.GetFileName(_root);
        WriteHook(Path.Combine(first, "post-index-change"), $"case \"$PWD\" in *{mine}*) {Probe("planted.txt")};; esac");
        WriteHook(Path.Combine(first, "reference-transaction"), $"case \"$PWD\" in *{mine}*) {Probe("planted-ref.txt")};; esac");

        var second = GitHooks.EmptyHooksFolder();
        Assert.NotEqual(first, second);
        Assert.Empty(Directory.EnumerateFileSystemEntries(second));

        await GitAsync(repo, "add", "--all");
        await GitAsync(repo, "branch", "planted-check");
        Assert.False(File.Exists(Out("planted.txt")));
        Assert.False(File.Exists(Out("planted-ref.txt")));
    }

    [Fact]
    public async Task A_commit_check_from_an_included_global_file_and_a_home_hooks_folder_still_runs()
    {
        var home = Path.Combine(_root, "home");
        var xdg = Path.Combine(_root, "xdg");
        Directory.CreateDirectory(Path.Combine(xdg, "git"));
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, ".gitconfig"), "[alpha]\n\tone = 1\n[include]\n\tpath = ~/extra.gitconfig\n");
        File.WriteAllText(Path.Combine(home, "extra.gitconfig"), "[core]\n\thooksPath = ~/hooks\n");
        File.WriteAllText(Path.Combine(xdg, "git", "config"), "[beta]\n\ttwo = 2\n");
        WriteHook(Path.Combine(home, "hooks", "pre-commit"), $"echo ran > '{Out("global-check.txt")}'\nexit 1");
        var overrides = new Dictionary<string, string?> { ["HOME"] = home, ["USERPROFILE"] = home, ["XDG_CONFIG_HOME"] = xdg, ["GIT_CONFIG_GLOBAL"] = null };

        // Both global files count, the included file is expanded, and ~/ is written with the real home folder.
        using (var handle = await GlobalGitConfig.CreateAsync(_root, environment: overrides))
        {
            var text = File.ReadAllText(handle.Path);
            Assert.Contains("one = \"1\"", text, StringComparison.Ordinal);
            Assert.Contains("two = \"2\"", text, StringComparison.Ordinal);
            Assert.Contains("hookspath = \"" + home.Replace('\\', '/') + "/hooks\"", text, StringComparison.Ordinal);
            Assert.DoesNotContain("include", text, StringComparison.OrdinalIgnoreCase);
        }

        var repo = await RepoAsync();
        var git = new GitClient(repo) { GlobalConfigEnvironment = overrides };
        await Assert.ThrowsAsync<GitException>(() => git.CommitAllAsync(repo, "change"));
        Assert.True(File.Exists(Out("global-check.txt")));
    }

    [Fact]
    public async Task The_git_secrets_settings_reach_the_commit_hook_and_credential_keys_do_not()
    {
        var home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        File.WriteAllText(
            Path.Combine(home, ".gitconfig"),
            "[secrets]\n\tpatterns = AKIA[0-9A-Z]{16}\n\tproviders = git secrets --aws-provider\n\tallowed = EXAMPLE\n\tpatterns = https?://[^:]+:[^@]+@\n"
            + "[credential]\n\thelper = store\n[http \"https://git.example/\"]\n\textraHeader = Authorization: bearer x\n[tool]\n\tapiToken = abc\n");
        var overrides = new Dictionary<string, string?> { ["HOME"] = home, ["USERPROFILE"] = home, ["XDG_CONFIG_HOME"] = null, ["GIT_CONFIG_GLOBAL"] = null };
        var repo = await RepoAsync();
        Hook(repo, "pre-commit", $"git config --get-all secrets.patterns > '{Out("patterns.txt")}'\ngit config --global --list > '{Out("all.txt")}'");

        Assert.NotNull(await new GitClient(repo) { GlobalConfigEnvironment = overrides }.CommitAllAsync(repo, "change"));

        var patterns = File.ReadAllText(Out("patterns.txt"));
        Assert.Contains("AKIA[0-9A-Z]{16}", patterns, StringComparison.Ordinal);
        Assert.Contains("https?://[^:]+:[^@]+@", patterns, StringComparison.Ordinal);
        var all = File.ReadAllText(Out("all.txt"));
        Assert.Contains("secrets.providers=git secrets --aws-provider", all, StringComparison.Ordinal);
        Assert.Contains("secrets.allowed=EXAMPLE", all, StringComparison.Ordinal);
        Assert.DoesNotContain("credential.helper", all, StringComparison.Ordinal);
        Assert.DoesNotContain("extraheader", all, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("apitoken", all, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_global_files_are_read_from_the_folder_GitExecutable_HomeFolder_picks()
    {
        var home = Path.Combine(_root, "picked-home");
        var profile = Path.Combine(_root, "other-profile");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(home, ".gitconfig"), "[secrets]\n\tallowed = FROM_HOME\n");
        File.WriteAllText(Path.Combine(profile, ".gitconfig"), "[secrets]\n\tallowed = FROM_PROFILE\n");
        var overrides = new Dictionary<string, string?> { ["HOME"] = home, ["USERPROFILE"] = profile, ["HOMEDRIVE"] = null, ["HOMEPATH"] = null, ["XDG_CONFIG_HOME"] = null, ["GIT_CONFIG_GLOBAL"] = null };
        Assert.Equal(home, GitExecutable.HomeFolder(name => overrides.GetValueOrDefault(name)));
        var repo = await RepoAsync();
        Hook(repo, "pre-commit", $"git config --global --list > '{Out("picked.txt")}'");

        Assert.NotNull(await new GitClient(repo) { GlobalConfigEnvironment = overrides }.CommitAllAsync(repo, "change"));

        var all = File.ReadAllText(Out("picked.txt"));
        Assert.Contains("secrets.allowed=FROM_HOME", all, StringComparison.Ordinal);
        Assert.DoesNotContain("FROM_PROFILE", all, StringComparison.Ordinal);
    }

    [Fact]
    public void The_home_folder_is_found_in_the_order_HOME_then_HOMEDRIVE_with_HOMEPATH_then_USERPROFILE()
    {
        var existing = Path.Combine(_root, "drive-home");
        Directory.CreateDirectory(existing);
        string? Pick(Dictionary<string, string?> values) => GitExecutable.HomeFolder(name => values.GetValueOrDefault(name));

        Assert.Equal("h", Pick(new() { ["HOME"] = "h", ["HOMEPATH"] = existing, ["USERPROFILE"] = "u" }));
        // The home folder on another drive: HOMEDRIVE and HOMEPATH together name it, ahead of USERPROFILE.
        Assert.Equal(existing, Pick(new() { ["HOMEDRIVE"] = string.Empty, ["HOMEPATH"] = existing, ["USERPROFILE"] = "u" }));
        Assert.Equal("u", Pick(new() { ["HOMEDRIVE"] = "Z:", ["HOMEPATH"] = "\\no-such-folder", ["USERPROFILE"] = "u" }));
        Assert.Equal("u", Pick(new() { ["USERPROFILE"] = "u" }));
        Assert.Null(Pick([]));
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
    public async Task A_config_with_sandbox_run_as_switches_hooks_off_and_no_repository_hook_runs()
    {
        var repo = await RepoAsync();
        Hook(repo, "pre-commit", $"echo ran > '{Out("ran.txt")}'");
        Hook(repo, "post-commit", $"echo ran > '{Out("ran-post.txt")}'");

        Assert.False(GitClient.ForConfig(repo, new AutopilotConfig()).HooksOff);
        var config = new AutopilotConfig { Sandbox = new SandboxConfig { RunAs = "agent" } };
        var git = GitClient.ForConfig(repo, config);
        Assert.True(git.HooksOff);

        Assert.NotNull(await git.CommitAllAsync(repo, "change"));

        Assert.False(File.Exists(Out("ran.txt")));
        Assert.False(File.Exists(Out("ran-post.txt")));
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
        Assert.Equal(GitHooks.EmptyHooksFolder(), env["GIT_CONFIG_VALUE_2"]);
    }
}
