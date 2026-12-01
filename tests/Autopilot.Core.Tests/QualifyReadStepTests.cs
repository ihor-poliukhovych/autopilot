using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

public sealed class QualifyReadStepTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly PipelineRunStore _store;
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    public QualifyReadStepTests()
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
        public int Reads { get; private set; }

        public string Name => "fake";

        public Task<IReadOnlyList<TrackerItem>> ReadAsync(CancellationToken ct)
        {
            Reads++;
            return Task.FromResult<IReadOnlyList<TrackerItem>>(items);
        }

        public Task WriteAsync(string externalId, TrackerWrite write, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task Read_task_records_title_description_comments_and_tags_in_the_run()
    {
        var tracker = new FakeTracker(
            new TrackerItem("42", "Add login", "Users need a login page.", ["ui", "p1"], false, null, [new TrackerComment("Ann", "Please keep it simple")]));
        var run = _store.Create("42", T0);

        var result = await new QualifyReadStep(tracker, _store).RunAsync(run.Id, T0.AddMinutes(1), CancellationToken.None);

        Assert.True(result.Succeeded);
        Assert.Equal(RunState.Qualifying, result.Run.State);
        Assert.Equal("Add login", result.Task!.Title);
        Assert.Equal("Users need a login page.", result.Task.Description);
        Assert.Equal(["ui", "p1"], result.Task.Tags);
        Assert.Equal("Ann", Assert.Single(result.Task.Comments).Author);

        var recorded = new QualifyReadStep(tracker, _store).RecordedSnapshot(run.Id);
        Assert.Equal("Add login", recorded!.Title);
        Assert.Equal("Please keep it simple", Assert.Single(recorded.Comments).Text);
        Assert.Equal(RunState.Qualifying, _store.Get(run.Id)!.State);
        Assert.Equal([RunState.Created, RunState.Qualifying], _store.Events(run.Id).Select(e => e.ToState));
    }

    [Fact]
    public async Task Missing_task_fails_the_run_with_a_clear_note()
    {
        var run = _store.Create("99", T0);

        var result = await new QualifyReadStep(new FakeTracker(new TrackerItem("1", "Other", "", [], false)), _store)
            .RunAsync(run.Id, T0.AddMinutes(1), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Contains("Task 99 was not found in fake", result.Error);
        Assert.Equal(RunState.Failed, _store.Get(run.Id)!.State);
        Assert.Contains("not found", _store.Events(run.Id)[^1].Note);
        Assert.Equal(NextStep.None, _store.Get(run.Id)!.NextStep);
    }

    [Fact]
    public async Task Running_the_step_again_returns_the_recorded_task_without_a_second_read_or_event()
    {
        var tracker = new FakeTracker(new TrackerItem("7", "T", "B", [], false));
        var step = new QualifyReadStep(tracker, _store);
        var run = _store.Create("7", T0);

        await step.RunAsync(run.Id, T0.AddMinutes(1), CancellationToken.None);
        var again = await step.RunAsync(run.Id, T0.AddMinutes(2), CancellationToken.None);

        Assert.True(again.Succeeded);
        Assert.Equal(1, tracker.Reads);
        Assert.Equal(2, _store.Events(run.Id).Count);
    }

    [Fact]
    public async Task A_finished_run_cannot_be_read_again()
    {
        var run = _store.Create("7", T0);
        _store.Transition(run.Id, RunState.Failed, T0.AddMinutes(1));

        await Assert.ThrowsAsync<IllegalTransitionException>(() =>
            new QualifyReadStep(new FakeTracker(), _store).RunAsync(run.Id, T0.AddMinutes(2), CancellationToken.None));
    }
}
