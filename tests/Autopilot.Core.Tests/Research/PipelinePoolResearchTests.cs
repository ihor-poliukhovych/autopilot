using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Research;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Research;

public sealed class PipelinePoolResearchTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly LocalTaskService _tasks;

    public PipelinePoolResearchTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _tasks = new LocalTaskService(_workspace, "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class Items(params WorkItem[] all) : IWorkItemSource
    {
        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>(all);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult(all.FirstOrDefault(i => i.Id == id));

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class SlowAgent : IAgentRunner
    {
        private int _active;

        public int MostAtOnce { get; private set; }

        public AgentRunRequest? Last { get; private set; }

        /// <summary>A run works until this completes.</summary>
        public Task Release { get; init; } = Task.CompletedTask;

        public async Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
        {
            Last = request;
            var now = Interlocked.Increment(ref _active);
            MostAtOnce = Math.Max(MostAtOnce, now);
            await Release.WaitAsync(ct);
            Interlocked.Decrement(ref _active);
            var json = JsonSerializer.SerializeToElement(new
            {
                report = "Done. https://example.com",
                unreadSources = new[] { "video: no transcript" },
                proposals = new[] { new { title = "Follow up", description = "Do it.", acceptanceTests = new[] { "Given one fix file, the index has one line." } } },
            });
            return new AgentRunResult(true, string.Empty, json, 1, TokenUsage.Zero, TimeSpan.Zero, null, null);
        }
    }

    private PipelinePoolResearch Adapter(SlowAgent agent, params WorkItem[] items) => new(
        new Items(items), _tasks,
        new ResearchRunner(agent, Path.Combine(_temp, "repo"), Path.Combine(_temp, "research"), Path.Combine(_temp, "runs")));

    [Fact]
    public async Task A_research_run_passes_the_runner_and_key_variable_of_the_config()
    {
        var agent = new SlowAgent();
        var runner = new ResearchRunner(agent, Path.Combine(_temp, "repo"), Path.Combine(_temp, "research"), Path.Combine(_temp, "runs"),
            config: new AutopilotConfig { Runner = RunnerKinds.Api, ApiKeyVariable = "MY_KEY" });

        await runner.RunAsync("1", "A", "", CancellationToken.None);

        Assert.Equal(RunnerKinds.Api, agent.Last!.Runner);
        Assert.Equal("MY_KEY", agent.Last.ApiKeyVariable);
    }

    [Fact]
    public async Task Two_research_runs_never_work_at_the_same_time()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agent = new SlowAgent { Release = release.Task };
        var adapter = Adapter(agent, new WorkItem("1", "A", "", ["research"]), new WorkItem("2", "B", "", ["research"]));

        // Everything before the agent is synchronous here: on return each call is at the agent or waits for its turn.
        var both = Task.WhenAll(adapter.RunAsync("1", CancellationToken.None), adapter.RunAsync("2", CancellationToken.None));
        release.SetResult();
        await both;

        Assert.Equal(1, agent.MostAtOnce);
    }

    [Fact]
    public async Task A_proposal_becomes_a_task_with_the_proposal_label_that_is_not_in_the_pool()
    {
        var research = _tasks.Add("Research it", "Question.", ["research"]);
        var agent = new SlowAgent();
        var adapter = Adapter(agent, new WorkItem(research.Number.ToString(), "Research it", "Question.", ["research"]));

        var result = await adapter.RunAsync(research.Number.ToString(), CancellationToken.None);

        var proposal = Assert.Single(_tasks.List(), t => t.Number != research.Number);
        Assert.Equal("Follow up", proposal.Title);
        Assert.Contains("proposal", proposal.Labels);
        Assert.Empty(new Autopilot.Core.Pool.PoolService(_workspace, "demo").List());
        Assert.True(File.Exists(result.ReportPath));
    }

    [Fact]
    public async Task A_proposal_task_carries_its_own_acceptance_tests_so_it_needs_no_report()
    {
        var research = _tasks.Add("Research it", "Question.", ["research"]);
        var adapter = Adapter(new SlowAgent(), new WorkItem(research.Number.ToString(), "Research it", "Question.", ["research"]));

        await adapter.RunAsync(research.Number.ToString(), CancellationToken.None);

        var proposal = Assert.Single(_tasks.List(), t => t.Number != research.Number);
        Assert.StartsWith("Do it.", proposal.Body);
        Assert.Equal(["Given one fix file, the index has one line."], proposal.AcceptanceTests);
    }

    [Fact]
    public async Task A_proposal_of_research_inside_a_group_goes_into_the_same_group()
    {
        var feature = _tasks.Add("Feature", "Article link.", ["group"]);
        var research = _tasks.AddChild(feature.Number, "Research it", "Question.", ["research"]);
        var adapter = Adapter(new SlowAgent(), new WorkItem(research.Number.ToString(), "Research it", "Question.", ["research"]));

        await adapter.RunAsync(research.Number.ToString(), CancellationToken.None);

        var proposal = Assert.Single(_tasks.List(), t => t.Labels.Contains("proposal"));
        Assert.Equal(feature.Number, proposal.ParentNumber);
    }

    [Fact]
    public async Task A_proposal_of_research_outside_a_group_goes_under_the_research_task()
    {
        var research = _tasks.Add("Research it", "Question.", ["research"]);
        var adapter = Adapter(new SlowAgent(), new WorkItem(research.Number.ToString(), "Research it", "Question.", ["research"]));

        await adapter.RunAsync(research.Number.ToString(), CancellationToken.None);

        var proposal = Assert.Single(_tasks.List(), t => t.Labels.Contains("proposal"));
        Assert.Equal(research.Number, proposal.ParentNumber);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_proposal_of_a_labelled_research_task_carries_the_security_label(bool inAGroup)
    {
        // In a group the proposal joins the group, whose task has no label: the research task is the source.
        var research = inAGroup
            ? _tasks.AddChild(_tasks.Add("Feature", "Article link.", ["group"]).Number, "Research it", "Question.", ["research", "security"])
            : _tasks.Add("Research it", "Question.", ["research", "security"]);
        var adapter = Adapter(new SlowAgent(), new WorkItem(research.Number.ToString(), "Research it", "Question.", ["research", "security"]));

        await adapter.RunAsync(research.Number.ToString(), CancellationToken.None);

        var proposal = Assert.Single(_tasks.List(), t => t.Labels.Contains("proposal"));
        Assert.Contains("security", proposal.Labels);
    }

    [Fact]
    public async Task The_research_task_gets_a_comment_with_the_report_path_and_stays_open()
    {
        var research = _tasks.Add("Research it", "Question.", ["research"]);
        var adapter = Adapter(new SlowAgent(), new WorkItem(research.Number.ToString(), "Research it", "Question.", ["research"]));

        var result = await adapter.RunAsync(research.Number.ToString(), CancellationToken.None);

        var detail = _tasks.Show(research.Number)!;
        Assert.Contains(detail.Comments, c => c.Body.Contains(result.ReportPath, StringComparison.Ordinal));
        Assert.False(detail.Task.Closed);
    }

    [Fact]
    public async Task A_task_without_the_research_label_is_not_research()
    {
        var adapter = Adapter(new SlowAgent(), new WorkItem("1", "A", "", ["P1"]));

        Assert.False(await adapter.IsResearchAsync("1", CancellationToken.None));
    }
}
