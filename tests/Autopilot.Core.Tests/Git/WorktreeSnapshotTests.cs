using Autopilot.Core.Git;
using static Autopilot.Core.Tests.Pipeline.GreenTestStepTests;

namespace Autopilot.Core.Tests.Git;

/// <summary>What a reviewer leaves uncommitted is undone, and nothing that was there before is lost.</summary>
public sealed class WorktreeSnapshotTests : IDisposable
{
    private readonly Repo _repo = new();
    private readonly string _outside = Directory.CreateTempSubdirectory("autopilot-outside-").FullName;
    private int _pauses;
    private int _shutdowns;
    private Action _onPause = () => { };

    private GitClient Git => new(_repo.Root)
    {
        FolderRetry = new LockedFolderRetry
        {
            Attempts = 3,
            Delay = (_, _) =>
            {
                _pauses++;
                _onPause();
                return Task.CompletedTask;
            },
            ShutdownBuildServers = (_, _) =>
            {
                _shutdowns++;
                return Task.CompletedTask;
            },
        },
    };

    public void Dispose()
    {
        if (Directory.Exists(Full("held")))
        {
            SetMode("held", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        _repo.Dispose();
        Directory.Delete(_outside, recursive: true);
    }

    private string Full(string path) => Path.Combine([_repo.Root, .. path.Split('/')]);

    private void SetMode(string path, UnixFileMode mode)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(Full(path), mode);
        }
    }

    private string Read(string path) => File.ReadAllText(Full(path));

    private async Task<string> RunGitAsync(params string[] arguments)
    {
        var result = await GitClient.RunAsync(_repo.Root, arguments);
        Assert.True(result.Succeeded, result.StandardError);
        return result.StandardOutput.Trim();
    }

    private Task InitAsync() => _repo.InitAsync(new Dictionary<string, string>
    {
        [".gitignore"] = "bin/\n.env\n",
        ["src/a.txt"] = "a\n",
        ["src/c.txt"] = "c\n",
        ["readme.md"] = "readme\n",
    });

    /// <summary>Takes a snapshot, lets the reviewer act and restores.</summary>
    private async Task<WorktreeCleanup> ReviewAsync(Action reviewer, long copyLimit = WorktreeSnapshot.DefaultCopyLimit)
    {
        using var snapshot = await WorktreeSnapshot.TakeAsync(Git, _repo.Root, copyLimit: copyLimit);
        reviewer();
        return await snapshot.RestoreAsync();
    }

