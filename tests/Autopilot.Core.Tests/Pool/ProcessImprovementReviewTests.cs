using Autopilot.Core.Config;
using Autopilot.Core.Pool;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>In Autopilot mode the master decides the Inbox question "Should this process improvement go into the pool?" (ADR 0062).</summary>
public sealed class ProcessImprovementReviewTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly PoolService _pool;
    private readonly PoolStateStore _state;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 6, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeMaster _master = new();
    private readonly FakeTasks _tasks = new();
    private PoolConfig _config = new() { Unattended = true, Master = new PoolMasterConfig { AnswerHumanQuestions = true } };

    public ProcessImprovementReviewTests()
    {
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        _pool = new PoolService(workspace, "demo");
        _state = new PoolStateStore(workspace, "demo");
        _tasks.ProcessImprovements.Add(new ProcessImprovementItem("7", "Share the gate cache", "Problem: slow gate.\n\nShould the gate cache be shared?", "Should the gate cache be shared?"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private static MasterAnswer Pick(int option) => new(true, option, string.Empty, "Cheap and safe to try.", PoolCategories.Other, true);

    private Task<IReadOnlyList<PoolDecision>> RunAsync() =>
        new ProcessImprovementReview(_state, _pool, _tasks, () => _config, _clock, _master)
            .RunAsync((_, _) => null, new PoolDecisionLimit(() => _config.Master, _state, _clock), CancellationToken.None);

    [Fact]
    public async Task Mode_off_asks_nobody_and_changes_nothing()
    {
        _config = new PoolConfig { Unattended = true, Master = new PoolMasterConfig { AnswerHumanQuestions = false } };
        _master.Answer = _ => Pick(1);

        Assert.Empty(await RunAsync());

        Assert.Empty(_master.Asked);
        Assert.Empty(_pool.List());
        Assert.Empty(_state.Decisions());
    }

    [Fact]
    public async Task Mode_on_adds_the_task_to_the_pool_and_records_why()
    {
        _master.Answer = _ => Pick(1);

        var made = await RunAsync();

        var decision = Assert.Single(made);
        Assert.Equal(DecisionKinds.ProcessImprovement, decision.Kind);
        Assert.Equal("Cheap and safe to try.", decision.Reason);
        Assert.Equal("7", Assert.Single(_pool.List()).WorkItemId);
        Assert.Equal(decision.Id, Assert.Single(_state.Decisions()).Id);
        Assert.Equal(DecisionKinds.ProcessImprovement, _state.Decisions()[0].Kind);
    }

    [Fact]
    public async Task Mode_on_can_leave_the_task_out_and_does_not_ask_again()
    {
        _master.Answer = _ => Pick(2);

        await RunAsync();
        await RunAsync();

        Assert.Empty(_pool.List());
        Assert.Single(_state.Decisions());
        Assert.Single(_master.Asked);
    }

    [Fact]
    public async Task A_question_the_master_does_not_decide_stays_for_the_person()
    {
        _master.Answer = _ => new MasterAnswer(false, null, string.Empty, "A person should say.", PoolCategories.Other, true);

        Assert.Empty(await RunAsync());

        Assert.Empty(_pool.List());
        Assert.Empty(_state.Decisions());
    }

    [Fact]
    public async Task A_stay_human_category_or_a_secret_stays_for_the_person()
    {
        _master.Answer = _ => new MasterAnswer(true, 1, string.Empty, "Needs a paid plan.", PoolCategories.Paid, true);
        Assert.Empty(await RunAsync());

        _tasks.ProcessImprovements[0] = new ProcessImprovementItem("7", "Rotate", "Use password=hunter2hunter2hunter2 for it.\n\nShould it go in?", "Should it go in?");
        _master.Asked.Clear();
        _master.Answer = _ => Pick(1);
        Assert.Empty(await RunAsync());

        Assert.Empty(_master.Asked);
        Assert.Empty(_pool.List());
        Assert.Empty(_state.Decisions());
    }

    [Fact]
    public async Task Undo_takes_an_added_task_out_of_the_pool_and_the_master_does_not_decide_again()
    {
        _master.Answer = _ => Pick(1);
        var decision = Assert.Single(await RunAsync());

        Assert.True(SelfAnsweredAudit.Undo(_state, _pool, null, decision.Id, "person", _clock.GetUtcNow()));

        Assert.Empty(_pool.List());
        Assert.NotNull(_state.Decision(decision.Id)!.RevertedAt);
        Assert.Empty(await RunAsync());
        Assert.Single(_master.Asked);
    }

    [Fact]
    public void A_person_led_task_is_recognised_by_label_or_text()
    {
        Assert.True(ProcessImprovementReview.IsPersonLed(["person"], "x"));
        Assert.True(ProcessImprovementReview.IsPersonLed([], "Being built.\nDo NOT add this task to the pool."));
        Assert.False(ProcessImprovementReview.IsPersonLed(["process-improvement"], "Add it."));
    }
}
