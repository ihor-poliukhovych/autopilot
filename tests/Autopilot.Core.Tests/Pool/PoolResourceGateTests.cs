using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>The pool starts one more agent only while the machine is under the CPU and memory limits (D-070).</summary>
public sealed class PoolResourceGateTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 2, 1, 0, 0, TimeSpan.Zero));
    private readonly FakeMaster _master = new();
    private readonly FakeTasks _tasks = new();
    private readonly FakeLoad _load = new();
    private PoolConfig _config = new() { Unattended = true, Concurrency = 2 };

    public PoolResourceGateTests()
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

    private sealed class FakeLoad : IMachineLoad
    {
        public MachineLoadReading Reading { get; set; }

        public Queue<MachineLoadReading> Readings { get; } = new();

        public Action? BeforeRead { get; set; }

        public MachineLoadReading Read()
        {
            BeforeRead?.Invoke();
            lock (Readings)
            {
                return Readings.Count > 0 ? Readings.Dequeue() : Reading;
            }
        }
    }

    private sealed class FakeProbe : IProcessProbe
    {
        public IReadOnlyList<ProcessUse> Top(int count) =>
            [new("dotnet", 4242, 2048L * 1048576, true), new("chrome", 77, 1024L * 1048576, false)];

        public IReadOnlyList<ProcessUse> TopByCpu(int count) =>
            [new("dotnet", 4242, 0, true, 80, "1"), new("chrome", 77, 0, false, 5)];
    }

    [Fact]
    public void The_defaults_are_conservative_and_valid()
    {
        var resources = new AutopilotConfig().Pool.Resources;
        Assert.Equal(75, resources.MaxCpuPercent);
        Assert.Equal(80, resources.MaxMemoryPercent);
        Assert.Empty(ConfigLoader.Validate(new AutopilotConfig()));
        var parsed = ConfigLoader.Parse("""{ "pool": { "resources": { "maxCpuPercent": 50 } } }""").Pool.Resources;
        Assert.Equal(50, parsed.MaxCpuPercent);
        Assert.Equal(80, parsed.MaxMemoryPercent);
    }

    [Theory]
    [InlineData(0, 80, "pool.resources.maxCpuPercent")]
    [InlineData(101, 80, "pool.resources.maxCpuPercent")]
    [InlineData(75, 0, "pool.resources.maxMemoryPercent")]
    public void Limits_outside_1_to_100_are_refused(int cpu, int memory, string key)
    {
        var config = new AutopilotConfig { Pool = new PoolConfig { Resources = new PoolResourceConfig { MaxCpuPercent = cpu, MaxMemoryPercent = memory } } };
        Assert.Contains(ConfigLoader.Validate(config), p => p.Contains(key, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Over_the_cpu_limit_the_second_task_waits_with_a_reason_and_starts_when_the_machine_is_free()
    {
        _pool.Add("1");
        _pool.Add("2");
        _load.Reading = new MachineLoadReading(CpuPercent: 90, MemoryPercent: 10);
        var gates = new[] { "1", "2" }.ToDictionary(id => id, _ => new TaskCompletionSource());
        var run = RunAsync(async id => { await gates[id].Task; return Published(id); });

        await WaitAsync(() => _state.Slots().Any(s => s.WorkItemId == "1" && s.State == "running"));
        await WaitAsync(() => _state.Slots().Any(s => s.WorkItemId == "2" && s.State == "waiting"));
        Assert.Equal("machine busy: CPU is over 75%", _state.Slots().Single(s => s.WorkItemId == "2").Detail);
        Assert.DoesNotContain(_state.Slots(), s => s.WorkItemId == "2" && s.State == "running");

        // The busy readings leave the average when the window has passed.
        _clock.Advance(TimeSpan.FromMinutes(2));
        _load.Reading = new MachineLoadReading(CpuPercent: 20, MemoryPercent: 10);
        await WaitAsync(() => _state.Slots().Any(s => s.WorkItemId == "2" && s.State == "running"));
        gates["1"].SetResult();
        gates["2"].SetResult();
        Assert.Equal(2, (await run).Done.Count);
    }

    [Fact]
    public async Task A_cpu_wait_writes_one_pool_log_line_with_the_top_processes_and_a_single_spike_does_not_hold()
    {
        _config = new PoolConfig { Unattended = true, Concurrency = 3 };
        _pool.Add("1");
        _pool.Add("2");
        _pool.Add("3");
        // One spike after a reading under the limit: the average (55) stays under it, so task 3 starts.
        _load.Readings.Enqueue(new MachineLoadReading(CpuPercent: 10, MemoryPercent: 10));
        _load.Readings.Enqueue(new MachineLoadReading(CpuPercent: 100, MemoryPercent: 10));
        _load.Reading = new MachineLoadReading(CpuPercent: 10, MemoryPercent: 10);
        var release = new TaskCompletionSource();
        var run = RunAsync(async id => { await release.Task; return Published(id); });
        await WaitAsync(() => _state.Slots().Count(s => s.State == "running") == 3);
        release.SetResult();
        await run;
        Assert.DoesNotContain(File.Exists(_state.PoolLogPath) ? File.ReadAllLines(_state.PoolLogPath) : [], l => l.Contains("cpu wait", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_sustained_cpu_average_holds_the_task_and_logs_once()
    {
        _pool.Add("1");
        _pool.Add("2");
        _load.Reading = new MachineLoadReading(CpuPercent: 90, MemoryPercent: 10);
        var release = new TaskCompletionSource();
        var run = RunAsync(async id => { await release.Task; return Published(id); });

        await WaitAsync(() => _state.Slots().Any(s => s.WorkItemId == "2" && s.State == "waiting"));
        await Task.Delay(300); // pause-allowed: proves no further log line is written, so there is no event to wait for
        var lines = File.ReadAllLines(_state.PoolLogPath).Where(l => l.Contains("cpu wait", StringComparison.Ordinal)).ToList();
        Assert.Single(lines);
        Assert.Contains("CPU averaged 90% over 45 s, limit 75%", lines[0], StringComparison.Ordinal);
        Assert.Contains("dotnet (pid 4242, 80% CPU, worktree 1)", lines[0], StringComparison.Ordinal);
        Assert.Contains("chrome (pid 77, 5% CPU, outside the pool)", lines[0], StringComparison.Ordinal);

        _clock.Advance(TimeSpan.FromMinutes(2));
        _load.Reading = new MachineLoadReading(CpuPercent: 10, MemoryPercent: 10);
        await WaitAsync(() => _state.Slots().Any(s => s.WorkItemId == "2" && s.State == "running"));
        release.SetResult();
        await run;
        var record = System.Text.Json.JsonDocument.Parse(File.ReadAllLines(Path.Combine(_temp, "runs", "2", PoolWaitDiagnostics.WaitFile)).First()).RootElement;
        Assert.Equal("cpu", record.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_task_held_by_the_load_is_not_passed_by_a_later_task_when_the_next_reading_is_lower()
    {
        _config = new PoolConfig { Unattended = true, Concurrency = 3 };
        _pool.Add("1");
        _pool.Add("2");
        _pool.Add("3");
        // The first reading (for task 2) is over the limit; every later one is under it.
        _load.Readings.Enqueue(new MachineLoadReading(CpuPercent: 90, MemoryPercent: 10));
        _load.Reading = new MachineLoadReading(CpuPercent: 20, MemoryPercent: 10);
        var order = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var release = new TaskCompletionSource();
        // Each started task runs on its own thread, so the order the callbacks enqueue in is a race between threads.
        // The pool reads the load before it starts one more task: hold that reading until every task it already started
        // has reported itself, so the recorded order is the order the pool started them in.
        var unreported = false;
        _load.BeforeRead = () => unreported |= !SpinWait.SpinUntil(
            () => order.Count >= _state.Slots().Count(s => s.State == "running"), TimeSpan.FromMinutes(1));
        var run = RunAsync(async id => { order.Enqueue(id); await release.Task; return Published(id); });

        try
        {
            await WaitAsync(() => order.Count == 3);
            // A wait that gave up leaves the order to chance, so it must not pass.
            Assert.False(unreported, "a started task did not report itself before the next load reading");
            Assert.Equal(["1", "2", "3"], order.ToArray());
            release.SetResult();
            Assert.Equal(3, (await run).Done.Count);
        }
        finally
        {
            // The run must end before Dispose deletes the folder that holds autopilot.db, also when an assertion failed.
            release.TrySetResult();
            await run;
        }
    }

    [Fact]
    public async Task Over_the_memory_limit_the_task_waits_with_the_memory_reason()
    {
        _pool.Add("1");
        _pool.Add("2");
        _load.Reading = new MachineLoadReading(CpuPercent: 10, MemoryPercent: 95);
        var release = new TaskCompletionSource();
        var run = RunAsync(async id => { await release.Task; return Published(id); });

        await WaitAsync(() => _state.Slots().Any(s => s.WorkItemId == "2" && s.State == "waiting"));
        Assert.Equal("machine busy: memory is over 80%", _state.Slots().Single(s => s.WorkItemId == "2").Detail);
        release.SetResult();
        Assert.Equal(2, (await run).Done.Count);
    }

    [Fact]
    public async Task A_memory_wait_writes_one_pool_log_line_with_the_top_processes_and_a_run_folder_record()
    {
        _pool.Add("1");
        _pool.Add("2");
        _load.Reading = new MachineLoadReading(CpuPercent: 10, MemoryPercent: 95);
        var release = new TaskCompletionSource();
        var run = RunAsync(async id => { await release.Task; return Published(id); });

        await WaitAsync(() => _state.Slots().Any(s => s.WorkItemId == "2" && s.State == "waiting"));
        // Several scheduling cycles (the poll is 20 ms) with the same state.
        await Task.Delay(300); // pause-allowed: proves no further log line is written, so there is no event to wait for
        var lines = File.ReadAllLines(_state.PoolLogPath).Where(l => l.Contains("memory wait", StringComparison.Ordinal)).ToList();
        Assert.Single(lines);
        Assert.Contains("memory used 95%, limit 80%", lines[0], StringComparison.Ordinal);
        Assert.Contains("dotnet (pid 4242, 2048 MB, started by the pool)", lines[0], StringComparison.Ordinal);
        Assert.Contains("chrome (pid 77, 1024 MB, not started by the pool)", lines[0], StringComparison.Ordinal);

        _clock.Advance(TimeSpan.FromMinutes(7));
        _load.Reading = new MachineLoadReading(CpuPercent: 10, MemoryPercent: 20);
        await WaitAsync(() => _state.Slots().Any(s => s.WorkItemId == "2" && s.State == "running"));
        release.SetResult();
        await run;

        var record = System.Text.Json.JsonDocument.Parse(File.ReadAllLines(Path.Combine(_temp, "runs", "2", PoolWaitDiagnostics.WaitFile)).Single()).RootElement;
        Assert.Equal("memory", record.GetProperty("reason").GetString());
        Assert.Equal(TimeSpan.FromMinutes(7), record.GetProperty("ended").GetDateTimeOffset() - record.GetProperty("started").GetDateTimeOffset());
    }

    [Fact]
    public async Task Under_the_limits_both_tasks_run_together()
    {
        _pool.Add("1");
        _pool.Add("2");
        _load.Reading = new MachineLoadReading(CpuPercent: 75, MemoryPercent: 80); // at the limit is not over it
        var release = new TaskCompletionSource();
        var run = RunAsync(async id => { await release.Task; return Published(id); });

        await WaitAsync(() => _state.Slots().Count(s => s.State == "running") == 2);
        release.SetResult();
        Assert.Equal(2, (await run).Done.Count);
    }

    [Fact]
    public async Task A_reading_that_is_unknown_never_holds_a_task_back()
    {
        _pool.Add("1");
        _pool.Add("2");
        _load.Reading = default;
        var release = new TaskCompletionSource();
        var run = RunAsync(async id => { await release.Task; return Published(id); });

        await WaitAsync(() => _state.Slots().Count(s => s.State == "running") == 2);
        release.SetResult();
        Assert.Equal(2, (await run).Done.Count);
    }

    [Fact]
    public async Task The_first_task_starts_even_when_the_machine_is_busy_and_is_not_parked()
    {
        _pool.Add("1");
        _load.Reading = new MachineLoadReading(CpuPercent: 100, MemoryPercent: 100);

        var result = await RunAsync(id => Task.FromResult(Published(id)));

        Assert.Single(result.Done);
        Assert.Empty(result.Parked);
    }

    [Fact]
    public async Task A_limit_of_100_turns_the_check_off()
    {
        _pool.Add("1");
        _pool.Add("2");
        _config = _config with { Resources = new PoolResourceConfig { MaxCpuPercent = 100, MaxMemoryPercent = 100 } };
        _load.Reading = new MachineLoadReading(CpuPercent: 100, MemoryPercent: 100);
        var release = new TaskCompletionSource();
        var run = RunAsync(async id => { await release.Task; return Published(id); });

        await WaitAsync(() => _state.Slots().Count(s => s.State == "running") == 2);
        release.SetResult();
        Assert.Equal(2, (await run).Done.Count);
    }

    [Fact]
    public void Linux_memory_is_total_minus_available()
    {
        string[] meminfo = ["MemTotal:       16000000 kB", "MemFree:         1000000 kB", "MemAvailable:    4000000 kB"];
        Assert.Equal(75, SystemMachineLoad.LinuxMemory(meminfo));
        Assert.Null(SystemMachineLoad.LinuxMemory(["MemTotal: 100 kB"]));
    }

    [Fact]
    public void Mac_memory_counts_free_inactive_and_speculative_pages_as_available()
    {
        const string vmStat = "Mach Virtual Memory Statistics: (page size of 4096 bytes)\nPages free:                               100.\nPages active:                             500.\nPages inactive:                           100.\nPages speculative:                         50.\n";
        Assert.Equal(75, SystemMachineLoad.MacMemory(vmStat, 1000 * 4096.0));
    }

    [Fact]
    public void The_real_reader_never_throws_and_stays_in_range()
    {
        var reader = new SystemMachineLoad();
        _ = reader.Read();
        var second = reader.Read();
        Assert.InRange(second.CpuPercent ?? 0, 0, 100);
        Assert.InRange(second.MemoryPercent ?? 0, 0, 100);
    }

    private Task<PoolRunResult> RunAsync(Func<string, Task<ImplementResult>> implement) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo", (id, _) => implement(id),
            new PoolRunOptions
            {
                Config = () => _config,
                Master = _master,
                Tasks = _tasks,
                State = _state,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                MachineLoad = _load,
                ProcessProbe = new FakeProbe(),
                RunFolder = id => Path.Combine(_temp, "runs", id),
                PollInterval = TimeSpan.FromMilliseconds(20),
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None).NotCrashedAsync();

    private static ImplementResult Published(string id) => new(id, ImplementOutcome.Published, "ok", "autopilot/" + id);

    private static Task WaitAsync(Func<bool> condition) => Wait.UntilAsync(condition, "the pool to reach the state the test needs");
}
