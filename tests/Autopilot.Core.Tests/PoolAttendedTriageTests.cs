using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 928: the attended pool (no pool master) triages an untriaged task before it implements it.</summary>
public sealed class PoolAttendedTriageTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 9, 1, 0, 0, TimeSpan.Zero));
    private readonly FakeTasks _tasks = new();

    public PoolAttendedTriageTests()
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

    private Task<PoolRunResult> RunAsync(List<string> implemented) =>
        new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            (id, _) =>
            {
                lock (implemented) { implemented.Add(id); }
                return Task.FromResult(new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id));
            },
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Concurrency = 1 },
                Tasks = _tasks,
                State = new PoolStateStore(_workspace, "demo"),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None).NotCrashedAsync();

    [Fact]
    public async Task An_untriaged_task_is_triaged_before_it_is_implemented()
    {
        _pool.Add("1");
        _tasks.Untriaged.Add("1");
        var implemented = new List<string>();

        var result = await RunAsync(implemented);

        Assert.Equal(["1"], _tasks.Triaged);
        Assert.Equal(["1"], implemented);
        Assert.Single(result.Done);
        Assert.Empty(result.NeedsHuman);
    }

    [Fact]
    public async Task A_needs_human_triage_goes_to_needs_a_person_and_no_implementer_runs()
    {
        _pool.Add("1");
        _tasks.Untriaged.Add("1");
        _tasks.Retriage = _ => new PoolTriage(PoolTriageState.NeedsHuman, "Which backoff?");
        var implemented = new List<string>();

        var result = await RunAsync(implemented);

        Assert.Equal(["1"], _tasks.Triaged);
        Assert.Empty(implemented);
        var needs = Assert.Single(result.NeedsHuman);
        Assert.Equal(ImplementOutcome.NotReady, needs.Outcome);
        Assert.Contains("needs-human", needs.Message);
        Assert.Contains("Which backoff?", needs.Message);
    }
}
