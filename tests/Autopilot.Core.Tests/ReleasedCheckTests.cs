using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 900 (ADR 0110, section 4): the released check closes released tasks and writes the events, with no agent run.</summary>
public sealed class ReleasedCheckTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly string _repo;
    private readonly Ws _workspace;
    private readonly LocalTaskService _tasks;
    private readonly RunStore _runs;
    private readonly GitClient _git;
    private readonly FakeClock _clock = new();
    private int _fetches;
    private FetchResult _fetchResult = new(true, string.Empty);

    public ReleasedCheckTests()
    {
        _repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(_repo);
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _tasks = new LocalTaskService(_workspace, "shop");
        _runs = new RunStore(_workspace, "shop");
        _git = new GitClient(_repo);
        Git("init", "-q", "-b", "main");
        new ProjectRegistry(_workspace).Add(new NewProject("shop", _repo, TaskSource: ProjectRegistry.LocalSource));
        Git("config", "user.email", "t@example.com");
        Git("config", "user.name", "t");
        Git("config", "commit.gpgsign", "false");
        File.WriteAllText(Path.Combine(_repo, "a.txt"), "a");
        Git("add", ".");
        Git("commit", "-q", "-m", "init");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            foreach (var file in Directory.EnumerateFiles(_temp, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private void Git(params string[] args)
    {
        var result = GitClient.RunAsync(_repo, args).GetAwaiter().GetResult();
        Assert.True(result.Succeeded, string.Join(' ', args) + ": " + result.StandardError);
    }

    private LocalTask Task(string title, bool merge)
    {
        var task = _tasks.Add(title);
        var branch = $"autopilot/{task.Number}";
        Git("checkout", "-q", "-b", branch, "main");
        File.WriteAllText(Path.Combine(_repo, $"t{task.Number}.txt"), title);
        Git("add", ".");
        Git("commit", "-q", "-m", $"feat: {title}");
        Git("checkout", "-q", "main");
        if (merge)
        {
            Git("merge", "-q", "--no-ff", "-m", $"chore: merge task {task.Number}", branch);
        }

        _runs.Record(new ImplementResult(task.Id, ImplementOutcome.Published, "ok", branch, null, new GateDecision(GateOutcome.Passed, [])), DateTimeOffset.UtcNow);
        return task;
    }

    private readonly List<string> _fetchedBranches = [];

    private ReleasedCheck Check(Core.Config.AutopilotConfig? config = null) => new(
        new MergedTaskCloser(_tasks, _runs, new PoolStateStore(_workspace, "shop"), new PoolService(_workspace, "shop"), _git, "main",
            releaseBranch: config is null ? null : MergedTaskCloser.ReleaseBranchLookup(config, _repo)),
        _ =>
        {
            _fetches++;
            return System.Threading.Tasks.Task.FromResult(_fetchResult);
        },
        Path.Combine(_temp, "stamp"), _clock,
        (branch, _) =>
        {
            _fetchedBranches.Add(branch);
            return System.Threading.Tasks.Task.FromResult(_fetchResult);
        });

    private static Core.Config.AutopilotConfig WithReleases(params string[] names) => new()
    {
        Releases = new Core.Config.ReleasesConfig
        {
            Items = [.. names.Select(n => new Core.Config.ReleaseConfig { Name = n, Branch = $"release/{n}" })],
        },
    };

    // A task labelled release:<name>; its branch is merged into release/<name> when merge is true.
    private LocalTask ReleaseTask(string release, bool merge)
    {
        var task = Task($"in {release}", merge: false);
        _tasks.ChangeLabels(task.Number, [$"release:{release}"], null);
        if (!Directory.Exists(Path.Combine(_repo, ".git", "refs", "heads", "release")) || !File.Exists(Path.Combine(_repo, ".git", "refs", "heads", "release", release)))
        {
            Git("branch", $"release/{release}", "main");
        }

        if (merge)
        {
            Git("checkout", "-q", $"release/{release}");
            Git("merge", "-q", "--no-ff", "-m", $"chore: merge task {task.Number}", $"autopilot/{task.Number}");
            Git("checkout", "-q", "main");
        }

        return task;
    }

    [Fact]
    public async Task A_release_task_merged_into_its_release_branch_is_released_there_once()
    {
        var task = ReleaseTask("1.0", merge: true);
        var check = Check(WithReleases("1.0"));

        var result = await check.RunAsync(force: false);

        Assert.Equal([task.Number], result.Closed.Select(t => t.Number));
        Assert.True(_tasks.Get(task.Number)!.Closed);
        var released = Assert.Single(TaskEventLog.For(_workspace, "shop").OfTask(task.Number), e => e.Event == TaskEventNames.Released);
        Assert.Equal("release/1.0", released.BaseBranch);
        Assert.Contains(_tasks.Show(task.Number)!.History, h => h.Kind == "released" && h.Summary.StartsWith("Released in release/1.0", StringComparison.Ordinal));

        // The release reaches the base later: nothing new is recorded.
        Git("merge", "-q", "--no-ff", "-m", "chore: release 1.0", "release/1.0");
        var again = await check.RunAsync(force: true);
        Assert.Empty(again.Closed);
        Assert.Single(TaskEventLog.For(_workspace, "shop").OfTask(task.Number), e => e.Event == TaskEventNames.Released);
    }

    [Fact]
    public async Task A_release_task_in_the_base_but_not_its_release_branch_is_still_released_in_the_base()
    {
        var task = ReleaseTask("1.0", merge: false);
        Git("merge", "-q", "--no-ff", "-m", "chore: merge", $"autopilot/{task.Number}");

        var result = await Check(WithReleases("1.0")).RunAsync(force: false);

        Assert.Equal([task.Number], result.Closed.Select(t => t.Number));
        Assert.Equal("main", Assert.Single(TaskEventLog.For(_workspace, "shop").OfTask(task.Number), e => e.Event == TaskEventNames.Released).BaseBranch);
    }

    [Fact]
    public async Task Only_the_branches_of_releases_that_open_tasks_were_built_from_are_fetched()
    {
        ReleaseTask("1.0", merge: false);

        await Check(WithReleases("1.0", "2.0")).RunAsync(force: true);

        Assert.Equal(["release/1.0"], _fetchedBranches);
    }

    [Fact]
    public async Task A_released_task_is_closed_and_its_released_event_is_written_before_closed()
    {
        var merged = Task("merged", merge: true);

        var result = await Check().RunAsync(force: false);

        Assert.Equal([merged.Number], result.Closed.Select(t => t.Number));
        Assert.Equal($"Released: closed 1 task(s): #{merged.Number}.", result.Line);
        Assert.True(_tasks.Get(merged.Number)!.Closed);
        var events = TaskEventLog.For(_workspace, "shop").OfTask(merged.Number).Where(e => e.Event is TaskEventNames.Released or TaskEventNames.Closed).ToList();
        Assert.Equal([TaskEventNames.Released, TaskEventNames.Closed], events.Select(e => e.Event));
        Assert.Equal("main", events[0].BaseBranch);
        Assert.Equal(TaskEventNames.CloseReasons.Released, events[1].Reason);
    }

    [Fact]
    public async Task A_task_whose_branch_is_not_in_the_base_is_never_closed()
    {
        var open = Task("not merged", merge: false);

        var result = await Check().RunAsync(force: true);

        Assert.Empty(result.Closed);
        Assert.Null(result.Line);
        Assert.False(_tasks.Get(open.Number)!.Closed);
        Assert.DoesNotContain(TaskEventLog.For(_workspace, "shop").OfTask(open.Number), e => e.Event is TaskEventNames.Released or TaskEventNames.Closed);
    }

    [Fact]
    public async Task A_second_check_records_nothing_new()
    {
        var merged = Task("merged", merge: true);
        var check = Check();

        await check.RunAsync(force: false);
        var again = await check.RunAsync(force: false);

        Assert.Empty(again.Closed);
        Assert.Single(TaskEventLog.For(_workspace, "shop").OfTask(merged.Number), e => e.Event == TaskEventNames.Released);
    }

    [Fact]
    public async Task The_base_is_fetched_at_most_every_five_minutes_unless_forced()
    {
        var check = Check();

        await check.RunAsync(force: false);
        _clock.Now += TimeSpan.FromMinutes(2);
        await check.RunAsync(force: false);
        Assert.Equal(1, _fetches);

        _clock.Now += ReleasedCheck.MinFetchInterval;
        await check.RunAsync(force: false);
        Assert.Equal(2, _fetches);

        await check.RunAsync(force: true);
        Assert.Equal(3, _fetches);
    }

    [Fact]
    public async Task A_failed_fetch_is_a_note_and_the_local_base_is_still_checked()
    {
        var merged = Task("merged", merge: true);
        _fetchResult = new FetchResult(false, "fatal: no remote");

        var result = await Check().RunAsync(force: false);

        Assert.Equal("fatal: no remote", result.FetchNote);
        Assert.Equal([merged.Number], result.Closed.Select(t => t.Number));
    }
}
