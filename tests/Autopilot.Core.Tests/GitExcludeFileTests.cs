using System.Diagnostics;
using Autopilot.Core.Git;

namespace Autopilot.Core.Tests;

/// <summary>
/// The run-output patterns go into the repository's shared info/exclude. Parallel worktree setups and another process
/// holding the file must not fail a run (2 Dec: the pool paused on a sharing violation on .git/info/exclude).
/// </summary>
public sealed class GitExcludeFileTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public GitExcludeFileTests()
    {
        Directory.CreateDirectory(_repo);
        Git("init", "-q", "-b", "main");
    }

    public void Dispose()
    {
        try { Directory.Delete(_repo, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string ExcludeFile => Path.Combine(_repo, ".git", "info", "exclude");

    [Fact]
    public async Task Parallel_calls_write_the_patterns_once()
    {
        var git = new GitClient(_repo);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => git.ExcludeRunOutputAsync(_repo)));

        var lines = File.ReadAllLines(ExcludeFile);
        foreach (var pattern in GitClient.RunOutputPatterns)
        {
            Assert.Single(lines, l => l.Trim() == pattern);
        }
    }

    [Fact]
    public async Task A_file_held_by_another_process_does_not_fail_the_call()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(ExcludeFile)!);
        using (new FileStream(ExcludeFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            await new GitClient(_repo).ExcludeRunOutputAsync(_repo);
        }
    }

    [Fact]
    public async Task Install_folders_are_not_committed_by_any_commit_even_without_an_exclude_entry()
    {
        File.WriteAllText(Path.Combine(_repo, "a.txt"), "a");
        Directory.CreateDirectory(Path.Combine(_repo, "node_modules", "dep"));
        File.WriteAllText(Path.Combine(_repo, "node_modules", "dep", "i.js"), "x");
        Directory.CreateDirectory(Path.Combine(_repo, "app", ".venv"));
        File.WriteAllText(Path.Combine(_repo, "app", ".venv", "p.py"), "x");
        var git = new GitClient(_repo);

        Assert.NotNull(await git.SaveUnfinishedWorkAsync(_repo, "unfinished"));
        File.WriteAllText(Path.Combine(_repo, "b.txt"), "b");
        Assert.NotNull(await git.CommitAllOrEmptyAsync(_repo, "empty or not"));

        var files = (await GitClient.RunAsync(_repo, ["ls-tree", "-r", "--name-only", "HEAD"])).StandardOutput;
        Assert.Contains("a.txt", files);
        Assert.Contains("b.txt", files);
        Assert.DoesNotContain("node_modules", files);
        Assert.DoesNotContain(".venv", files);
    }

    private void Git(params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = _repo, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = Autopilot.Core.Process.GitExecutable.Start(start)!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }
}
