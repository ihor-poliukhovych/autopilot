using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Done states of a tracker (ADR 0078): the import closes by them, and a finished item is not triaged or run.</summary>
public sealed class TrackerDoneStatesTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    /// <summary>A tracker that only answers reads; every write fails the test.</summary>
    private sealed class ReadOnlyTracker(params WorkItem[] items) : IWorkItemSource
    {
        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>(items);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult(items.FirstOrDefault(i => i.Id == id));

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => throw new InvalidOperationException("Nothing may be written to the tracker.");
    }

    private sealed class NoAgent : IAgentRunner
    {
        public int Runs { get; private set; }

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
        {
            Runs++;
            return Task.FromResult(new AgentRunResult(true, "done", JsonSerializer.SerializeToElement(new { }), 1, TokenUsage.Zero, TimeSpan.Zero, "m", null));
        }
    }

    private sealed class NoFacts : IGateFactsCollector
    {
        public Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct) =>
            throw new InvalidOperationException("The gate must not run.");
    }

    private static WorkItem Item(string id, string state, bool finished = false) =>
        new(id, "Item " + id, "Body " + id, [], "https://tracker.example/items/" + id, state) { Finished = finished };

    [Theory]
    [InlineData("Closed")]
    [InlineData("done")]
    [InlineData(" Removed ")]
    [InlineData("RESOLVED")]
    [InlineData("Completed")]
    public void Without_configured_states_the_built_in_list_applies(string state)
    {
        Assert.True(TrackerDoneStates.IsDone(state));
        Assert.True(TrackerDoneStates.IsDone(state, []));
        Assert.True(TrackerImportService.IsClosed(state));
    }

    [Fact]
    public void Configured_states_replace_the_built_in_list_and_ignore_case_and_spaces()
    {
        string[] configured = ["Rejected", " Duplicate "];

        Assert.True(TrackerDoneStates.IsDone(" rejected ", configured));
        Assert.True(TrackerDoneStates.IsDone("DUPLICATE", configured));
        Assert.False(TrackerDoneStates.IsDone("Resolved", configured));
        Assert.False(TrackerDoneStates.IsDone("Active", configured));
        Assert.False(TrackerDoneStates.IsDone(null, configured));
        Assert.False(TrackerDoneStates.IsDone("Active"));
        Assert.False(TrackerDoneStates.IsDone("  "));
    }

    [Fact]
    public async Task The_import_closes_the_copy_of_an_item_in_a_configured_done_state()
    {
        var tasks = new LocalTaskService(new Ws(Path.Combine(_temp, "ws")), "demo");
        var source = new ReadOnlyTracker(Item("1", "Active"), Item("2", "rejected"), Item("3", "Resolved"), Item("4", "New", finished: true));

        var report = await new TrackerImportService(tasks).ImportAsync(source, null, false, default, ["Rejected", "Duplicate"]);

        Assert.Equal(4, report.Created);
        Assert.False(tasks.FindByExternalId("1")!.Closed);
        Assert.True(tasks.FindByExternalId("2")!.Closed);
        Assert.False(tasks.FindByExternalId("3")!.Closed); // not in the configured list
        Assert.True(tasks.FindByExternalId("4")!.Closed);  // the source itself says it is finished
    }

    [Fact]
    public async Task The_import_without_configured_states_closes_by_the_built_in_list()
    {
        var tasks = new LocalTaskService(new Ws(Path.Combine(_temp, "ws")), "demo");
        var source = new ReadOnlyTracker(Item("1", "Rejected"), Item("2", "Resolved"));

        await new TrackerImportService(tasks).ImportAsync(source, null, false, default);

        Assert.False(tasks.FindByExternalId("1")!.Closed);
        Assert.True(tasks.FindByExternalId("2")!.Closed);
    }

    [Fact]
    public async Task The_pool_treats_a_finished_item_as_gone()
    {
        var tracker = new ReadOnlyTracker(Item("1", "Active"), Item("2", "Resolved", finished: true));
        var tasks = new PipelinePoolTasks(null!, tracker, new TriageStore(Path.Combine(_temp, "project")), null, null!, new AutopilotConfig(), null);

        Assert.False(await tasks.IsGoneAsync("1", default));
        Assert.True(await tasks.IsGoneAsync("2", default));
        Assert.True(await tasks.IsGoneAsync("3", default));
    }

    [Fact]
    public async Task Triage_of_a_finished_item_by_id_is_refused_without_an_agent_run_or_a_write()
    {
        var project = Path.Combine(_temp, "project");
        Directory.CreateDirectory(project);
        var agent = new NoAgent();
        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = project,
            Config = new AutopilotConfig(),
            WorkItems = new ReadOnlyTracker(Item("2", "Resolved", finished: true)),
            Runner = agent,
            Publisher = new LocalPublisher(project),
            Git = new GitClient(project),
            Facts = new NoFacts(),
            WorktreeRoot = Path.Combine(_temp, "wt"),
        });

        var result = Assert.Single(await pipeline.TriageAsync("2", default));

        Assert.False(result.Succeeded);
        Assert.Equal("Work item 2 is finished in the tracker (state Resolved); it is not triaged.", result.Error);
        Assert.Equal(0, agent.Runs);
    }

    [Fact]
    public void A_list_setting_of_a_module_is_kept_as_its_json_text_and_other_kinds_are_refused()
    {
        var config = ConfigLoader.Parse("""
            { "modules": { "workItems": { "type": "local", "settings": { "name": "shop", "states": [ "A", "B" ] } } } }
            """);

        Assert.Equal("shop", config.Modules.WorkItems.Settings["name"]);
        Assert.Equal("[\"A\",\"B\"]", config.Modules.WorkItems.Settings["states"]);
        Assert.True(ModuleSettingsConverter.IsList(config.Modules.WorkItems.Settings["states"]));
        Assert.False(ModuleSettingsConverter.IsList("[System.Id] = 1"));
        Assert.False(ModuleSettingsConverter.IsList("shop"));
        Assert.Throws<ConfigException>(() => ConfigLoader.Parse("""
            { "modules": { "workItems": { "type": "local", "settings": { "count": 5 } } } }
            """));
    }
}
