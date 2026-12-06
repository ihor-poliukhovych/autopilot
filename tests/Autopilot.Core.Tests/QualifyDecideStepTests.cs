using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

public sealed class QualifyDecideStepTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly PipelineRunStore _store;
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    public QualifyDecideStepTests()
    {
        _store = new PipelineRunStore(new Ws(Path.Combine(_temp, "ws")), "demo");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class FakeTracker(params TrackerItem[] items) : IWorkItemTracker
    {
        public string Name => "fake";

        public Task<IReadOnlyList<TrackerItem>> ReadAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<TrackerItem>>(items);

        public Task WriteAsync(string externalId, TrackerWrite write, CancellationToken ct) => Task.CompletedTask;
    }

    private async Task<PipelineRun> ReadRunAsync(TrackerItem item)
    {
        var run = _store.Create(item.ExternalId, T0);
        await new QualifyReadStep(new FakeTracker(item), _store).RunAsync(run.Id, T0.AddMinutes(1), CancellationToken.None);
        return run;
    }

    [Fact]
    public async Task A_clear_task_is_qualified_with_a_reason_and_the_run_moves_to_qualified()
    {
        var run = await ReadRunAsync(new TrackerItem("1", "Add login", "Users need a login page with email and password.", ["ui"], false));

        var result = new QualifyDecideStep(_store).Run(run.Id, T0.AddMinutes(2));

        Assert.True(result.Succeeded);
        Assert.Equal(QualifyOutcome.Qualified, result.Decision!.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(result.Decision.Reason));
        Assert.Equal(RunState.Qualified, _store.Get(run.Id)!.State);
        Assert.Equal(NextStep.Implement, _store.Get(run.Id)!.NextStep);
    }

    [Fact]
    public async Task A_task_without_a_description_needs_a_human_and_says_why()
    {
        var run = await ReadRunAsync(new TrackerItem("2", "Fix it", "  ", [], false));

        var result = new QualifyDecideStep(_store).Run(run.Id, T0.AddMinutes(2));

        Assert.Equal(QualifyOutcome.NeedsHuman, result.Decision!.Outcome);
        Assert.Contains("no description", result.Decision.Reason);
        Assert.Equal(RunState.NeedsHuman, _store.Get(run.Id)!.State);
        Assert.Equal(NextStep.WaitForPerson, _store.Get(run.Id)!.NextStep);
    }

    [Fact]
    public async Task A_hold_tag_needs_a_human_even_with_a_good_description()
    {
        var run = await ReadRunAsync(new TrackerItem("3", "T", "A long and clear description of the work.", ["Blocked"], false));

        var result = new QualifyDecideStep(_store).Run(run.Id, T0.AddMinutes(2));

        Assert.Equal(QualifyOutcome.NeedsHuman, result.Decision!.Outcome);
        Assert.Contains("Blocked", result.Decision.Reason);
    }

    [Fact]
    public async Task Deciding_again_returns_the_recorded_decision_without_a_second_event()
    {
        var run = await ReadRunAsync(new TrackerItem("4", "T", "A long and clear description of the work.", [], false));
        var step = new QualifyDecideStep(_store);

        var first = step.Run(run.Id, T0.AddMinutes(2));
        var again = step.Run(run.Id, T0.AddMinutes(3));

        Assert.Equal(first.Decision, again.Decision);
        Assert.Equal(3, _store.Events(run.Id).Count);
    }

    [Fact]
    public void A_run_that_was_not_read_cannot_be_decided()
    {
        var run = _store.Create("5", T0);

        Assert.Throws<IllegalTransitionException>(() => new QualifyDecideStep(_store).Run(run.Id, T0.AddMinutes(1)));
    }
}
