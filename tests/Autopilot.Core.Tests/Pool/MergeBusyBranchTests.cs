using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>
/// ADR 0051, the case of task 762: the gate passed and the change was published, then the merge found the integration
/// branch checked out in a person's folder. That is not a failure of the task, and only the merge is tried again.
/// </summary>
public sealed class MergeBusyBranchTests : IDisposable
{
    private const string Id = "762";
    private const string IntegrationBranch = "integration/20261205-group-767";
    private const string Folder = "D:/Repos/person/integ-merge2";

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 6, 1, 0, 0, TimeSpan.Zero));
    private readonly FakeTasks _tasks = new();
    private readonly PoolConfig _config = new() { Unattended = true, Budget = new PoolBudgetConfig { TaskRuns = 1 } };
    private int _implemented;
    private bool _held;

    public MergeBusyBranchTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private Task<PoolRunResult> RunAsync() =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            (id, _) =>
            {
                _implemented++;
                return Task.FromResult(_held
                    ? new ImplementResult(id, ImplementOutcome.Rejected, "held", "autopilot/" + id) { AssertionChangeReason = "A person approves the changed assertions." }
                    : new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id));
            },
            new PoolRunOptions
            {
                Config = () => _config,
                Master = new FakeMaster(),
                Tasks = _tasks,
                State = _state,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
                Wait = (_, _) => Task.CompletedTask,
                Jitter = () => 0,
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None).NotCrashedAsync();

    // The merge finds the branch checked out in a person's folder; the gated head stays, as the real source keeps it.
    private void BranchIsBusy() => _tasks.Integrate = result =>
    {
        _tasks.Gated[result.WorkItemId] = result;
        throw new IntegrationBranchBusyException(IntegrationBranch, Folder);
    };

    [Fact]
    public async Task A_merge_blocked_by_a_checked_out_integration_branch_is_not_a_failure_of_the_task()
    {
        _pool.Add(Id);
        BranchIsBusy();

        var result = await RunAsync();

        Assert.Equal(1, _implemented);
        Assert.Empty(result.Rejected);
        var parked = Assert.Single(_state.Parked());
        Assert.Equal(ParkCodes.Name(ParkCode.MergeWaiting), parked.Code);
        Assert.Contains($"{IntegrationBranch} is checked out in {Folder}", parked.Reason, StringComparison.Ordinal);
        Assert.Contains("The gate passed", parked.Reason, StringComparison.Ordinal);
        Assert.Equal(0, _state.Failures(Id));
        Assert.Equal("published", Assert.Single(new RunStore(_workspace, "demo").List(Id)).Outcome);
    }

    [Fact]
    public async Task A_merge_whose_claim_cannot_be_confirmed_waits_for_the_next_round()
    {
        _pool.Add(Id);
        _tasks.Integrate = result => throw new MergeClaimUnconfirmedException(result.WorkItemId);

        var result = await RunAsync();

        Assert.Empty(result.Rejected);
        Assert.Equal(ParkCodes.Name(ParkCode.MergeWaiting), Assert.Single(_state.Parked()).Code);
        Assert.Equal(0, _state.Failures(Id));
    }

    [Fact]
    public async Task Once_the_branch_is_free_the_next_pass_only_merges_and_uses_no_run_of_the_budget()
    {
        _pool.Add(Id);
        BranchIsBusy();
        await RunAsync();

        // The person switched the folder; the re-check (or the person) put the task back.
        _state.Unpark(Id);
        _pool.Add(Id);
        var merges = new List<ImplementResult>();
        _tasks.Integrate = result =>
        {
            merges.Add(result);
            return new IntegrationResult(true, $"Merged into {IntegrationBranch} as abc123.");
        };

        var second = await RunAsync();

        // No implement, review or gate ran again, although the one budgeted run of the task is used.
        Assert.Equal(1, _implemented);
        Assert.Equal("autopilot/" + Id, Assert.Single(merges).BranchName);
        Assert.Equal(Id, Assert.Single(second.Done).WorkItemId);
        Assert.Empty(_state.Parked());
        Assert.Equal(1, TaskBudget.Of(_state, _config.Budget, Id, _clock.GetUtcNow()).Runs);
        Assert.Equal(0, _state.Failures(Id));
    }

    // Task 1175: a hold for changed assertions that a person approved goes back to the gate on the kept branch.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_approved_assertion_hold_goes_back_to_the_gate_on_the_kept_branch_and_otherwise_is_implemented_again(bool approvedHeadStillThere)
    {
        _pool.Add(Id);
        _held = true;
        await RunAsync();
        Assert.Equal(ParkCodes.Name(ParkCode.AssertionChanges), Assert.Single(_state.Parked()).Code);
        _tasks.LeftoversAsked.Clear();

        // The person approved (or the branch moved or the text changed, so nothing counts as approved) and the task is back.
        _state.Unpark(Id);
        _pool.Add(Id);
        if (approvedHeadStillThere)
        {
            _tasks.ApprovedHolds.Add(Id);
        }

        _held = false;
        var runsBefore = TaskBudget.Of(_state, _config.Budget, Id, _clock.GetUtcNow()).Runs;
        var second = await RunAsync();

        if (approvedHeadStillThere)
        {
            Assert.Equal(2, _implemented);
            Assert.Empty(_tasks.LeftoversAsked);
            Assert.Equal(runsBefore, TaskBudget.Of(_state, _config.Budget, Id, _clock.GetUtcNow()).Runs);
            Assert.Equal(Id, Assert.Single(second.Done).WorkItemId);
            Assert.Empty(_state.Parked());
        }
        else
        {
            Assert.Contains(Id, _tasks.LeftoversAsked);
        }
    }

    [Fact]
    public async Task A_branch_that_is_still_busy_on_the_next_pass_parks_the_task_again_without_running_an_agent()
    {
        _pool.Add(Id);
        BranchIsBusy();
        await RunAsync();
        _state.Unpark(Id);
        _pool.Add(Id);

        await RunAsync();

        Assert.Equal(1, _implemented);
        Assert.Equal(ParkCodes.Name(ParkCode.MergeWaiting), Assert.Single(_state.Parked()).Code);
        Assert.Equal(0, _state.Failures(Id));
    }
}
