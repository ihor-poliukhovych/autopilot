using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Process;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>
/// Task 861, the case of task 817: a task whose work the active integration branch already holds was queued again and an
/// implementer ran for an hour with nothing to do. These run the real task source over a real repository.
/// </summary>
public sealed class AlreadyIntegratedTests : IDisposable
{
    private const string Id = "42";
    private const string TaskBranch = "autopilot/42";
    private const string LockReason = "Interrupted: a file or folder of the task is in use by another process (the worktree is locked). It can be tried again.";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 7, 17, 0, 0, TimeSpan.Zero));
    private readonly PoolConfig _config = new()
    {
        Unattended = true,
        Master = new PoolMasterConfig { AnswerHumanQuestions = true },
        Integration = new IntegrationConfig { Enabled = true, Branch = "integration/x" },
    };

    private readonly List<string> _implemented = [];
    private readonly FakeMaster _master = new();
    private Ws _workspace = null!;
    private PoolService _pool = null!;
    private PoolStateStore _state = null!;
    private LocalTaskService _local = null!;
    private GitClient _git = null!;
    private IntegrationService _integration = null!;
    private TriageStore _triage = null!;
    private PipelinePoolTasks _tasks = null!;

    private string Root => Path.Combine(_temp, "repo");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (!Directory.Exists(_temp))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(_temp, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_temp, recursive: true);
    }

    private async Task<string> GitAsync(params string[] args)
    {
        var result = await ProcessRunner.RunAsync("git", args, Root);
        Assert.True(result.Succeeded, result.Output);
        return result.StandardOutput.Trim();
    }

    private async Task InitAsync()
    {
        Directory.CreateDirectory(Root);
        _git = new GitClient(Root);
        foreach (var args in new[] { new[] { "init", "--quiet", "-b", "main" }, ["config", "core.longpaths", "true"], ["config", "user.name", "Autopilot Tests"], ["config", "user.email", "tests@localhost"] })
        {
            await GitAsync(args);
        }

        File.WriteAllText(Path.Combine(Root, "a.txt"), "a\n");
        await _git.CommitAllAsync(Root, "initial");

        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
        _local = new LocalTaskService(_workspace, "demo");
        for (var number = 1; number <= 42; number++)
        {
            _local.Add("Task " + number, "Do it.");
        }

        var config = new AutopilotConfig { Pool = _config };
        _integration = new IntegrationService(_workspace, "demo", _git, config, Path.Combine(_temp, "worktrees"), (_, _) => Task.FromResult((true, string.Empty)));
        await _integration.EnsureBranchAsync(_clock.GetUtcNow(), CancellationToken.None);

        // No pipeline: an early or own triage of the task could not run, and no gate either.
        _triage = new TriageStore(Root, Path.Combine(_temp, "data"));
        _tasks = new PipelinePoolTasks(null!, new LocalTaskWorkItemSource(_local, _triage), _triage, _local, _git, config, _integration);
    }

    // A stored agent-ready triage: the pool triages an untriaged task first (task 928), and there is no pipeline here.
    private async Task TriagedAsync()
    {
        var item = await new LocalTaskWorkItemSource(_local, _triage).GetAsync(Id, CancellationToken.None);
        await _triage.SaveAsync(item!, new TriageResult(TriageLabel.AgentReady, "Clear.", [], RiskLevel.Low), CancellationToken.None);
    }

    // A commit on top of a branch with this message, without a checkout.
    private async Task CommitOnAsync(string branch, string message)
    {
        var commit = await GitAsync("commit-tree", branch + "^{tree}", "-p", branch, "-m", message);
        await GitAsync("update-ref", "refs/heads/" + branch, commit);
    }

    private async Task TaskBranchAsync()
    {
        await GitAsync("branch", TaskBranch, "main");
        await CommitOnAsync(TaskBranch, "task work");
    }

    private Task<PoolRunResult> RunAsync(IPoolMaster? master) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            (id, _) =>
            {
                lock (_implemented) { _implemented.Add(id); }
                return Task.FromResult(new ImplementResult(id, ImplementOutcome.Published, "ok"));
            },
            new PoolRunOptions
            {
                Config = () => _config,
                Master = master,
                Tasks = _tasks,
                State = _state,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None).NotCrashedAsync();

    private IReadOnlyList<string> PoolHistory() =>
        [.. _local.Show(42)!.History.Where(h => h.Kind == LocalTaskService.HistoryKind.Pool && h.Summary.Contains("Already merged", StringComparison.Ordinal)).Select(h => h.Summary)];

    private Task<IReadOnlyList<PoolDecision>> RecheckAsync() =>
        new PoolParkedRecheck(_state, _pool, _tasks, () => _config, _clock)
            .RunAsync((_, _) => false, (_, _) => null, new PoolDecisionLimit(() => _config.Master, _state, _clock), CancellationToken.None);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_queued_task_already_merged_into_the_integration_branch_runs_no_agent_and_is_done(bool recorded)
    {
        await InitAsync();
        if (recorded)
        {
            await TaskBranchAsync();
            Assert.True((await _integration.MergeAsync(Id, TaskBranch, CancellationToken.None)).Merged);
        }
        else
        {
            // Only the commit: the merge was never recorded.
            await CommitOnAsync("integration/x", "chore: merge task 42");
        }

        _pool.Add(Id);

        var result = await RunAsync(_master);

        Assert.Empty(_implemented);
        Assert.Equal(Id, Assert.Single(result.Done).WorkItemId);
        Assert.Empty(_state.Parked());
        Assert.Empty(_pool.List());
        Assert.Equal("Already merged into the integration branch integration/x; no agent ran.", Assert.Single(PoolHistory()));
        Assert.Equal(Id, Assert.Single(_integration.Info().Merges).WorkItemId);
        Assert.Equal(0, TaskBudget.Of(_state, _config.Budget, Id, _clock.GetUtcNow()).Runs);
    }

    [Fact]
    public async Task A_task_with_no_merge_on_the_integration_branch_still_starts_its_implementer()
    {
        await InitAsync();
        // Another task whose number starts the same way is not this task.
        await CommitOnAsync("integration/x", "chore: merge task 420");
        await TriagedAsync();
        _pool.Add(Id);

        await RunAsync(null);

        Assert.Equal([Id], _implemented);
        Assert.Empty(PoolHistory());
    }

    [Fact]
    public async Task A_new_integration_branch_that_takes_the_name_of_an_earlier_one_counts_none_of_its_merges()
    {
        await InitAsync();
        await TaskBranchAsync();
        Assert.True((await _integration.MergeAsync(Id, TaskBranch, CancellationToken.None)).Merged);
        var name = _integration.Info().Branch!;

        _integration.StartNew();
        await GitAsync("branch", "-D", name);
        await _integration.EnsureBranchAsync(_clock.GetUtcNow(), CancellationToken.None, name);

        Assert.Equal(name, _integration.Info().Branch);
        Assert.Empty(_integration.Info().Merges);
    }

    [Fact]
    public async Task A_merge_into_an_earlier_integration_branch_only_does_not_stop_the_task()
    {
        await InitAsync();
        await TaskBranchAsync();
        Assert.True((await _integration.MergeAsync(Id, TaskBranch, CancellationToken.None)).Merged);

        // A new branch whose carry of the task cannot happen (ADR 0048): the task is back in the pool.
        _integration.StartNew();
        await GitAsync("branch", "-D", TaskBranch);
        await _integration.EnsureBranchAsync(_clock.GetUtcNow(), CancellationToken.None, "integration/y");
        Assert.Equal(Id, Assert.Single(_integration.LastCarry.PutBack).WorkItemId);

        await TriagedAsync();
        await RunAsync(null);

        Assert.Equal([Id], _implemented);
    }

    [Fact]
    public async Task A_merge_commit_that_is_already_in_the_base_branch_does_not_stop_the_task()
    {
        await InitAsync();
        await CommitOnAsync("integration/x", "chore: merge task 42");
        await GitAsync("update-ref", "refs/heads/main", "integration/x");
        _integration.StartNew();
        await _integration.EnsureBranchAsync(_clock.GetUtcNow(), CancellationToken.None, "integration/y");

        Assert.Null(await _tasks.IntegratedAsync(Id, CancellationToken.None));
    }

    // Task 1125: the same task source with the integration branch off, so the dependent would start from the base branch.
    private PipelinePoolTasks WithoutIntegration() =>
        new(null!, new LocalTaskWorkItemSource(_local, _triage), _triage, _local, _git,
            new AutopilotConfig { Pool = new PoolConfig { Unattended = true } }, null);

    [Fact]
    public async Task A_published_dependency_holds_its_dependents_until_its_branch_is_in_the_start_branch()
    {
        await InitAsync();
        var off = WithoutIntegration();

        // No branch at all: nothing to wait for.
        Assert.Null(await off.UnmergedBranchAsync(Id, CancellationToken.None));

        await TaskBranchAsync();
        Assert.Equal(TaskBranch, await off.UnmergedBranchAsync(Id, CancellationToken.None));
        // Integration on: the start branch is the integration branch, which does not hold it either.
        Assert.Equal(TaskBranch, await _tasks.UnmergedBranchAsync(Id, CancellationToken.None));

        // A person merges into the base branch.
        await GitAsync("update-ref", "refs/heads/main", TaskBranch);
        Assert.Null(await off.UnmergedBranchAsync(Id, CancellationToken.None));
        // The integration branch (cut earlier) still lacks it.
        Assert.Equal(TaskBranch, await _tasks.UnmergedBranchAsync(Id, CancellationToken.None));
    }

    [Fact]
    public async Task A_dependency_merged_by_the_pool_or_closed_or_recorded_by_message_no_longer_holds_its_dependents()
    {
        await InitAsync();
        await TaskBranchAsync();
        Assert.Equal(TaskBranch, await _tasks.UnmergedBranchAsync(Id, CancellationToken.None));

        Assert.True((await _integration.MergeAsync(Id, TaskBranch, CancellationToken.None)).Merged);
        Assert.Null(await _tasks.UnmergedBranchAsync(Id, CancellationToken.None));

        // Squash-like: the head is not an ancestor but the start branch carries "merge task 43".
        await GitAsync("branch", "autopilot/40", "main");
        await CommitOnAsync("autopilot/40", "task work");
        Assert.Equal("autopilot/40", await _tasks.UnmergedBranchAsync("40", CancellationToken.None));
        await CommitOnAsync("integration/x", "chore: merge task 40");
        Assert.Null(await _tasks.UnmergedBranchAsync("40", CancellationToken.None));

        // A closed task never holds anyone.
        await GitAsync("branch", "autopilot/41", "main");
        await CommitOnAsync("autopilot/41", "task work");
        Assert.Equal("autopilot/41", await _tasks.UnmergedBranchAsync("41", CancellationToken.None));
        Assert.True(_local.Close(41));        Assert.Null(await _tasks.UnmergedBranchAsync("41", CancellationToken.None));
    }

    [Fact]
    public async Task The_re_check_does_not_put_back_a_parked_task_whose_work_is_on_the_integration_branch()
    {
        await InitAsync();
        _state.Park(Id, null, LockReason, _clock.GetUtcNow().AddHours(-1));
        _state.Park("41", null, LockReason, _clock.GetUtcNow().AddHours(-1));
        await CommitOnAsync("integration/x", "chore: merge task 42");

        var made = await RecheckAsync();

        // The same park without a merge comes back.
        Assert.Equal("41", Assert.Single(made).WorkItemId);
        Assert.Equal(Id, Assert.Single(_state.Parked()).WorkItemId);
        Assert.DoesNotContain(_pool.List(), e => e.WorkItemId == Id);
    }
}
