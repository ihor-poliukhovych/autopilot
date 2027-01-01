using Autopilot.Core.Git;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Process;

namespace Autopilot.Core.Tests.Pipeline;

/// <summary>commands.regenerate (#659): changed generated files are committed on their own; a failed command becomes a finding. A fake runner starts no process.</summary>
public sealed class GeneratedFilesTests : IDisposable
{
    private static readonly IReadOnlyDictionary<string, string?> NoEnvironment = new Dictionary<string, string?>();

    private readonly string _repo = Path.Combine(Path.GetTempPath(), "autopilot-tests", "regen-" + Guid.NewGuid().ToString("N")[..8]);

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

    private static ProcessResult Done(int exit) => new(exit, string.Empty, exit == 0 ? string.Empty : "boom", exit == 0 ? string.Empty : "boom", false, TimeSpan.Zero);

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
    public async Task A_changed_generated_file_is_committed_on_its_own_with_the_environment_of_the_command()
    {
        var git = await CreateAsync();
        var calls = new List<(string Command, string? Flag)>();

        var outcome = await GeneratedFiles.RunAsync(git, ["UPDATE_DOCS=1 gen docs"], _repo, NoEnvironment, (command, dir, environment, _, _) =>
        {
            calls.Add((command, environment.GetValueOrDefault("UPDATE_DOCS")));
            File.WriteAllText(Path.Combine(dir, "SETTINGS.md"), "new\n");
            return Task.FromResult(Done(0));
        });

        Assert.Equal([("gen docs", "1")], calls);
        Assert.Empty(outcome.Failures);
        Assert.NotNull(outcome.Commit);
        Assert.Equal("chore(docs): regenerate reference files", await GitAsync("log", "-1", "--format=%s"));
        Assert.Equal(string.Empty, await GitAsync("status", "--porcelain"));
    }

    [Fact]
    public async Task Unchanged_files_make_no_commit_and_no_commands_make_no_call()
    {
        var git = await CreateAsync();
        var head = await GitAsync("rev-parse", "HEAD");

        var same = await GeneratedFiles.RunAsync(git, ["gen docs"], _repo, NoEnvironment, (_, _, _, _, _) => Task.FromResult(Done(0)));
        var none = await GeneratedFiles.RunAsync(git, [], _repo, NoEnvironment, (_, _, _, _, _) => throw new InvalidOperationException("must not run"));

        Assert.Null(same.Commit);
        Assert.Empty(same.Failures);
        Assert.Null(none.Commit);
        Assert.Equal(head, await GitAsync("rev-parse", "HEAD"));
    }

    [Fact]
    public async Task What_was_uncommitted_before_the_commands_is_left_out_of_the_commit()
    {
        var git = await CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(_repo, "stray [1].cs"), "stray\n");
        Directory.CreateDirectory(Path.Combine(_repo, "extra"));
        await File.WriteAllTextAsync(Path.Combine(_repo, "extra", "b.cs"), "stray\n");

        var none = await GeneratedFiles.RunAsync(git, ["gen docs"], _repo, NoEnvironment, (_, _, _, _, _) => Task.FromResult(Done(0)));
        var some = await GeneratedFiles.RunAsync(git, ["gen docs"], _repo, NoEnvironment, (_, dir, _, _, _) =>
        {
            File.WriteAllText(Path.Combine(dir, "SETTINGS.md"), "new\n");
            File.WriteAllText(Path.Combine(dir, "NEW.md"), "new\n");
            return Task.FromResult(Done(0));
        });

