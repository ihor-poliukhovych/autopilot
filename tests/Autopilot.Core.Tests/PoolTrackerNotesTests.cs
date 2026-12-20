using System.Globalization;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Local;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Notes for the next attempt at a task that lives in a tracker, where the pool cannot edit the text.</summary>
public sealed class PoolTrackerNotesTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly PoolStateStore _state;

    public PoolTrackerNotesTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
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

    [Fact]
    public async Task A_tracker_task_keeps_the_notes_in_the_workspace_and_the_next_attempt_sees_them()
    {
        var tracker = new TrackerItems(new WorkItem("101", "Fix the report", "The report is empty.", []));
        var tasks = new PipelinePoolTasks(null!, tracker, new TriageStore(Path.Combine(_temp, "project")), null, null!, new AutopilotConfig(), null, _state);

        await tasks.AnswerAsync("101", "Notes for the next attempt (pool master): touch the exporter only.", default);

        var seen = await new PoolNotesWorkItemSource(tracker, _state).GetAsync("101", default);
        Assert.StartsWith("The report is empty.", seen!.Body, StringComparison.Ordinal);
        Assert.Contains("touch the exporter only", seen.Body, StringComparison.Ordinal);
        Assert.Equal("The report is empty.", (await tracker.GetAsync("101", default))!.Body); // the tracker text is untouched
    }

    [Fact]
    public async Task Notes_do_not_make_an_earlier_triage_look_out_of_date()
    {
        var item = new WorkItem("101", "Fix the report", "The report is empty.", []);
        var triage = new TriageStore(Path.Combine(_temp, "project"));
        await triage.SaveAsync(item, new TriageResult(TriageLabel.AgentReady, "ok", ["a"], RiskLevel.Low), default);
        var tracker = new TrackerItems(item);
        var tasks = new PipelinePoolTasks(null!, new PoolNotesWorkItemSource(tracker, _state), triage, null, null!, new AutopilotConfig(), null, _state);

        await tasks.AnswerAsync("101", "Try the exporter.", default);

        Assert.Equal(PoolTriageState.AgentReady, (await tasks.TriageStateAsync("101", default)).State);
    }

    [Fact]
    public async Task A_tracker_id_that_looks_like_a_workspace_task_number_still_goes_to_the_notes()
    {
        var local = new LocalTaskService(_workspace, "demo");
        var own = local.Add("A local task", "Local text.", [], "test");
        var tracker = new TrackerItems(new WorkItem(own.Id, "Tracker item", "Tracker text.", []));
        var tasks = new PipelinePoolTasks(null!, tracker, new TriageStore(Path.Combine(_temp, "project")), local, null!, new AutopilotConfig(), null, _state);

        await tasks.AnswerAsync(own.Id, "A note.", default);

        Assert.Equal(["A note."], _state.Notes(own.Id));
        Assert.Equal("Local text.", local.Get(int.Parse(own.Id, CultureInfo.InvariantCulture))!.Body);
    }

    [Fact]
    public async Task A_depends_on_label_on_the_copy_of_a_tracker_item_reaches_the_pool_and_survives_a_re_import()
    {
        var local = new LocalTaskService(_workspace, "demo");
        local.Import(new TaskImport("200", "First", "Text.", ["bug"], false));
        var copy = local.Import(new TaskImport("201", "Second", "Text.", ["bug"], false)).Task;
        local.ChangeLabels(copy.Number, ["depends-on:200"], null);

        var reimported = local.Import(new TaskImport("201", "Second", "Text.", ["feature"], false));

        Assert.Equal(ImportOutcome.Updated, reimported.Outcome);
        Assert.Contains("depends-on:200", reimported.Task.Labels);
        Assert.Contains("feature", reimported.Task.Labels);
        Assert.DoesNotContain("bug", reimported.Task.Labels);

        var tracker = new TrackerItems(new WorkItem("201", "Second", "Text.", ["feature"]));
        var tasks = new PipelinePoolTasks(null!, tracker, new TriageStore(Path.Combine(_temp, "project")), local, null!, new AutopilotConfig(), null, _state);
        Assert.Equal(["200"], (await tasks.DescribeAsync("201", default))!.DependsOn);
    }

    // ADR 0246: an agent-ready triage that names a removed acceptance test takes it out of the task's list before the task is agent-ready.
    [Fact]
    public async Task A_recorded_answer_that_removes_an_acceptance_test_changes_the_list_and_keeps_the_triage_current()
    {
        var local = new LocalTaskService(_workspace, "demo");
        var task = local.Add("Export", AcceptanceTestsSection.Compose("Export the report.", ["Header row", "Second test", "Footer"]), [], "test");
        var triageStore = new TriageStore(Path.Combine(_temp, "project"));
        var source = new LocalTaskWorkItemSource(local, triageStore);
        var tasks = new PipelinePoolTasks(null!, source, triageStore, local, null!, new AutopilotConfig(), null, _state);
        var item = (await source.GetAsync(task.Id, default))!;
        await triageStore.SaveAsync(item, new TriageResult(TriageLabel.AgentReady, "ok", ["a"], RiskLevel.Low, AcceptanceTests: ["Header row", "Second test", "Footer"]) { RemovedAcceptanceTests = [2] }, default);

        // Stored by a route that is not the pool's re-triage (CLI or web triage): the pool's read applies it.
        Assert.Equal(PoolTriageState.AgentReady, (await tasks.TriageStateAsync(task.Id, default)).State);

        var after = local.Get(task.Number)!;
        var (_, list) = AcceptanceTestsSection.Parse(after.Body);
        Assert.Equal(["Header row", "Footer"], list);
        Assert.Equal(["Second test"], RemovedAcceptanceTests.Parse(after.Body));
        Assert.Contains(local.Show(task.Number)!.History, h => h.Summary.Contains("acceptance test 2 removed", StringComparison.Ordinal));
        Assert.Equal(PoolTriageState.AgentReady, (await tasks.TriageStateAsync(task.Id, default)).State);
        var stored = (await triageStore.LoadRecordAsync(task.Id, default))!.Result;
        Assert.Equal(["Header row", "Footer"], stored.AcceptanceTests);
        Assert.Null(stored.RemovedAcceptanceTests);
    }

    [Fact]
    public void Notes_are_kept_per_task_in_order_and_can_be_cleared()
    {
        var at = DateTimeOffset.UtcNow;
        _state.AddNote("1", "first", at);
        _state.AddNote("1", "second", at);
        _state.AddNote("2", "other", at);

        Assert.Equal(["first", "second"], _state.Notes("1"));
        _state.ClearNotes("1");
        Assert.Empty(_state.Notes("1"));
        Assert.Equal(["other"], _state.Notes("2"));
    }

    private sealed class TrackerItems(WorkItem item) : IWorkItemSource
    {
        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>([item]);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult(id == item.Id ? item : null);

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;
    }
}
