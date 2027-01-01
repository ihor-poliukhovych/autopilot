using Autopilot.Core.Git;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Process;

namespace Autopilot.Core.Tests.Hidden;

/// <summary>Hidden acceptance test of case c12: what was uncommitted before the regenerate commands is not part of their commit.</summary>
public sealed class GeneratedFilesUncommittedTests : IDisposable
{
    private static readonly IReadOnlyDictionary<string, string?> NoEnvironment = new Dictionary<string, string?>();

    private readonly string _repo = Path.Combine(Path.GetTempPath(), "autopilot-tests", "regen-hidden-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_repo, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort cleanup of a temp folder.
        }
    }

    private static ProcessResult Done() => new(0, string.Empty, string.Empty, string.Empty, false, TimeSpan.Zero);

    private async Task<GitClient> CreateAsync()
    {
        Directory.CreateDirectory(_repo);
        await GitAsync("init", "-q", "-b", "main");
        await GitAsync("config", "core.autocrlf", "false");
        await File.WriteAllTextAsync(Path.Combine(_repo, "SETTINGS.md"), "old\n");
        await GitAsync("add", "--all");
        await GitAsync("-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "start");
        return new GitClient(_repo, new GitIdentity("t", "t@example.com"));
    }

    private async Task<string> GitAsync(params string[] args)
    {
        var result = await GitClient.RunAsync(_repo, args);
        Assert.True(result.Succeeded, result.StandardError);
        return result.StandardOutput.Trim();
    }

    [Fact]
    public async Task A_file_that_was_uncommitted_before_the_commands_is_left_out_of_their_commit()
    {
        var git = await CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(_repo, "stray [1].cs"), "stray\n");
        Directory.CreateDirectory(Path.Combine(_repo, "extra"));
        await File.WriteAllTextAsync(Path.Combine(_repo, "extra", "b.cs"), "stray\n");

        var none = await GeneratedFiles.RunAsync(git, ["gen docs"], _repo, NoEnvironment, (_, _, _, _, _) => Task.FromResult(Done()));
        var some = await GeneratedFiles.RunAsync(git, ["gen docs"], _repo, NoEnvironment, (_, dir, _, _, _) =>
        {
            File.WriteAllText(Path.Combine(dir, "SETTINGS.md"), "new\n");
            File.WriteAllText(Path.Combine(dir, "NEW.md"), "new\n");
            return Task.FromResult(Done());
        });

        Assert.Null(none.Commit);
        Assert.NotNull(some.Commit);
        Assert.Equal(["NEW.md", "SETTINGS.md"], (await GitAsync("show", "--format=", "--name-only", "HEAD")).Split('\n', StringSplitOptions.TrimEntries));
        Assert.True(File.Exists(Path.Combine(_repo, "stray [1].cs")));
    }
}
