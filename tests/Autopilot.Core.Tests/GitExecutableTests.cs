using System.Diagnostics;
using Autopilot.Core.Process;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0265: on Windows git starts the real mingw64\bin\git.exe, with that install's folders first on the PATH.</summary>
public sealed class GitExecutableTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
    }

    private static string Cmd(string install) => Path.Combine(install, "cmd");

    private static string Real(string install) => Path.Combine(install, "mingw64", "bin", "git.exe");

    [Fact]
    public void Finds_the_real_git_behind_the_cmd_wrapper_and_puts_its_folders_first()
    {
        var install = Path.Combine(_root, "Git");
        var found = GitExecutable.Find(true, string.Join(Path.PathSeparator, "other", Cmd(install)), p => p == Path.Combine(Cmd(install), "git.exe") || p == Real(install));

        Assert.NotNull(found);
        Assert.Equal(Real(install), found.FileName);
        Assert.Equal([Path.Combine(install, "mingw64", "bin"), Path.Combine(install, "usr", "bin")], found.PathPrefix);

        var info = new ProcessStartInfo("git");
        info.Environment["PATH"] = "old";
        GitExecutable.Apply(info, found);
        Assert.Equal(Real(install), info.FileName);
        Assert.Equal(string.Join(Path.PathSeparator, found.PathPrefix) + Path.PathSeparator + "old", info.Environment["PATH"]);

        var other = new ProcessStartInfo("dotnet");
        GitExecutable.Apply(other, found);
        Assert.Equal("dotnet", other.FileName);
    }

    [Fact]
    public void Falls_back_to_git_from_the_path_when_the_real_git_is_not_found_or_off_windows()
    {
        var install = Path.Combine(_root, "Git");
        var path = Cmd(install);

        Assert.Null(GitExecutable.Find(true, path, p => p == Path.Combine(Cmd(install), "git.exe")));
        Assert.Null(GitExecutable.Find(false, path, _ => true));
        Assert.Null(GitExecutable.Find(true, Path.Combine(_root, "usr-bin"), _ => true));

        var info = new ProcessStartInfo("git");
        GitExecutable.Apply(info, null);
        Assert.Equal("git", info.FileName);
    }

    [Fact]
    public async Task A_commit_through_the_resolved_git_runs_the_pre_commit_hook()
    {
        Directory.CreateDirectory(_root);
        async Task<ProcessResult> Git(params string[] args) => await ProcessRunner.RunAsync("git", args, _root, TimeSpan.FromSeconds(60));

        Assert.Equal(0, (await Git("init", "-q")).ExitCode);
        var hook = Path.Combine(_root, ".git", "hooks", "pre-commit");
        await File.WriteAllTextAsync(hook, "#!/bin/sh\necho ran > hook-ran.txt\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await File.WriteAllTextAsync(Path.Combine(_root, "a.txt"), "a");
        Assert.Equal(0, (await Git("add", "a.txt")).ExitCode);
        var commit = await Git("-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "-m", "x");

        Assert.Equal(0, commit.ExitCode);
        Assert.True(File.Exists(Path.Combine(_root, "hook-ran.txt")));
    }
}