        Assert.Null(none.Commit);
        Assert.NotNull(some.Commit);
        Assert.Equal(["NEW.md", "SETTINGS.md"], (await GitAsync("show", "--format=", "--name-only", "HEAD")).Split('\n', StringSplitOptions.TrimEntries));
        Assert.True(File.Exists(Path.Combine(_repo, "stray [1].cs")));
    }

    [Fact]
    public async Task A_changed_file_that_a_command_changes_again_and_a_new_file_in_an_uncommitted_folder_are_left_out()
    {
        var git = await CreateAsync();
        await File.WriteAllTextAsync(Path.Combine(_repo, "SETTINGS.md"), "stray\n");
        Directory.CreateDirectory(Path.Combine(_repo, "extra"));
        await File.WriteAllTextAsync(Path.Combine(_repo, "extra", "a.cs"), "stray\n");

        var outcome = await GeneratedFiles.RunAsync(git, ["gen docs"], _repo, NoEnvironment, (_, dir, _, _, _) =>
        {
            File.AppendAllText(Path.Combine(dir, "SETTINGS.md"), "new\n");
            File.WriteAllText(Path.Combine(dir, "extra", "b.cs"), "new\n");
            File.WriteAllText(Path.Combine(dir, "NEW.md"), "new\n");
            return Task.FromResult(Done(0));
        });

        Assert.NotNull(outcome.Commit);
        Assert.Equal("NEW.md", await GitAsync("show", "--format=", "--name-only", "HEAD"));
    }

    [Fact]
    public async Task A_commit_hook_that_adds_a_left_out_file_undoes_the_commit()
    {
        var git = await CreateAsync();
        var head = await GitAsync("rev-parse", "HEAD");
        var hook = Path.Combine(_repo, ".git", "hooks", "pre-commit");
        Directory.CreateDirectory(Path.GetDirectoryName(hook)!);
        await File.WriteAllTextAsync(hook, "#!/bin/sh\ngit add -A\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await File.WriteAllTextAsync(Path.Combine(_repo, "stray.cs"), "stray\n");

        var error = await Assert.ThrowsAsync<GitException>(() => GeneratedFiles.RunAsync(git, ["gen docs"], _repo, NoEnvironment, (_, dir, _, _, _) =>
        {
            File.WriteAllText(Path.Combine(dir, "SETTINGS.md"), "new\n");
            return Task.FromResult(Done(0));
        }));

        Assert.Contains("stray.cs", error.Message, StringComparison.Ordinal);
        Assert.Equal(head, await GitAsync("rev-parse", "HEAD"));
    }

    [Fact]
    public async Task Discarded_changes_leave_nothing_behind_that_a_new_ignore_file_hides()
    {
        var git = await CreateAsync();
        var head = await GitAsync("rev-parse", "HEAD");
        void Write(string path, string text)
        {
            var full = Path.Combine(_repo, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }

        Write(".git/info/exclude", "obj/\n");
        Write("SETTINGS.md", "changed\n");
        Write("src/.gitignore", "Hidden.cs\ndeep/.gitignore\n");
        Write("src/Hidden.cs", "x\n");
        Write("src/deep/.gitignore", "Deeper.cs\n");
        Write("src/deep/Deeper.cs", "x\n");
        Write("obj/kept.txt", "x\n");
        Write("node_modules/x/index.js", "x\n");
        Directory.CreateDirectory(Path.Combine(_repo, "inner"));
        await GitClient.RunAsync(Path.Combine(_repo, "inner"), ["init", "-q"]);

        // HEAD no longer on the branch, and the branch moved.
        var moved = await GitAsync("-c", "user.name=t", "-c", "user.email=t@example.com", "commit-tree", "HEAD^{tree}", "-p", "HEAD", "-m", "moved");
        await GitAsync("update-ref", "--no-deref", "HEAD", moved);
        await GitAsync("update-ref", "refs/heads/main", moved);

        await git.DiscardChangesAsync(_repo, "main", head);

        Assert.Equal("refs/heads/main", await GitAsync("symbolic-ref", "HEAD"));
        Assert.Equal(head, await GitAsync("rev-parse", "main"));

        Assert.Equal("old\n", await File.ReadAllTextAsync(Path.Combine(_repo, "SETTINGS.md")));
        Assert.False(Directory.Exists(Path.Combine(_repo, "src")));
        Assert.False(Directory.Exists(Path.Combine(_repo, "inner")));
        Assert.True(File.Exists(Path.Combine(_repo, "obj", "kept.txt")));
        Assert.True(File.Exists(Path.Combine(_repo, "node_modules", "x", "index.js")));
    }

    [Fact]
    public async Task A_failed_command_is_named_in_a_failure_and_the_other_commands_still_run()
    {
        var git = await CreateAsync();
        var ran = new List<string>();

        var outcome = await GeneratedFiles.RunAsync(git, ["bad cmd", "good cmd"], _repo, NoEnvironment, (command, dir, _, _, _) =>
        {
            ran.Add(command);
            if (command == "good cmd")
            {
                File.WriteAllText(Path.Combine(dir, "SETTINGS.md"), "new\n");
            }

            return Task.FromResult(Done(command == "bad cmd" ? 3 : 0));
        });

        Assert.Equal(["bad cmd", "good cmd"], ran);
        var failure = Assert.Single(outcome.Failures);
        Assert.Contains("\"bad cmd\"", failure, StringComparison.Ordinal);
        Assert.Contains("exit code 3", failure, StringComparison.Ordinal);
        Assert.NotNull(outcome.Commit);
    }
}
