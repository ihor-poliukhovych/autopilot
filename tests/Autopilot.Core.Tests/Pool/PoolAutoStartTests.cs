using Autopilot.Core.Config;
using Autopilot.Core.Jobs;
using Autopilot.Core.Pool;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0204: a task put into the pool starts a pool run when none is alive. Fakes for the process start; no real run.</summary>
public sealed class PoolAutoStartTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly FakeLauncher _launcher = new();
    private readonly FakeScheduler _scheduler = new();

    public PoolAutoStartTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(_workspace, "demo");
        _state = new PoolStateStore(_workspace, "demo");
        new WorkspaceSettings(_workspace).SetAutopilotMode(true);
        _pool.Add("7");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private ScheduleService Schedule => new(_workspace, "demo", _scheduler);

    private PoolAutoStartResult Try(PoolConfig? config = null, Func<int, bool>? alive = null) =>
        PoolAutoStart.TryStart(_state, _pool, config ?? new PoolConfig(), Schedule, _launcher, "autopilot", ["--x"], "demo", _workspace.Root, "repo", "7", alive ?? (_ => false), Now);

    [Fact]
    public void A_queued_task_starts_an_unattended_run_with_the_pool_defaults_when_there_is_no_schedule()
    {
        var result = Try();

        Assert.True(result.Started);
        var launch = Assert.Single(_launcher.Launches);
        Assert.Equal("autopilot", launch.File);
        Assert.Equal(["--x", "pool", "run", "--project", "demo", "--workspace", _workspace.Root, "--unattended", "--started-by", "auto-start after task 7 was queued"], launch.Arguments);
    }

    [Fact]
    public async Task The_run_takes_the_limit_and_the_stop_time_of_the_schedule()
    {
        var plan = Schedule.Plan(new ScheduleRequest("22:00", Until: "06:00", Limit: 5, Unattended: true), "autopilot");
        await Schedule.SetAsync(plan, CancellationToken.None);

        Assert.True(Try().Started);

        var args = Assert.Single(_launcher.Launches).Arguments;
        Assert.Equal(["--limit", "5"], args.SkipWhile(a => a != "--limit").Take(2));
        Assert.Equal(["--until", "06:00"], args.SkipWhile(a => a != "--until").Take(2));
        Assert.Contains("--unattended", args);
    }

    [Fact]
    public void Nothing_starts_when_the_setting_is_off_or_autopilot_mode_is_off_or_the_pool_is_empty()
    {
        Assert.False(Try(new PoolConfig { AutoStart = false }).Started);
        new WorkspaceSettings(_workspace).SetAutopilotMode(false);
        Assert.False(Try().Started);
        new WorkspaceSettings(_workspace).SetAutopilotMode(true);
        _pool.Remove("7");
        Assert.False(Try().Started);
        Assert.Empty(_launcher.Launches);
        Assert.True(new PoolConfig().AutoStart);
    }

    [Fact]
    public void A_live_run_is_never_doubled()
    {
        _state.Beat(Environment.ProcessId + 1, Now);

        var result = Try(alive: _ => true);

        Assert.False(result.Started);
        Assert.Empty(_launcher.Launches);
    }

    [Fact]
    public void A_paused_pool_starts_nothing_but_an_ended_pause_does_not_block()
    {
        _state.Pause("Usage limit", Now.AddHours(2), Now);
        Assert.False(Try().Started);

        _state.Resume();
        _state.Pause("Usage limit", Now.AddMinutes(-1), Now.AddHours(-3));
        Assert.True(Try().Started);

        _state.Resume();
        _state.PauseByPerson(Now.AddHours(-3));
        Assert.False(Try().Started);
        Assert.Single(_launcher.Launches);
    }

    [Fact]
    public async Task A_run_started_this_way_records_what_started_it()
    {
        var runner = new PoolRunner(_pool, new Autopilot.Core.Runs.RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            (task, _) => Task.FromResult(new Autopilot.Core.Pipeline.ImplementResult(task, Autopilot.Core.Pipeline.ImplementOutcome.Published, "ok", "autopilot/" + task)),
            new PoolRunOptions
            {
                State = _state,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Events = new PoolRunEventStore(_workspace, "demo"),
                StartedBy = PoolAutoStart.Reason("7"),
                PollInterval = TimeSpan.FromMilliseconds(20),
            });

        await runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        var events = new PoolRunEventStore(_workspace, "demo");
        var started = Assert.Single(events.Read(events.LatestRunId()!), e => e.Event == PoolRunEvent.AutoStart);
        Assert.Equal("auto-start after task 7 was queued", started.Detail);
    }

    private sealed class FakeLauncher : IJobLauncher
    {
        public List<(string File, IReadOnlyList<string> Arguments)> Launches { get; } = [];

        public int Launch(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
        {
            Launches.Add((fileName, arguments));
            return 4242;
        }
    }

    private sealed class FakeScheduler : IScheduler
    {
        private readonly Dictionary<string, ScheduledJob> _jobs = [];

        public string Description => "a fake scheduler";

        public Task InstallAsync(ScheduledJob job, CancellationToken ct)
        {
            _jobs[job.Name] = job;
            return Task.CompletedTask;
        }

        public Task<bool> RemoveAsync(string name, CancellationToken ct) => Task.FromResult(_jobs.Remove(name));

        public Task<bool> ExistsAsync(string name, CancellationToken ct) => Task.FromResult(_jobs.ContainsKey(name));
    }
}
