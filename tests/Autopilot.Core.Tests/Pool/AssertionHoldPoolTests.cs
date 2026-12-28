using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>A run held for its assertion changes stays approvable after the pool parked it, attended or not (ADR 0285).</summary>
public sealed class AssertionHoldPoolTests : IDisposable
{
    private const string Id = "1";

    private static readonly AssertionChange Removed = new("tests/T.cs", "Assert.True(x);", string.Empty) { Test = "public void A()" };

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly AssertionApprovalStore _approvals;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 6, 1, 0, 0, TimeSpan.Zero));
    private readonly FakeTasks _tasks = new();
    private int _implemented;

    public AssertionHoldPoolTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
        _approvals = new AssertionApprovalStore(_workspace.ProjectFolder("demo"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private Task<PoolRunResult> RunAsync(bool unattended) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            (id, _) =>
            {
                if (++_implemented > 1)
                {
                    return Task.FromResult(new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id));
                }

                // What the gate does before it ends a held run.
                _approvals.Hold(id, "0123456789abcdef", [Removed], _clock.GetUtcNow());
                return Task.FromResult(new ImplementResult(id, ImplementOutcome.Rejected, "held", "autopilot/" + id) { AssertionChangeReason = "A person approves the changed assertions." });
            },
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Unattended = unattended },
                Master = new FakeMaster(),
                Tasks = _tasks,
                State = _state,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
                Wait = (_, _) => Task.CompletedTask,
                Jitter = () => 0,
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None).NotCrashedAsync();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_hold_stays_after_the_park_and_the_approval_puts_the_task_back(bool unattended)
    {
        var tasks = new LocalTaskService(_workspace, "demo");
        tasks.Add("held"); // 1
        _pool.Add(Id);

        var first = await RunAsync(unattended);

        Assert.Equal(Id, Assert.Single(first.Parked).WorkItemId);
        Assert.Equal(ParkCodes.Name(ParkCode.AssertionChanges), Assert.Single(_state.Parked()).Code);
        Assert.Equal([Removed], _approvals.Pending(Id)!.Changes);

        ParkedEndings.ApproveAssertionChanges(tasks, _state, _pool, _approvals, 1, "person", _clock.GetUtcNow());
        Assert.Empty(_state.Parked());
        Assert.Contains(_pool.List(), e => e.WorkItemId == Id);
        _tasks.ApprovedHolds.Add(Id);
        _tasks.LeftoversAsked.Clear();

        var second = await RunAsync(unattended);

        Assert.Equal(Id, Assert.Single(second.Done).WorkItemId);
        // Back to the gate on the kept branch: what the run left was not cleaned up.
        Assert.Empty(_tasks.LeftoversAsked);
    }
}
