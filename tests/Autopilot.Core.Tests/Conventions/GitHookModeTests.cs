using System.Diagnostics;

namespace Autopilot.Core.Tests.Conventions;

/// <summary>
/// Git skips a hook that is not executable on Linux and macOS, so every file in <c>.githooks/</c> is stored as 100755.
/// The mode is read from the git index, because a file system on Windows has no such mode.
/// </summary>
[Trait("Category", "Convention")]
public sealed class GitHookModeTests
{
    [Fact]
    public void Every_git_hook_is_stored_as_executable()
    {
        var entries = HookEntries();
        Assert.NotEmpty(entries);

        var offenders = entries.Where(e => e.Mode != "100755").Select(e => $"{e.File} is {e.Mode}: git update-index --chmod=+x {e.File}").ToList();

        Assert.True(offenders.Count == 0, "Git skips these hooks on Linux and macOS; run the command after each:\n" + string.Join('\n', offenders));
    }

    // One line of `git ls-files -s`: "<mode> <object> <stage>\t<file>".
    private static List<(string Mode, string File)> HookEntries()
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = RepositoryRoot(), RedirectStandardOutput = true };
        foreach (var argument in new[] { "ls-files", "-s", "--", ".githooks" })
        {
            start.ArgumentList.Add(argument);
        }

        using var git = System.Diagnostics.Process.Start(start)!;
        var output = git.StandardOutput.ReadToEnd();
        git.WaitForExit();
        Assert.Equal(0, git.ExitCode);
        return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (l[..6], l[(l.IndexOf('\t') + 1)..].Trim()))];
    }

    private static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (folder.EnumerateFiles("*.sln").Any() || folder.EnumerateFiles("*.slnx").Any())
            {
                return folder.FullName;
            }
        }

        throw new InvalidOperationException("No solution file above " + AppContext.BaseDirectory);
    }
}
