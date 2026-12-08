using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Process;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 816: unfinished work is saved although a merge is in progress and git refuses to abort it.</summary>
public sealed class SaveUnfinishedMergeTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly string _repo;

    public SaveUnfinishedMergeTests()
    {
        _repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(_repo);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            foreach (var file in Directory.EnumerateFiles(_temp, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_temp, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private async Task GitAsync(params string[] args)
    {
        var result = await GitClient.RunAsync(_repo, ["-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false", .. args]);
        Assert.True(result.Succeeded, result.StandardError);
    }

    private void Put(string file, string text) => File.WriteAllText(Path.Combine(_repo, file), text);

    // The process runner joins output lines with the system's line ending.
    private async Task<string> ShowAsync(string file) => (await GitClient.RunAsync(_repo, ["show", "HEAD:" + file])).StandardOutput.ReplaceLineEndings("\n");

    private async Task<bool> MergingAsync() => (await GitClient.RunAsync(_repo, ["rev-parse", "--quiet", "--verify", "MERGE_HEAD"])).Succeeded;

    // On branch autopilot/1 with a merge of main in progress: a.txt conflicts, b.txt merged cleanly.
    private async Task StartConflictingMergeAsync()
    {
        await GitAsync("init", "-q", "-b", "main");
        await GitAsync("config", "core.autocrlf", "false");
        Put("a.txt", "base\n");
        Put("b.txt", "base\n");
        await GitAsync("add", "--all");
        await GitAsync("commit", "-q", "-m", "base");
        await GitAsync("checkout", "-q", "-b", "autopilot/1");
        Put("a.txt", "task\n");
        await GitAsync("commit", "-q", "-am", "task");
        await GitAsync("checkout", "-q", "main");
        Put("a.txt", "main\n");
        Put("b.txt", "main\n");
        await GitAsync("commit", "-q", "-am", "main");
        await GitAsync("checkout", "-q", "autopilot/1");
        var (head, conflicts) = await new GitClient(_repo).StartMergeAsync(_repo, "main", "merge");
        Assert.Null(head);
        Assert.Equal(["a.txt"], conflicts);
    }

    [Fact]
    public async Task A_touched_conflicted_file_does_not_stop_the_save()
    {
        await StartConflictingMergeAsync();
        File.SetLastWriteTimeUtc(Path.Combine(_repo, "a.txt"), DateTime.UtcNow.AddMinutes(5));
        Put("new.txt", "work\n");

        var commit = await new GitClient(_repo).SaveUnfinishedWorkAsync(_repo, "unfinished");

        Assert.NotNull(commit);
        Assert.False(await MergingAsync());
        Assert.DoesNotContain("<<<<<<<", await ShowAsync("a.txt"));
        Assert.Equal("work\n", await ShowAsync("new.txt"));
    }

    [Fact]
    public async Task A_merged_file_changed_afterwards_is_saved_although_git_refuses_the_abort()
    {
        await StartConflictingMergeAsync();
        Put("b.txt", "agent\n"); // "Entry 'b.txt' not uptodate. Cannot merge."

        var commit = await new GitClient(_repo).SaveUnfinishedWorkAsync(_repo, "unfinished");

        Assert.NotNull(commit);
        Assert.False(await MergingAsync());
        Assert.Equal("agent\n", await ShowAsync("b.txt"));
        Assert.Equal("task\n", await ShowAsync("a.txt"));
    }

    private static GitClient Refusing(string repo, List<string> asked) => new(repo)
    {
        MergeAbortIntercept = args =>
        {
            asked.Add(string.Join(' ', args));
            return args[0] is "merge" or "reset" ? new ProcessResult(128, string.Empty, "error: not uptodate", string.Empty, false, TimeSpan.Zero) : null;
        },
    };

    [Fact]
    public async Task The_save_commits_when_merge_abort_and_reset_merge_both_fail()
    {
        await StartConflictingMergeAsync();
        var asked = new List<string>();

        var commit = await Refusing(_repo, asked).SaveUnfinishedWorkAsync(_repo, "unfinished");

        Assert.NotNull(commit);
        Assert.Equal(["update-index -q --refresh", "merge --abort", "reset --merge"], asked);
        Assert.False(await MergingAsync());
        Assert.DoesNotContain("<<<<<<<", await ShowAsync("a.txt"));
        Assert.Equal("main\n", await ShowAsync("b.txt"));
    }

    [Fact]
    public async Task A_save_that_cannot_commit_returns_null_with_a_warning()
    {
        await StartConflictingMergeAsync();
        File.WriteAllText(Path.Combine(_repo, ".git", "index.lock"), string.Empty);
        var warnings = new List<string>();

        var commit = await Refusing(_repo, []).SaveUnfinishedWorkAsync(_repo, "unfinished", warn: warnings.Add);

        Assert.Null(commit);
        Assert.Contains("index.lock", Assert.Single(warnings));
    }

    [Fact]
    public async Task AbortMergeAsync_falls_back_to_reset_merge()
    {
        await StartConflictingMergeAsync();
        var asked = new List<string>();
        var git = new GitClient(_repo)
        {
            MergeAbortIntercept = args =>
            {
                asked.Add(string.Join(' ', args));
                return args[0] == "merge" ? new ProcessResult(128, string.Empty, "error: not uptodate", string.Empty, false, TimeSpan.Zero) : null;
            },
        };

        await git.AbortMergeAsync(_repo);

        Assert.Equal(["update-index -q --refresh", "merge --abort", "reset --merge"], asked);
        Assert.False(await MergingAsync());
    }

    private (PoolRunner Runner, PoolService Pool, PoolStateStore State, FakeTasks Tasks) Pool(string implementMessage)
    {
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        var pool = new PoolService(workspace, "demo");
        var state = new PoolStateStore(workspace, "demo");
        var tasks = new FakeTasks();
        var runner = new PoolRunner(pool, new RunStore(workspace, "demo"), new ProjectRunLock(workspace, _ => false), "demo",
            (id, _) => Task.FromResult(new ImplementResult(id, ImplementOutcome.Failed, implementMessage, "autopilot/" + id)),
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Unattended = true },
                Master = new FakeMaster(),
                Tasks = tasks,
                State = state,
                TaskLock = new TaskRunLock(workspace, _ => false),
                Clock = TestClock.At(new DateTimeOffset(2026, 12, 6, 16, 0, 0, TimeSpan.Zero)),
                PollInterval = TimeSpan.FromMilliseconds(20),
                Wait = (_, _) => Task.CompletedTask,
            });
        return (runner, pool, state, tasks);
    }

    [Fact]
    public async Task A_usage_limit_with_a_merge_in_progress_does_not_park_the_task_as_interrupted()
    {
        await StartConflictingMergeAsync();
        Put("b.txt", "agent\n");
        var (runner, pool, state, tasks) = Pool("Claude Code reported an error (success, api_error): You've hit your 5-hour limit · resets 7pm (UTC)");
        var git = new GitClient(_repo);
        tasks.Release = async (_, ct) => await git.SaveUnfinishedWorkAsync(_repo, "unfinished", ct);
        pool.Add("1");

        await runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None).NotCrashedAsync();

        Assert.Empty(state.Parked());
        Assert.Contains(pool.List(), e => e.WorkItemId == "1");
        Assert.Equal("agent\n", await ShowAsync("b.txt"));
    }

    [Fact]
    public async Task A_git_error_of_the_leftover_cleanup_parks_with_the_transient_lock_code()
    {
        var (runner, pool, state, tasks) = Pool("unused");
        tasks.Faults["1"] = new GitException("git commit failed (exit code 128): fatal: bad object");
        pool.Add("1");

        await runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None).NotCrashedAsync();

        Assert.Equal(ParkCodes.Name(ParkCode.TransientLock), Assert.Single(state.Parked()).Code);
        Assert.Equal(0, state.Failures("1"));
    }
}
