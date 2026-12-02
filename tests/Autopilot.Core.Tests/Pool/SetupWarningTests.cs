using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 644: the setup warning of a project added without a passing build and test.</summary>
public sealed class SetupWarningTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 2, 1, 0, 0, TimeSpan.Zero));

    public SetupWarningTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private ProjectRecord AddProject(string settings = "{}")
    {
        var folder = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(folder, ".git"));
        return new ProjectRegistry(_workspace).Add(new NewProject("demo", folder, SettingsJson: settings));
    }

    [Fact]
    public void The_warning_names_the_setup_task_while_it_is_open_and_ends_when_it_is_closed()
    {
        var tasks = new LocalTaskService(_workspace, "demo");
        var record = AddProject();
        Assert.Null(SetupWarning.ActiveTask(_workspace, record));

        var task = tasks.Add(SetupWarning.TaskTitle);
        var registry = new ProjectRegistry(_workspace);
        record = registry.Update("demo", new ProjectUpdate(SettingsJson: SetupWarning.SettingsJson(task.Number)));
        Assert.Equal(task.Number, SetupWarning.ActiveTask(_workspace, record));

        tasks.Close(task.Number);
        Assert.Null(SetupWarning.ActiveTask(_workspace, record));
    }

    [Fact]
    public void Turning_the_warning_off_keeps_other_settings()
    {
        AddProject("""{"other":1,"setupWarning":{"task":3}}""");

        var record = SetupWarning.TurnOff(new ProjectRegistry(_workspace), "demo");

        Assert.Null(SetupWarning.TaskOf(record));
        Assert.Contains("\"other\"", record.SettingsJson, StringComparison.Ordinal);
    }

    private Task<PoolRunResult> RunAsync(Func<string?> setupTask, Func<string, Task<ImplementResult>> implement) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo", (id, _) => implement(id),
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Unattended = true, Concurrency = 2 },
                Master = new FakeMaster(),
                Tasks = new FakeTasks(),
                State = new PoolStateStore(_workspace, "demo"),
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
                SetupTask = setupTask,
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

    [Fact]
    public async Task The_pool_starts_only_the_setup_task_while_the_warning_is_on()
    {
        _pool.Add("1");
        _pool.Add("2");
        var started = new List<string>();

        var result = await RunAsync(() => "1", id =>
        {
            lock (started) { started.Add(id); }
            return Task.FromResult(new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id));
        });

        Assert.Equal(["1"], started);
        Assert.Equal(["1"], result.Done.Select(d => d.WorkItemId));
        var parked = Assert.Single(result.Parked);
        Assert.Equal("2", parked.WorkItemId);
        Assert.Contains("Set up build and test", parked.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_warning_every_task_starts()
    {
        _pool.Add("1");
        _pool.Add("2");

        var result = await RunAsync(() => null, id => Task.FromResult(new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id)));

        Assert.Equal(2, result.Done.Count);
        Assert.Empty(result.Parked);
    }
}