    [Fact]
    public async Task A_changed_tracked_file_is_not_deleted_when_git_cannot_lock_the_index()
    {
        await InitAsync();

        var cleanup = await ReviewAsync(() =>
        {
            _repo.Write("src/a.txt", "changed\n");
            _repo.Write("dist/new.js", "x");
            _repo.Write(".git/index.lock", string.Empty);
        });

        Assert.Equal("changed\n", Read("src/a.txt"));
        Assert.Equal(["src/a.txt"], cleanup.Stayed);
        Assert.Equal(["dist/new.js"], cleanup.Undone);
        Assert.Contains("index.lock", cleanup.Line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_tracked_file_named_like_a_git_pathspec_comes_back()
    {
        if (OperatingSystem.IsWindows()) return; // Windows allows no ':' in a file name.
        await InitAsync();
        _repo.Write(":(x)y.txt", "mine\n");
        await RunGitAsync("add", "--all");
        await RunGitAsync("commit", "--quiet", "-m", "odd name");

        var cleanup = await ReviewAsync(() => _repo.Write(":(x)y.txt", "changed\n"));

        Assert.Equal("mine\n", Read(":(x)y.txt"));
        Assert.Equal([":(x)y.txt"], cleanup.Undone);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_folder_replaced_by_a_file_or_a_link_of_its_name_comes_back(bool link)
    {
        if (link && OperatingSystem.IsWindows()) return; // A link needs a privilege there.
        await InitAsync();
        File.WriteAllText(Path.Combine(_outside, "c.txt"), "outside\n");

        var cleanup = await ReviewAsync(() =>
        {
            Directory.Delete(Full("src"), recursive: true);
            if (link)
            {
                Directory.CreateSymbolicLink(Full("src"), _outside);
            }
            else
            {
                _repo.Write("src", "a file now");
            }
        });

        Assert.Equal("a\n", Read("src/a.txt"));
        Assert.Equal("c\n", Read("src/c.txt"));
        Assert.Empty(cleanup.Stayed);
        Assert.Equal("outside\n", File.ReadAllText(Path.Combine(_outside, "c.txt")));
        Assert.Equal(string.Empty, await RunGitAsync("status", "--porcelain"));
    }

    [Fact]
    public async Task Files_that_a_changed_or_a_new_gitignore_hides_are_removed_too()
    {
        await InitAsync();

        var cleanup = await ReviewAsync(() =>
        {
            _repo.Write(".gitignore", "bin/\n.env\ndist/\n");
            _repo.Write("dist/app.js", "x");
            _repo.Write("site/.gitignore", "out/\n");
            _repo.Write("site/out/.gitignore", "deep/\n");
            _repo.Write("site/out/deep/page.html", "x");
        });

        Assert.Empty(cleanup.Stayed);
        Assert.False(Directory.Exists(Full("dist")));
        Assert.False(Directory.Exists(Full("site")));
        Assert.Equal(string.Empty, await RunGitAsync("status", "--porcelain"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_file_that_was_ignored_before_is_not_deleted_when_the_reviewer_makes_it_visible(bool staged)
    {
        await InitAsync();
        _repo.Write(".env", "KEY=mine\n");
        _repo.Write("bin/tool/cache", "cached");

        var cleanup = await ReviewAsync(() =>
        {
            _repo.Write(".gitignore", "nothing\n");
            if (staged)
            {
                GitClient.RunAsync(_repo.Root, ["add", "--all"]).GetAwaiter().GetResult();
            }
        });

        Assert.Equal("KEY=mine\n", Read(".env"));
        Assert.Equal("cached", Read("bin/tool/cache"));
        Assert.Equal([".gitignore"], cleanup.Undone);
        Assert.Equal(string.Empty, await RunGitAsync("status", "--porcelain"));
    }

    [Fact]
    public async Task A_path_that_cannot_be_deleted_for_lack_of_rights_is_named_and_the_rest_is_cleaned_without_a_retry()
    {
        if (OperatingSystem.IsWindows()) return; // The folder mode that refuses the deletion is a Unix one.
        await InitAsync();

        var cleanup = await ReviewAsync(() =>
        {
            _repo.Write("held/one.txt", "x");
            _repo.Write("held/two.txt", "x");
            SetMode("held", UnixFileMode.UserRead | UnixFileMode.UserExecute);
            _repo.Write("new.txt", "x");
            _repo.Write("src/a.txt", "changed\n");
        });

        Assert.Equal(["held/one.txt", "held/two.txt"], cleanup.Stayed.Order(StringComparer.Ordinal));
        Assert.Contains("held/one.txt", cleanup.Line, StringComparison.Ordinal);
        Assert.False(File.Exists(Full("new.txt")));
        Assert.Equal("a\n", Read("src/a.txt"));
        Assert.Equal(0, _pauses);
        Assert.Equal(0, _shutdowns);
    }

    [Fact]
    public async Task An_unreadable_folder_does_not_stop_the_cleanup_of_the_other_paths()
    {
        if (OperatingSystem.IsWindows()) return; // The folder mode that refuses the read is a Unix one.
        await InitAsync();

        try
        {
            var cleanup = await ReviewAsync(() =>
            {
                // A tracked file becomes a folder that cannot be read: git cannot tell whether it is free.
                File.Delete(Full("src/a.txt"));
                _repo.Write("src/a.txt/inner.txt", "x");
                SetMode("src/a.txt", UnixFileMode.None);
                _repo.Write("readme.md", "changed\n");
                _repo.Write("dist/new.js", "x");
            });

            Assert.Equal("readme\n", Read("readme.md"));
            Assert.False(File.Exists(Full("dist/new.js")));
            Assert.Contains("src/a.txt", cleanup.Stayed);
            Assert.DoesNotContain("readme.md", cleanup.Stayed);
        }
        finally
        {
            if (Directory.Exists(Full("src/a.txt")))
            {
                SetMode("src/a.txt", UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    [Fact]
    public async Task A_path_that_is_released_during_the_retries_is_deleted()
    {
        await InitAsync();
        _repo.Write("notes.txt", "mine");
        var held = new List<FileStream>();
        _onPause = () => held.ForEach(h => h.Dispose());

        var cleanup = await ReviewAsync(() =>
        {
            _repo.Write("held/one.txt", "x");
            _repo.Write("notes.txt", "changed");
            // Windows refuses to delete an open file. Other systems delete it, so there the held file is the copy the cleanup has to read.
            held.Add(new FileStream(Full("held/one.txt"), FileMode.Open, FileAccess.Read, FileShare.Read));
            held.Add(HoldTheCopy());
        });

        held.ForEach(h => h.Dispose());
        Assert.Empty(cleanup.Stayed);
        Assert.False(Directory.Exists(Full("held")));
        Assert.Equal(1, _pauses);
    }

    [Fact]
    public async Task An_earlier_file_comes_back_when_its_copy_is_released_during_the_retries()
    {
        await InitAsync();
        _repo.Write("notes.txt", "mine");
        FileStream? held = null;
        _onPause = () => held?.Dispose();

        var cleanup = await ReviewAsync(() =>
        {
            File.Delete(Full("notes.txt"));
            held = HoldTheCopy();
        });

        held?.Dispose();
        Assert.Empty(cleanup.Stayed);
        Assert.Equal("mine", Read("notes.txt"));
        Assert.Equal(1, _pauses);
        Assert.Equal(1, _shutdowns);
    }

    private FileStream HoldTheCopy() =>
        new(Assert.Single(Directory.EnumerateFiles(Assert.Single(Directory.EnumerateDirectories(Full(".git"), "autopilot-snapshot-*")))), FileMode.Open, FileAccess.Read, FileShare.None);

    [Theory]
    [InlineData(".env", "env.txt")]
    [InlineData(".env", "src/a.txt")]
    [InlineData(".env", "notes.txt")]
    [InlineData("data/work.txt", "work.txt")]
    [InlineData("data", "data2")]
    public async Task An_ignored_file_the_reviewer_moved_is_moved_back_and_the_rest_is_cleaned(string from, string to)
    {
        await InitAsync();
        _repo.Write(".git/info/exclude", "data/\n");
        _repo.Write(".env", "KEY=mine\n");
        _repo.Write("data/work.txt", "ignored work\n");
        _repo.Write("data/deep/more.txt", "more ignored work\n");
        _repo.Write("notes.txt", "notes\n");

        var cleanup = await ReviewAsync(() =>
        {
            if (Directory.Exists(Full(from)))
            {
                Directory.Move(Full(from), Full(to));
            }
            else
            {
                File.Move(Full(from), Full(to), overwrite: true);
            }

            _repo.Write("other.txt", "junk");
        });

        Assert.Equal("KEY=mine\n", Read(".env"));
        Assert.Equal("ignored work\n", Read("data/work.txt"));
        Assert.Equal("more ignored work\n", Read("data/deep/more.txt"));
        Assert.Equal("notes\n", Read("notes.txt"));
        Assert.Equal("a\n", Read("src/a.txt"));
        Assert.Empty(cleanup.Stayed);
        Assert.Contains($"{to}{(from == "data" ? "/work.txt" : string.Empty)} was the ignored file {from}", cleanup.Line, StringComparison.Ordinal);
        Assert.DoesNotContain("KEY", cleanup.Line, StringComparison.Ordinal);
        Assert.Equal("?? notes.txt", await RunGitAsync("status", "--porcelain"));
    }

    [Theory]
    [InlineData("env.txt")]
    [InlineData("src/a.txt")]
    [InlineData("notes.txt")]
    public async Task A_moved_ignored_file_stays_where_it_is_when_a_new_file_has_its_place(string to)
    {
        await InitAsync();
        _repo.Write(".env", "KEY=mine\n");
        _repo.Write("notes.txt", "notes\n");

        var cleanup = await ReviewAsync(() =>
        {
            File.Move(Full(".env"), Full(to), overwrite: true);
            _repo.Write(".env", "a new one\n");
            _repo.Write("other.txt", "junk");
        });

        Assert.Equal("KEY=mine\n", Read(to));
        Assert.Equal("a new one\n", Read(".env"));
        Assert.Equal([to], cleanup.Stayed);
        Assert.Contains($"{to} may be the ignored file .env", cleanup.Line, StringComparison.Ordinal);
        Assert.False(File.Exists(Full("other.txt")));
    }

    [Fact]
    public async Task Nothing_is_moved_back_when_two_files_look_like_the_ignored_one()
    {
        await InitAsync();
        _repo.Write(".env", "KEY=mine\n");

        var cleanup = await ReviewAsync(() =>
        {
            File.Move(Full(".env"), Full("one.txt"));
            _repo.Write("two.txt", "KEY=fake\n");
            File.SetLastWriteTimeUtc(Full("two.txt"), File.GetLastWriteTimeUtc(Full("one.txt")));
        });

        Assert.False(File.Exists(Full(".env")));
        Assert.Equal("KEY=mine\n", Read("one.txt"));
        Assert.Equal(["one.txt", "two.txt"], cleanup.Stayed.Order(StringComparer.Ordinal));
        Assert.Contains(".env", cleanup.Line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_moved_folder_of_files_that_look_the_same_is_moved_back_by_the_ends_of_their_paths()
    {
        await InitAsync();
        _repo.Write(".git/info/exclude", "data/\n");
        string[] files = ["d1/x.txt", "d2/x.txt", "d2/y.txt", "z.txt"];
        foreach (var file in files)
        {
            _repo.Write("data/" + file, file.PadRight(10)); // the same size
            File.SetLastWriteTimeUtc(Full("data/" + file), new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc));
        }

        var cleanup = await ReviewAsync(() => Directory.Move(Full("data"), Full("data2")));

        Assert.Empty(cleanup.Stayed);
        Assert.All(files, file => Assert.Equal(file.PadRight(10), Read("data/" + file)));
        Assert.False(Directory.Exists(Full("data2")));
    }

    [Fact]
    public async Task Everything_stays_and_is_named_when_an_ignored_file_is_gone_and_not_found()
    {
        await InitAsync();
        _repo.Write(".env", "KEY=mine\n");

        var cleanup = await ReviewAsync(() =>
        {
            // Moved over a tracked file and edited there: size and time are new.
            File.Move(Full(".env"), Full("src/a.txt"), overwrite: true);
            _repo.Write("src/a.txt", "KEY=mine\nedited\n");
            _repo.Write("other.txt", "x");
        });

        Assert.Equal("KEY=mine\nedited\n", Read("src/a.txt"));
        Assert.Equal(["other.txt", "src/a.txt"], cleanup.Stayed.Order(StringComparer.Ordinal));
        Assert.Contains("gone (.env)", cleanup.Line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_ignored_file_that_a_changed_gitignore_hides_under_a_new_name_is_moved_back()
    {
        await InitAsync();
        _repo.Write(".env", "KEY=mine\n");

        var cleanup = await ReviewAsync(() =>
        {
            File.Move(Full(".env"), Full("env.txt"));
            _repo.Write(".gitignore", "env.txt\n");
            _repo.Write("other.txt", "junk");
        });

        Assert.Equal("KEY=mine\n", Read(".env"));
        Assert.Empty(cleanup.Stayed);
        Assert.Equal(string.Empty, await RunGitAsync("status", "--porcelain"));
    }

    [Fact]
    public async Task A_copy_of_an_ignored_file_that_is_still_there_is_deleted()
    {
        await InitAsync();
        _repo.Write(".env", "KEY=mine\n");

        var cleanup = await ReviewAsync(() =>
        {
            File.Copy(Full(".env"), Full("env.txt"));
            File.SetLastWriteTimeUtc(Full("env.txt"), File.GetLastWriteTimeUtc(Full(".env")));
        });

        Assert.Equal("KEY=mine\n", Read(".env"));
        Assert.Equal(["env.txt"], cleanup.Undone);
        Assert.False(File.Exists(Full("env.txt")));
    }

    [Theory]
    [InlineData("coverage.xml")]
    [InlineData("native/m.o")]
    [InlineData("web/dist/app-1a2b.js")]
    [InlineData("logs/run.log")]
    public async Task A_deleted_build_or_run_output_does_not_switch_the_cleanup_off(string output)
    {
        await InitAsync();
        _repo.Write(".git/info/exclude", "coverage.xml\n*.o\ndist/\n*.log\n");
        _repo.Write(output, "made by a build");

        var cleanup = await ReviewAsync(() =>
        {
            File.Delete(Full(output));
            _repo.Write("other.txt", "junk");
        });

        Assert.False(File.Exists(Full("other.txt")));
        Assert.Equal(["other.txt"], cleanup.Undone);
    }

    [Fact]
    public async Task A_clean_of_build_output_does_not_switch_the_cleanup_off()
    {
        await InitAsync();
        _repo.Write("bin/tool/cache", "cached");

        var cleanup = await ReviewAsync(() =>
        {
            Directory.Delete(Full("bin"), recursive: true);
            _repo.Write("other.txt", "junk");
        });

        Assert.False(File.Exists(Full("other.txt")));
        Assert.Equal(["other.txt"], cleanup.Undone);
    }

    [Fact]
    public async Task After_a_kill_during_the_review_the_next_save_of_unfinished_work_names_what_the_reviewer_left()
    {
        await InitAsync();
        _repo.Write("mine.txt", "implementer work\n");
        var warnings = new List<string>();

        // No restore and no dispose: the process was killed.
        _ = await WorktreeSnapshot.TakeAsync(Git, _repo.Root);
        _repo.Write("reviewer.txt", "left by the reviewer\n");
        var commit = await Git.SaveUnfinishedWorkAsync(_repo.Root, "save unfinished work", warn: warnings.Add);

        Assert.NotNull(commit);
        var message = await RunGitAsync("log", "-1", "--format=%B");
        Assert.Contains("reviewer.txt", message, StringComparison.Ordinal);
        Assert.DoesNotContain("mine.txt", message, StringComparison.Ordinal);
        Assert.Contains(warnings, w => w.Contains("reviewer.txt", StringComparison.Ordinal));
        Assert.Equal(string.Empty, await RunGitAsync("status", "--porcelain"));
        // The marker lives in git's folder, never in the tree; it is gone after the save.
        Assert.DoesNotContain(".git", await RunGitAsync("show", "--name-only", "--format=", "HEAD"), StringComparison.Ordinal);

        _repo.Write("later.txt", "x");
        await Git.SaveUnfinishedWorkAsync(_repo.Root, "save again", warn: warnings.Add);
        Assert.Single(warnings);
    }

    [Fact]
    public async Task After_a_kill_a_file_beside_an_earlier_one_in_a_new_folder_is_named()
    {
        await InitAsync();
        _repo.Write("notes/mine.txt", "implementer work\n");
        var warnings = new List<string>();

        _ = await WorktreeSnapshot.TakeAsync(Git, _repo.Root);
        _repo.Write("notes/reviewer.txt", "left by the reviewer\n");
        await Git.SaveUnfinishedWorkAsync(_repo.Root, "save unfinished work", warn: warnings.Add);

        var message = await RunGitAsync("log", "-1", "--format=%B");
        Assert.EndsWith(": notes/reviewer.txt", message, StringComparison.Ordinal);
        Assert.EndsWith(": notes/reviewer.txt", Assert.Single(warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task After_a_kill_a_file_name_adds_no_line_to_the_commit_message_and_the_trailer_stays_last()
    {
        if (OperatingSystem.IsWindows()) return; // Windows allows no line break in a file name.
        await InitAsync();
        var warnings = new List<string>();

        _ = await WorktreeSnapshot.TakeAsync(Git, _repo.Root);
        _repo.Write("a\n\nFixes: #12", "x");
        await Git.SaveUnfinishedWorkAsync(_repo.Root, CommitMessages.Unfinished("conventional", "7"), warn: warnings.Add);

        Assert.Equal("Refs: #7", await RunGitAsync("log", "-1", "--format=%(trailers)"));
        var lines = (await RunGitAsync("log", "-1", "--format=%B")).Split('\n');
        Assert.Equal(5, lines.Length);
        Assert.Contains("a\\n\\nFixes: #12", lines[2], StringComparison.Ordinal);
        Assert.DoesNotContain('\n', Assert.Single(warnings));
    }

    [Fact]
    public async Task A_repository_the_reviewer_made_is_deleted_and_its_links_are_not_followed()
    {
        await InitAsync();
        var kept = Path.Combine(_outside, "kept.txt");
        File.WriteAllText(kept, "outside");
        File.SetAttributes(kept, FileAttributes.ReadOnly);

        var cleanup = await ReviewAsync(() =>
        {
            Directory.CreateDirectory(Full("clone"));
            GitClient.RunAsync(Full("clone"), ["init", "--quiet"]).GetAwaiter().GetResult();
            _repo.Write("clone/read-only.txt", "x");
            File.SetAttributes(Full("clone/read-only.txt"), FileAttributes.ReadOnly);
            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateSymbolicLink(Full("clone/link"), _outside);
            }
        });

        var stillReadOnly = File.GetAttributes(kept).HasFlag(FileAttributes.ReadOnly);
        File.SetAttributes(kept, FileAttributes.Normal);
        Assert.Equal(["clone/"], cleanup.Undone);
        Assert.False(Directory.Exists(Full("clone")));
        Assert.True(stillReadOnly);
        Assert.Equal("outside", File.ReadAllText(kept));
    }

    [Fact]
    public async Task A_folder_with_earlier_files_stays_when_the_reviewer_makes_it_a_repository()
    {
        await InitAsync();
        _repo.Write("notes/mine.txt", "mine");

        var cleanup = await ReviewAsync(() => GitClient.RunAsync(Full("notes"), ["init", "--quiet"]).GetAwaiter().GetResult());

        Assert.Equal("mine", Read("notes/mine.txt"));
        Assert.Equal(["notes/"], cleanup.Stayed);
    }

    [Fact]
    public async Task Install_folders_are_left_out_of_the_snapshot_and_of_the_cleanup()
    {
        await InitAsync();
        _repo.Write("web/node_modules/lib/index.js", "0123456789");
        _repo.Write("notes.txt", "mine");

        // The limit has room for notes.txt only, so a counted install folder would leave it without a copy.
        var cleanup = await ReviewAsync(() =>
        {
            _repo.Write("web/node_modules/lib/index.js", "changed");
            _repo.Write("web/node_modules/lib/new.js", "x");
            _repo.Write("notes.txt", "changed");
        }, copyLimit: 4);

        Assert.Equal("mine", Read("notes.txt"));
        Assert.Equal(["notes.txt"], cleanup.Undone);
        Assert.Empty(cleanup.Stayed);
        Assert.Equal("changed", Read("web/node_modules/lib/index.js"));
        Assert.True(File.Exists(Full("web/node_modules/lib/new.js")));
    }

    [Fact]
    public async Task A_moved_file_that_was_too_large_to_copy_is_not_deleted_and_is_named()
    {
        await InitAsync();
        _repo.Write("data.bin", "0123456789");
        _repo.Write("more.bin", "0123456789");

        var cleanup = await ReviewAsync(() =>
        {
            File.Move(Full("data.bin"), Full("moved.bin"));
            File.Move(Full("more.bin"), Full("src/a.txt"), overwrite: true);
        }, copyLimit: 4);

        Assert.Equal("0123456789", Read("moved.bin"));
        Assert.Equal("0123456789", Read("src/a.txt"));
        Assert.Equal(["data.bin", "more.bin", "moved.bin", "src/a.txt"], cleanup.Stayed.Order(StringComparer.Ordinal));
        Assert.Contains("could not be copied", cleanup.Line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_unreadable_file_and_a_dangling_link_do_not_stop_the_cleanup()
    {
        if (OperatingSystem.IsWindows()) return; // File modes and links without a privilege are Unix ones.
        await InitAsync();
        _repo.Write("secret.txt", "mine");
        SetMode("secret.txt", UnixFileMode.None);
        File.CreateSymbolicLink(Full("dangling"), "nowhere");

        var cleanup = await ReviewAsync(() => _repo.Write("dist/new.js", "x"));

        SetMode("secret.txt", UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Equal(["dist/new.js"], cleanup.Undone);
        Assert.Empty(cleanup.Stayed);
        Assert.Equal("mine", Read("secret.txt"));
        Assert.Equal("nowhere", new FileInfo(Full("dangling")).LinkTarget);
    }

    [Fact]
    public async Task What_was_uncommitted_before_the_review_is_as_it_was()
    {
        await InitAsync();
        _repo.Write("src/a.txt", "edited by the task\n");
        File.Delete(Full("src/c.txt"));
        _repo.Write("notes/new.txt", "new\n");
        _repo.Write("notes/gone.txt", "gone\n");
        _repo.Write("untouched.txt", "untouched\n");
        _repo.Write("staged.txt", "staged\n");
        await RunGitAsync("add", "staged.txt");

        var cleanup = await ReviewAsync(() =>
        {
            _repo.Write("src/a.txt", "reviewer\n");
            _repo.Write("src/c.txt", "reviewer\n");
            Directory.Delete(Full("notes"), recursive: true);
            _repo.Write("notes", "a file now");
            _repo.Write("staged.txt", "reviewer\n");
        });

        Assert.Equal("edited by the task\n", Read("src/a.txt"));
        Assert.False(File.Exists(Full("src/c.txt")));
        Assert.Equal("new\n", Read("notes/new.txt"));
        Assert.Equal("gone\n", Read("notes/gone.txt"));
        Assert.Equal("untouched\n", Read("untouched.txt"));
        Assert.Equal("staged\n", Read("staged.txt"));
        Assert.Empty(cleanup.Stayed);
        Assert.DoesNotContain("untouched.txt", cleanup.Undone);
        Assert.Empty(Directory.EnumerateFileSystemEntries(Full(".git"), "autopilot-snapshot-*"));
    }

    [Fact]
    public async Task A_deleted_tracked_file_comes_back_and_staged_changes_are_undone()
    {
        await InitAsync();

        var cleanup = await ReviewAsync(() =>
        {
            File.Delete(Full("readme.md"));
            _repo.Write("src/a.txt", "changed\n");
            _repo.Write("dist/new.js", "x");
            GitClient.RunAsync(_repo.Root, ["add", "--all"]).GetAwaiter().GetResult();
            GitClient.RunAsync(_repo.Root, ["rm", "--cached", "--quiet", "src/c.txt"]).GetAwaiter().GetResult();
        });

        Assert.Equal("readme\n", Read("readme.md"));
        Assert.Equal("a\n", Read("src/a.txt"));
        Assert.Equal("c\n", Read("src/c.txt"));
        Assert.False(Directory.Exists(Full("dist")));
        Assert.Empty(cleanup.Stayed);
        Assert.Equal(string.Empty, await RunGitAsync("status", "--porcelain"));
    }

    [Fact]
    public async Task Earlier_files_come_back_as_what_they_were_and_never_through_a_link()
    {
        if (OperatingSystem.IsWindows()) return; // File modes and links without a privilege are Unix ones.
        await InitAsync();
        const UnixFileMode Script = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupWrite;
        var target = Path.Combine(_outside, "target.txt");
        File.WriteAllText(target, "outside");
        _repo.Write("run.sh", "echo\n");
        SetMode("run.sh", Script);
        _repo.Write("mode.sh", "echo\n");
        SetMode("mode.sh", Script);
        _repo.Write("plain.txt", "mine");
        _repo.Write("tools/inner.txt", "mine");
        File.CreateSymbolicLink(Full("link"), "src/a.txt");

        var cleanup = await ReviewAsync(() =>
        {
            File.Delete(Full("run.sh"));
            SetMode("mode.sh", UnixFileMode.UserRead);
            File.Delete(Full("plain.txt"));
            File.CreateSymbolicLink(Full("plain.txt"), target);
            Directory.Delete(Full("tools"), recursive: true);
            Directory.CreateSymbolicLink(Full("tools"), _outside);
            File.Delete(Full("link"));
            _repo.Write("link", "a file now");
        });

        Assert.Equal(Script, File.GetUnixFileMode(Full("run.sh")));
        Assert.Equal(Script, File.GetUnixFileMode(Full("mode.sh")));
        Assert.Null(new FileInfo(Full("plain.txt")).LinkTarget);
        Assert.Equal("mine", Read("plain.txt"));
        Assert.Null(new FileInfo(Full("tools")).LinkTarget);
        Assert.Equal("mine", Read("tools/inner.txt"));
        Assert.Equal("src/a.txt", new FileInfo(Full("link")).LinkTarget);
        Assert.Equal("a\n", Read("src/a.txt"));
        Assert.Equal("outside", File.ReadAllText(target));
        Assert.Equal([target], Directory.EnumerateFileSystemEntries(_outside));
        Assert.Empty(cleanup.Stayed);
    }

    [Fact]
    public async Task An_earlier_file_that_cannot_be_put_back_is_named_and_its_copy_is_kept()
    {
        await InitAsync();
        _repo.Write("notes.txt", "mine");

        var cleanup = await ReviewAsync(() =>
        {
            File.Delete(Full("notes.txt"));
            _repo.Write("notes.txt/node_modules/lib.js", "x");
        });

        Assert.Equal(["notes.txt"], cleanup.Stayed);
        Assert.NotNull(cleanup.Copies);
        Assert.Contains(cleanup.Copies, cleanup.Line, StringComparison.Ordinal);
        Assert.Equal("mine", File.ReadAllText(Assert.Single(Directory.EnumerateFiles(cleanup.Copies))));
    }

    [Fact]
    public async Task Nothing_is_undone_after_HEAD_moved_because_work_of_the_task_may_look_new()
    {
        await InitAsync();
        _repo.Write("work.txt", "the task's work\n");
        await RunGitAsync("add", "--all");
        await RunGitAsync("commit", "--quiet", "-m", "work");

        var cleanup = await ReviewAsync(() => GitClient.RunAsync(_repo.Root, ["reset", "--quiet", "HEAD~1"]).GetAwaiter().GetResult());

        Assert.Equal("the task's work\n", Read("work.txt"));
        Assert.Contains("HEAD moved", cleanup.Line, StringComparison.Ordinal);
    }

    [Fact]
    public void The_log_line_names_ten_paths_at_most_and_stays_one_line()
    {
        var many = Enumerable.Range(1, 12).Select(n => $"f{n}").ToList();

        var line = new WorktreeCleanup(many, ["a\nb\r\u2028c"], "git said\nno", null).Line;

        Assert.Equal("removed or restored: f1, f2, f3, f4, f5, f6, f7, f8, f9, f10 and 2 more; not undone, so the next commit may contain it: a\\nb\\r\\u2028c; git said\\nno", line);
        Assert.Null(new WorktreeCleanup([], [], null, null).Line);
    }
}
