using Autopilot.Core.Config;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Research;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>#695: each pool step handler (research, triage, build, merge) on its own, for its main exits; the end-to-end pool tests cover the rest.</summary>
public sealed class PoolStepHandlerTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.Zero));
    private readonly List<string> _reserved = [];

    public PoolStepHandlerTests() => _workspace = new Ws(Path.Combine(_temp, "ws"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private PoolRunner Runner(PoolRunOptions options, Func<string, Task<ImplementResult>>? implement = null) =>
        new(new PoolService(_workspace, "demo"), new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false), "demo",
            (id, _) => implement is null ? throw new InvalidOperationException("The implementer was not expected.") : implement(id),
            options);

    private PoolRunOptions Options(IPoolTasks? tasks = null, IPoolResearch? research = null) => new()
    {
        Config = () => new PoolConfig { Unattended = true, Concurrency = 1 },
        Tasks = tasks,
        Research = research,
        State = new PoolStateStore(_workspace, "demo"),
        Clock = _clock,
        PollInterval = TimeSpan.FromMilliseconds(20),
    };

    /// <summary>The context of one attempt. <paramref name="refuse"/> is what the budget answers when a step reserves an agent run: null lets it through.</summary>
    private PoolRunner.TaskRunContext Context(string? refuse = null) =>
        new("1", true, (_, kind) => { _reserved.Add(kind); return refuse; }, [], [], [],
            new PoolDecisionLimit(() => new PoolMasterConfig(), null, _clock), (_, _, _) => { }, _ => Task.CompletedTask, new PoolConfig { Unattended = true, Concurrency = 1 }, null, CancellationToken.None);

    private sealed class FakeResearch(Func<string, ResearchResult> run) : IPoolResearch
    {
        public Task<bool> IsResearchAsync(string workItemId, CancellationToken ct) => Task.FromResult(true);

        public Task<ResearchResult> RunAsync(string workItemId, CancellationToken ct) => Task.FromResult(run(workItemId));
    }

    private static ImplementResult Published() => new("1", ImplementOutcome.Published, "ok", "autopilot/1");

    [Fact]
    public async Task Research_goes_on_to_triaged_when_the_task_is_not_researched()
    {
        var step = new PoolRunner.ResearchStep(Runner(Options()));

        var result = await step.RunAsync(Context(), default);

        Assert.Equal(RunState.Triaged, result.Next);
        Assert.Null(result.End);
        Assert.Empty(_reserved);
    }

    [Fact]
    public async Task Research_stops_the_attempt_when_the_budget_has_no_room()
    {
        var step = new PoolRunner.ResearchStep(Runner(Options(research: new FakeResearch(_ => throw new InvalidOperationException("must not run")))));

        var result = await step.RunAsync(Context("Budget used up."), default);

        Assert.Equal(PoolRunner.BucketStopped, result.End!.Bucket);
        Assert.Equal("Budget used up.", result.End.StopBecause);
        Assert.Equal(["research"], _reserved);
    }

    [Fact]
    public async Task Research_ends_the_attempt_with_the_report_it_wrote()
    {
        var step = new PoolRunner.ResearchStep(Runner(Options(research: new FakeResearch(_ => new ResearchResult("reports/1.md", [], [])))));

        var result = await step.RunAsync(Context(), default);

        Assert.Null(result.Next);
        Assert.Equal(PoolRunner.BucketReport, result.End!.Bucket);
        Assert.Equal("reports/1.md", result.End.Message);
    }

    [Fact]
    public async Task Research_parks_the_task_when_the_research_run_fails()
    {
        var step = new PoolRunner.ResearchStep(Runner(Options(research: new FakeResearch(_ => throw new InvalidOperationException("the report is empty")))));

        var result = await step.RunAsync(Context(), default);

        Assert.Equal(PoolRunner.BucketParked, result.End!.Bucket);
        Assert.Contains("the report is empty", result.End.Message);
    }

    [Fact]
    public async Task Research_does_not_run_a_task_that_the_security_rule_holds()
    {
        var tasks = new FakeTasks { SecurityHold = "No answer of a person was found." };
        var step = new PoolRunner.ResearchStep(Runner(Options(tasks, new FakeResearch(_ => throw new InvalidOperationException("must not run")))));

        var result = await step.RunAsync(Context(), default);

        Assert.Equal(PoolRunner.BucketParked, result.End!.Bucket);
        Assert.Contains("No answer of a person", result.End.Result!.Message, StringComparison.Ordinal);
        Assert.Empty(_reserved);
    }

    [Fact]
    public async Task Triage_goes_on_to_triaged_without_a_task_source()
    {
        var step = new PoolRunner.TriageStep(Runner(Options()));

        var result = await step.RunAsync(Context(), default);

        Assert.Equal(RunState.Triaged, result.Next);
    }

    [Fact]
    public async Task Triage_goes_on_to_triaged_when_the_stored_triage_is_agent_ready()
    {
        var step = new PoolRunner.TriageStep(Runner(Options(new FakeTasks())));

        var result = await step.RunAsync(Context(), default);

        Assert.Equal(RunState.Triaged, result.Next);
        Assert.Empty(_reserved);
    }

    [Fact]
    public async Task Triage_ends_the_attempt_as_needs_human_when_triage_asks_a_question_and_no_master_answers()
    {
        var tasks = new FakeTasks();
        tasks.Questions["1"] = "Which base branch?";
        var step = new PoolRunner.TriageStep(Runner(Options(tasks)));

        var result = await step.RunAsync(Context(), default);

        Assert.Equal(PoolRunner.BucketNeedsHuman, result.End!.Bucket);
        Assert.Contains("Which base branch?", result.End.Result!.Message);
    }

    [Fact]
    public async Task Triage_stops_the_attempt_when_a_missing_triage_cannot_get_an_agent_run()
    {
        var tasks = new FakeTasks();
        tasks.Untriaged.Add("1");
        var step = new PoolRunner.TriageStep(Runner(Options(tasks)));

        var result = await step.RunAsync(Context("Budget used up."), default);

        Assert.Equal(PoolRunner.BucketStopped, result.End!.Bucket);
        Assert.Equal(["triage"], _reserved);
        Assert.Empty(tasks.Triaged);
    }

    [Fact]
    public async Task Build_goes_on_to_waiting_to_merge_with_the_published_change()
    {
        var step = new PoolRunner.BuildStep(Runner(Options(), _ => Task.FromResult(Published())), NextStep.Build);
        var c = Context();

        var result = await step.RunAsync(c, default);

        Assert.Equal(RunState.WaitingToMerge, result.Next);
        Assert.Equal("1", c.Published!.WorkItemId);
        Assert.False(c.FirstAttempt);
        Assert.Equal(["implement"], _reserved);
    }

    [Fact]
    public async Task Build_stops_the_attempt_when_the_budget_has_no_room_and_does_not_run_the_implementer()
    {
        var step = new PoolRunner.BuildStep(Runner(Options()), NextStep.Build);

        var result = await step.RunAsync(Context("Budget used up."), default);

        Assert.Equal(PoolRunner.BucketStopped, result.End!.Bucket);
        Assert.Equal("Budget used up.", result.End.StopBecause);
    }

    [Fact]
    public async Task Build_ends_the_attempt_as_needs_human_when_the_implementer_is_not_ready()
    {
        var step = new PoolRunner.BuildStep(Runner(Options(), id => Task.FromResult(new ImplementResult(id, ImplementOutcome.NotReady, "which base?"))), NextStep.Build);

        var result = await step.RunAsync(Context(), default);

        Assert.Equal(PoolRunner.BucketNeedsHuman, result.End!.Bucket);
    }

    [Fact]
    public async Task Merge_goes_back_to_building_when_no_published_change_is_in_hand()
    {
        var step = new PoolRunner.MergeStep(Runner(Options(new FakeTasks())));

        var result = await step.RunAsync(Context(), default);

        Assert.Equal(RunState.Building, result.Next);
        Assert.Null(result.End);
    }

    [Fact]
    public async Task Merge_ends_the_attempt_as_done_when_the_change_is_merged()
    {
        var tasks = new FakeTasks { Integrate = _ => new IntegrationResult(true, "Merged.") };
        var step = new PoolRunner.MergeStep(Runner(Options(tasks)));
        var c = Context();
        c.Published = Published();

        var result = await step.RunAsync(c, default);

        Assert.Equal(PoolRunner.BucketDone, result.End!.Bucket);
        Assert.Null(c.Published);
    }

    [Fact]
    public async Task Merge_parks_the_task_when_the_merge_fails_without_a_conflict()
    {
        var tasks = new FakeTasks { Integrate = _ => new IntegrationResult(false, "Build failed after merging task 1.") };
        var step = new PoolRunner.MergeStep(Runner(Options(tasks)));
        var c = Context();
        c.Published = Published();

        var result = await step.RunAsync(c, default);

        Assert.Equal(PoolRunner.BucketParked, result.End!.Bucket);
        Assert.Contains("Build failed", result.End.Message);
    }

    [Fact]
    public async Task Merge_goes_back_to_building_on_the_first_conflict_for_free()
    {
        var tasks = new FakeTasks { Integrate = _ => new IntegrationResult(false, "Conflict.") { ConflictFiles = ["a.cs"] } };
        var step = new PoolRunner.MergeStep(Runner(Options(tasks)));
        var c = Context();
        c.Published = Published();

        var result = await step.RunAsync(c, default);

        Assert.Equal(RunState.Building, result.Next);
        Assert.Equal(1, c.ConflictRequeues);
    }
}
