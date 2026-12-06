using Autopilot.Core.Config;
using Autopilot.Core.Pool;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>In Autopilot mode the master closes the junk the weekly stale-triage check finds (ADR 0062).</summary>
public sealed class WeeklyCheckReviewTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeMaster _master = new();
    private readonly FakeTasks _tasks = new();
    private PoolConfig _config = new() { Unattended = true, Master = new PoolMasterConfig { AnswerHumanQuestions = true } };

    public WeeklyCheckReviewTests()
    {
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(workspace, "demo");
        _state = new PoolStateStore(workspace, "demo");
        _master.Answer = _ => new MasterAnswer(true, 1, string.Empty, "The evidence holds.", PoolCategories.Other, true);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private static WeeklyCheckItem Item(string id, string group, string? evidence = "ok", string[]? labels = null) =>
        new(id, "Task " + id, group, $"Weekly check: {group}. See it.", labels ?? [], evidence, evidence is null ? "the commit is not in main." : null);

    private Task<IReadOnlyList<PoolDecision>> RunAsync() =>
        new WeeklyCheckReview(_state, _pool, _tasks, () => _config, _clock, _master)
            .RunAsync((_, _) => null, new PoolDecisionLimit(() => _config.Master, _state, _clock), CancellationToken.None);

    [Fact]
    public async Task A_split_task_with_children_is_closed_with_a_decision()
    {
        _tasks.WeeklyChecks.Add(Item("5", "split", "the task has 2 child task(s): 6, 7."));

        var decision = Assert.Single(await RunAsync());

        Assert.Equal(["5"], _tasks.Closed);
        Assert.Equal(DecisionKinds.WeeklyCheck, decision.Kind);
        Assert.Equal(WeeklyCheckReview.ClosedAnswer, decision.Answer);
        Assert.Equal("The evidence holds.", decision.Reason);
    }

    [Fact]
    public async Task A_done_task_whose_commit_is_not_in_main_is_kept_with_a_comment()
    {
        _tasks.WeeklyChecks.Add(Item("5", "done", evidence: null));

        var decision = Assert.Single(await RunAsync());

        Assert.Empty(_tasks.Closed);
        Assert.Empty(_master.Asked);
        Assert.Equal(WeeklyCheckReview.KeptAnswer, decision.Answer);
        Assert.Contains("not in main", Assert.Single(_tasks.Comments).Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("blocked")]
    [InlineData("stale-draft")]
    [InlineData("keep")]
    public async Task Other_groups_are_left_alone(string group)
    {
        _tasks.WeeklyChecks.Add(Item("5", group));

        Assert.Empty(await RunAsync());

        Assert.Empty(_tasks.Closed);
        Assert.Empty(_master.Asked);
    }

    [Fact]
    public async Task A_person_task_and_a_task_in_the_pool_are_never_closed()
    {
        _tasks.WeeklyChecks.Add(Item("5", "duplicate", labels: ["person"]));
        _tasks.WeeklyChecks.Add(Item("6", "duplicate"));
        _pool.Add("6");

        Assert.Empty(await RunAsync());

        Assert.Empty(_tasks.Closed);
        Assert.Empty(_state.Decisions());
    }

    [Fact]
    public async Task Mode_off_does_nothing()
    {
        _config = new PoolConfig { Unattended = true, Master = new PoolMasterConfig { AnswerHumanQuestions = false } };
        _tasks.WeeklyChecks.Add(Item("5", "split"));

        Assert.Empty(await RunAsync());

        Assert.Empty(_tasks.Closed);
        Assert.Empty(_master.Asked);
    }

    [Fact]
    public async Task The_master_may_keep_the_task_and_is_not_asked_again()
    {
        _master.Answer = _ => new MasterAnswer(true, 2, string.Empty, "Not the same task.", PoolCategories.Other, true);
        _tasks.WeeklyChecks.Add(Item("5", "duplicate"));

        await RunAsync();
        await RunAsync();

        Assert.Empty(_tasks.Closed);
        Assert.Single(_master.Asked);
        Assert.Contains("Not the same task.", Assert.Single(_tasks.Comments).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_group_is_read_from_the_comment()
    {
        Assert.Equal("split", WeeklyCheckReview.GroupOf("Weekly check: split - children 6, 7"));
        Assert.Equal("stale-draft", WeeklyCheckReview.GroupOf("weekly check: Stale-draft"));
        Assert.Null(WeeklyCheckReview.GroupOf("Looks done to me"));
    }
}
