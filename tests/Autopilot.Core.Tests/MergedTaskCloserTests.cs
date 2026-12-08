using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 623: open tasks whose work is already in the base branch are found and closed; parked, queued and unmerged ones are not.</summary>
public sealed class MergedTaskCloserTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly string _repo;
    private readonly Ws _workspace;
    private readonly LocalTaskService _tasks;
    private readonly RunStore _runs;
    private readonly PoolStateStore _state;
    private readonly PoolService _pool;
    private readonly GitClient _git;

    public MergedTaskCloserTests()
    {
        _repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(_repo);
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _tasks = new LocalTaskService(_workspace, "shop");
        _runs = new RunStore(_workspace, "shop");
        _state = new PoolStateStore(_workspace, "shop");
        _pool = new PoolService(_workspace, "shop");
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

    private void Git(params string[] args)
    {
        var result = GitClient.RunAsync(_repo, args).GetAwaiter().GetResult();
        Assert.True(result.Succeeded, string.Join(' ', args) + ": " + result.StandardError);
    }

    /// <summary>A task with a branch holding one commit and a run with the given gate verdict; merged into main when asked.</summary>
    private LocalTask Task(string title, bool merge, GateOutcome gate = GateOutcome.Passed)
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

        _runs.Record(new ImplementResult(task.Id, ImplementOutcome.Published, "ok", branch, null, new GateDecision(gate, [])), DateTimeOffset.UtcNow);
        return task;
    }

    private MergedTaskCloser Closer(IReadOnlySet<string>? running = null) =>
        new(_tasks, _runs, _state, _pool, _git, "main", running is null ? null : () => running);

    [Fact]
    public async Task A_task_whose_branch_is_in_main_with_a_passed_gate_is_found_and_closed()
    {
        var merged = Task("merged", merge: true);
        var open = Task("not merged", merge: false);

        var found = await Closer().FindAsync();

        var task = Assert.Single(found);
        Assert.Equal(merged.Number, task.Number);
        Assert.Equal(1, Closer().Close(found));
        Assert.True(_tasks.Get(merged.Number)!.Closed);
        Assert.False(_tasks.Get(open.Number)!.Closed);
        Assert.Contains(_tasks.Show(merged.Number)!.History, h => h.Kind == "released" && h.Summary.StartsWith("Released in main as ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_dry_run_is_just_Find_and_changes_nothing()
    {
        var merged = Task("merged", merge: true);
        _ = await Closer().FindAsync();
        Assert.False(_tasks.Get(merged.Number)!.Closed);
    }

    [Fact]
    public async Task A_parked_queued_running_or_gate_rejected_task_is_never_closed()
    {
        var parked = Task("parked", merge: true);
        var queued = Task("queued", merge: true);
        var running = Task("running", merge: true);
        var rejected = Task("rejected", merge: true, GateOutcome.Rejected);
        var plain = Task("plain", merge: true);
        _state.Park(parked.Id, null, "waits for #1", DateTimeOffset.UtcNow);
        _pool.Add(queued.Id);

        var found = await Closer(new HashSet<string> { running.Id }).FindAsync();

        Assert.Equal([plain.Number], found.Select(t => t.Number));
        Assert.Contains(rejected.Number, _tasks.List().Select(t => t.Number));
    }

    [Fact]
    public async Task A_closed_task_can_be_reopened_with_the_normal_Reopen()
    {
        var merged = Task("merged", merge: true);
        var closer = Closer();
        closer.Close(await closer.FindAsync());
        Assert.True(_tasks.Reopen(merged.Number));
        Assert.False(_tasks.Get(merged.Number)!.Closed);
    }

    [Fact]
    public void Closing_released_tasks_takes_them_off_the_parked_list_and_out_of_the_queue()
    {
        var parked = Task("parked", merge: true);
        var queued = Task("queued", merge: true);
        _state.Park(parked.Id, null, "waits for #1", DateTimeOffset.UtcNow);
        _pool.Add(queued.Id);

        var closed = Closer().Close([
            new ReleasedTask(parked.Number, "parked", $"autopilot/{parked.Number}", "0123456789abcdef"),
            new ReleasedTask(queued.Number, "queued", $"autopilot/{queued.Number}", "0123456789abcdef")]);

        Assert.Equal(2, closed);
        Assert.Empty(_state.Parked());
        Assert.Empty(_pool.List());
    }
}
