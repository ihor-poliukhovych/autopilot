using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Research;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Research;

/// <summary>A task labelled research is done by the research agent: no triage, no implementer, no gate; it ends with a report and stays open.</summary>
public sealed class PoolResearchTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 2, 1, 0, 0, TimeSpan.Zero));
    private readonly List<string> _implemented = [];

    public PoolResearchTests()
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

    private sealed class FakeResearch(Func<string, Task<ResearchResult>> run, params string[] researchIds) : IPoolResearch
    {
        public List<string> Ran { get; } = [];

        public Task<bool> IsResearchAsync(string workItemId, CancellationToken ct) => Task.FromResult(researchIds.Contains(workItemId));

        public Task<ResearchResult> RunAsync(string workItemId, CancellationToken ct)
        {
            lock (Ran) { Ran.Add(workItemId); }
            return run(workItemId);
        }
    }

    private Task<PoolRunResult> Run(FakeResearch research)
    {
        return new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            (id, _) =>
            {
                lock (_implemented) { _implemented.Add(id); }
                return Task.FromResult(new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id));
            },
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Concurrency = 1 },
                Research = research,
                State = _state,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);
    }

    private static Task<ResearchResult> Report(string id) => Task.FromResult(new ResearchResult("research/" + id + ".md", [], []));

    [Fact]
    public async Task A_research_task_runs_the_research_agent_and_not_the_implementer()
    {
        _pool.Add("1");
        _pool.Add("2");
        var research = new FakeResearch(Report, "1");

        var result = await Run(research);

        Assert.Equal(["1"], research.Ran);
        Assert.Equal(["2"], _implemented);
        Assert.Equal(["2"], result.Done.Select(d => d.WorkItemId));
    }

    [Fact]
    public async Task A_research_task_leaves_the_pool_when_its_report_is_ready_and_is_not_parked()
    {
        _pool.Add("1");

        await Run(new FakeResearch(Report, "1"));

        Assert.Empty(_pool.List());
        Assert.Empty(_state.Parked());
        Assert.Empty(_implemented);
    }

    [Fact]
    public async Task A_failed_research_run_parks_the_task_for_a_person()
    {
        _pool.Add("1");

        var result = await Run(new FakeResearch(_ => throw new InvalidOperationException("The research run returned an empty report."), "1"));

        var parked = Assert.Single(result.Parked);
        Assert.Equal("1", parked.WorkItemId);
        Assert.Contains("empty report", parked.Reason);
        Assert.Empty(_implemented);
    }

    [Fact]
    public async Task A_failed_research_run_writes_a_parked_row_with_a_code_and_shows_in_the_You_group()
    {
        _pool.Add("1");

        await Run(new FakeResearch(_ => throw new InvalidOperationException("The research run returned an empty report."), "1"));

        var row = Assert.Single(_state.Parked());
        Assert.Equal("1", row.WorkItemId);
        Assert.Equal("ResearchFailed", row.Code);
        var wait = PoolWaiting.Classify("1", "parked", row, null, null, false);
        Assert.Equal(PoolWaitGroup.You, wait.Group);
        Assert.Equal(PoolWaitCodes.ResearchFailed, wait.Code);
        Assert.Contains("empty report", wait.Text);
    }

    [Theory]
    [InlineData("research", true)]
    [InlineData("Research", true)]
    [InlineData("proposal", false)]
    [InlineData("P1", false)]
    public void Only_the_research_label_marks_a_task_as_research(string label, bool expected)
    {
        Assert.Equal(expected, ResearchLabels.IsResearch(["P1", label]));
    }

    private sealed class StagedResearch(PoolStateStore state) : IPoolResearch
    {
        public List<string?> Seen { get; } = [];

        public Task<bool> IsResearchAsync(string workItemId, CancellationToken ct) => Task.FromResult(true);

        public Task<ResearchResult> RunAsync(string workItemId, CancellationToken ct) => throw new InvalidOperationException("the pool passes its stage");

        public Task<ResearchResult> RunAsync(string workItemId, Action<string> stage, CancellationToken ct)
        {
            Seen.Add(state.Slots().Single(s => s.WorkItemId == workItemId).Stage);
            stage(PoolStages.ResearchProposals);
            Seen.Add(state.Slots().Single(s => s.WorkItemId == workItemId).Stage);
            return Report(workItemId);
        }
    }

    [Fact]
    public async Task A_research_run_shows_its_own_stages_while_the_agent_works_and_while_proposals_are_added()
    {
        // The Pool page showed one frozen "Working" for the whole research run (video of task 767).
        _pool.Add("1");
        var research = new StagedResearch(_state);

        await new PoolRunner(_pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            (id, _) => Task.FromResult(new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id)),
            new PoolRunOptions
            {
                Config = () => new PoolConfig { Concurrency = 1 },
                Research = research,
                State = _state,
                TaskLock = new TaskRunLock(_workspace, _ => false),
                Clock = _clock,
                PollInterval = TimeSpan.FromMilliseconds(20),
            }).RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        Assert.Equal([PoolStages.Research, PoolStages.ResearchProposals], research.Seen);
    }
}
