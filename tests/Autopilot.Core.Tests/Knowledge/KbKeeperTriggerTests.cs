using Autopilot.Core.Knowledge;
using Autopilot.Core.Pool;
using Autopilot.Core.Roles;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Knowledge;

public sealed class KbKeeperTriggerTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class FakeSource(params KbFinishedTask[] all) : IFinishedTaskSource
    {
        public Task<IReadOnlyList<KbFinishedTask>> FinishedSinceAsync(DateTimeOffset? since, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<KbFinishedTask>>(all.Where(t => since is null || t.FinishedAt > since).ToList());
    }

    private sealed class FakeScheduler : IScheduler
    {
        public Dictionary<string, ScheduledJob> Jobs { get; } = [];

        public string Description => "a fake scheduler";

        public Task InstallAsync(ScheduledJob job, CancellationToken ct)
        {
            Jobs[job.Name] = job;
            return Task.CompletedTask;
        }

        public Task<bool> RemoveAsync(string name, CancellationToken ct) => Task.FromResult(Jobs.Remove(name));

        public Task<bool> ExistsAsync(string name, CancellationToken ct) => Task.FromResult(Jobs.ContainsKey(name));
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static KbFinishedTask Merged(string id) => new(new FinishedTask(id, "Title " + id, "Summary " + id), T0.AddDays(1));

    private Ws NewWorkspace() => new(Path.Combine(_temp, "ws"));

    private static readonly KbProposal AdrForChangedDefault = new(
        KbProposalKind.NewEntry, "docs/adr/0007-retries-default-is-two.md",
        "# 7. Retries default is two\n\n## Status\n\nProposed\n\n## Context\n\nThe default of pool.onFailure.retries changed from 1 to 2.\n", ["1"], "A merged task changed a default");

    private KbKeeperTrigger NewTrigger(IKnowledgeKeeper keeper, IFinishedTaskSource source, IAgentRunBudget budget, IKbKeeperRunLog log, KbProposalStore store) =>
        new(new KbMaintenanceRun(source, keeper, store, new InMemoryKbLastRunMarker(), budget), log, new FixedClock(T0.AddDays(2)));

    [Fact]
    public async Task After_a_pool_run_that_merged_tasks_proposals_and_an_adr_are_stored_and_nothing_is_written_to_files()
    {
        var ws = NewWorkspace();
        var store = new KbProposalStore(ws, "demo");
        var keeper = new FakeKnowledgeKeeper([AdrForChangedDefault]);
        var log = new InMemoryKbKeeperRunLog();

        var record = await NewTrigger(keeper, new FakeSource(Merged("1")), new CountingAgentRunBudget(3), log, store).RunAsync(KbKeeperTriggers.AfterPoolRun);

        Assert.Equal(nameof(KbMaintenanceOutcome.Completed), record.Outcome);
        Assert.Equal(KbKeeperTriggers.AfterPoolRun, record.Trigger);
        Assert.Equal(1, record.Added);
        var pending = Assert.Single(store.List(KbProposalStatus.Pending));
        Assert.StartsWith("docs/adr/", pending.TargetPath);
        Assert.Same(record, log.Last());
        Assert.False(Directory.Exists(Path.Combine(_temp, "docs")));
    }

    [Fact]
    public async Task The_pool_run_summary_shows_how_many_proposals_wait_after_a_run_that_merged_tasks()
    {
        var store = new KbProposalStore(NewWorkspace(), "demo");
        Assert.Equal("No knowledge proposals wait.", KbKeeperTrigger.WaitingLine(store));

        await NewTrigger(new FakeKnowledgeKeeper([AdrForChangedDefault]), new FakeSource(Merged("1")), new CountingAgentRunBudget(3), new InMemoryKbKeeperRunLog(), store)
            .RunAsync(KbKeeperTriggers.AfterPoolRun);

        Assert.Contains("1 knowledge proposal(s) wait", KbKeeperTrigger.WaitingLine(store));
    }

    [Fact]
    public async Task Daily_run_skips_without_calling_the_agent_when_nothing_was_merged()
    {
        var keeper = new FakeKnowledgeKeeper();
        var budget = new CountingAgentRunBudget(3);
        var log = new InMemoryKbKeeperRunLog();

        var record = await NewTrigger(keeper, new FakeSource(), budget, log, new KbProposalStore(NewWorkspace(), "demo")).RunAsync(KbKeeperTriggers.Daily);

        Assert.Equal(nameof(KbMaintenanceOutcome.SkippedNothingDone), record.Outcome);
        Assert.Equal("Skipped: nothing was done since the last run.", record.Reason);
        Assert.Empty(keeper.Calls);
        Assert.Equal(3, budget.Remaining);
        Assert.Equal(KbKeeperTriggers.Daily, log.Last()!.Trigger);
    }

    [Fact]
    public async Task Run_stops_and_records_the_reason_when_the_budget_is_exhausted()
    {
        var keeper = new FakeKnowledgeKeeper();
        var store = new KbProposalStore(NewWorkspace(), "demo");
        var log = new InMemoryKbKeeperRunLog();

        var record = await NewTrigger(keeper, new FakeSource(Merged("1")), new CountingAgentRunBudget(0), log, store).RunAsync(KbKeeperTriggers.Daily);

        Assert.Equal(nameof(KbMaintenanceOutcome.SkippedBudget), record.Outcome);
        Assert.Contains("budget", record.Reason);
        Assert.Empty(keeper.Calls);
        Assert.Empty(store.List());
        Assert.Contains("budget", log.Last()!.Reason);
    }

    [Fact]
    public async Task The_last_run_is_kept_in_the_workspace()
    {
        var settings = new WorkspaceSettings(NewWorkspace());
        var log = new WorkspaceKbKeeperRunLog(settings, "demo");
        Assert.Null(log.Last());

        var record = new KbKeeperRunRecord(T0, KbKeeperTriggers.AfterPoolRun, "SkippedBudget", "Skipped: no agent runs left in the budget.", 0, 0, 2);
        log.Record(record);

        Assert.Equal(record, new WorkspaceKbKeeperRunLog(settings, "demo").Last());
        Assert.Null(new WorkspaceKbKeeperRunLog(settings, "other").Last());
    }

    [Fact]
    public async Task A_failing_keeper_is_recorded_and_does_not_throw()
    {
        var log = new InMemoryKbKeeperRunLog();
        var record = await NewTrigger(new ThrowingKeeper(), new FakeSource(Merged("1")), new CountingAgentRunBudget(1), log, new KbProposalStore(NewWorkspace(), "demo")).RunAsync(KbKeeperTriggers.Daily);

        Assert.Equal("Failed", record.Outcome);
        Assert.Contains("agent failed", record.Reason);
    }

    private sealed class ThrowingKeeper : IKnowledgeKeeper
    {
        public Task<IReadOnlyList<KbProposal>> ProposeAsync(IReadOnlyList<FinishedTask> finishedTasks, IReadOnlyList<KbEntry> entries, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("agent failed");
    }

    [Fact]
    public void Pool_budget_counts_each_keeper_run_and_refuses_at_the_daily_limit()
    {
        var state = new PoolStateStore(NewWorkspace(), "demo");
        var clock = new FixedClock(T0);
        var budget = new PoolAgentRunBudget(state, 2, clock);
        state.CountAgentRun("5", "implement", T0.AddHours(-1));

        Assert.True(budget.TryConsume());
        Assert.False(budget.TryConsume());
        Assert.Equal(2, state.AgentRunsInLastDay(T0));
    }

    [Fact]
    public void Pool_budget_ignores_runs_older_than_a_day_and_allows_all_without_a_limit()
    {
        var state = new PoolStateStore(NewWorkspace(), "demo");
        state.CountAgentRun("5", "implement", T0.AddHours(-30));

        Assert.True(new PoolAgentRunBudget(state, 1, new FixedClock(T0)).TryConsume());
        var unlimited = new PoolAgentRunBudget(state, null, new FixedClock(T0));
        Assert.True(unlimited.TryConsume());
        Assert.True(unlimited.TryConsume());
    }

    [Fact]
    public async Task Setting_the_schedule_installs_a_daily_keeper_job_and_removing_it_removes_the_job()
    {
        var fake = new FakeScheduler();
        var service = new ScheduleService(NewWorkspace(), "demo", fake);

        await service.SetAsync(service.Plan("02:30", 3, "\"autopilot\" --project demo"), CancellationToken.None);

        var job = fake.Jobs[ScheduleService.KeeperJobName("demo")];
        Assert.Equal("14:30", job.AtTime);
        Assert.Equal(ScheduleRepeats.Daily, job.Repeat);
        Assert.Equal("\"autopilot\" --project demo kb keeper --trigger daily", job.Command);

        Assert.True(await service.RemoveAsync(CancellationToken.None));
        Assert.DoesNotContain(ScheduleService.KeeperJobName("demo"), fake.Jobs.Keys);
    }
}
