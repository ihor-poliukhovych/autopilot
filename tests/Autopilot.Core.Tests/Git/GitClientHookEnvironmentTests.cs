using Autopilot.Core.Git;

namespace Autopilot.Core.Tests.Git;

// Repository hooks run code of the repository: the harness commit starts them from the allow-listed environment with a fake profile.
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
    public async Task With_hooks_off_no_repository_hook_runs()
    {
        var repo = await CreateRepoAsync();
        var marker = Path.Combine(_root, "ran.txt");
        Hook(repo, "pre-commit", $"echo ran > '{marker.Replace('\\', '/')}'");
        Hook(repo, "commit-msg", "exit 1");

        Assert.NotNull(await new GitClient(repo) { HooksOff = true }.CommitAllAsync(repo, "change"));

        Assert.False(File.Exists(marker));
    }
}
