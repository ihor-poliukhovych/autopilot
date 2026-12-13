using Autopilot.Core.Config;
using Autopilot.Core.Intake;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>ADR 0175: the Azure DevOps intake as its own automation. Azure DevOps, triage and the pool master are fakes; no clock, timer or network is used.</summary>
public sealed class AdoIntakeAutomationTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly LocalTaskService _tasks;
    private readonly List<WorkItem> _items = [];
    private readonly Dictionary<string, TriageSummary> _triage = [];
    private readonly List<string> _triaged = [];
    private string? _importError;

    public AdoIntakeAutomationTests()
    {
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        var repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        new ProjectRegistry(_workspace).Add(new NewProject("shop", repo));
        _tasks = new LocalTaskService(_workspace, "shop");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class FakeSource(List<WorkItem> items, Func<string?> error) : IWorkItemSource
    {
        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) =>
            error() is { } message ? throw new InvalidOperationException(message) : Task.FromResult<IReadOnlyList<WorkItem>>([.. items]);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult(items.FirstOrDefault(i => i.Id == id));

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Budget(int runs) : IAgentRunBudget
    {
        public bool TryConsume() => runs-- > 0;
    }

    private static WorkItem Item(int id) => new(id.ToString(System.Globalization.CultureInfo.InvariantCulture), "Bug " + id, "It breaks.", ["bug"], $"https://dev.azure.com/o/p/_workitems/edit/{id}");

    private static AzureDevOpsIntakeConfig On() => new() { Enabled = true };

    private AdoIntakeAutomation Automation(int budget = 100, Func<IReadOnlyList<IntakePoolItem>, Func<string?, string, string?>, CancellationToken, Task<IReadOnlyList<PoolDecision>>>? decide = null,
        Func<string, string?>? queue = null) =>
        new(ct => new TrackerImportService(_tasks).ImportAsync(new FakeSource(_items, () => _importError), null, false, ct),
            ct => Task.FromResult<IReadOnlyList<WorkItemListEntry>>([.. _items.Select(i => new WorkItemListEntry(i.Id, i.Title, i.Url, null, null,
                _triage.GetValueOrDefault(i.Id), null, false, null, i.Labels))]),
            (id, _) =>
            {
                _triaged.Add(id);
                _triage[id] = new TriageSummary("agent-ready", "low", "r", DateTimeOffset.UnixEpoch, false);
                return Task.FromResult(true);
            }, new Budget(budget), decide, queue: queue);

    [Fact]
    public async Task A_new_work_item_gets_a_local_copy_is_triaged_and_the_master_decision_goes_to_the_pool_step()
    {
        _items.Add(Item(41));
        IReadOnlyList<IntakePoolItem>? seen = null;
        IReadOnlyList<PoolDecision> Decided(IReadOnlyList<IntakePoolItem> c) =>
            [new PoolDecision(1, c[0].Id, DecisionKinds.IntakeEntry, IntakePoolReview.Question, IntakePoolReview.Options[0], "ok", null, DateTimeOffset.UnixEpoch, null)];

        var report = await Automation(decide: (c, _, _) => { seen = c; return Task.FromResult(Decided(c)); }).RunAsync(On(), default);

        Assert.Equal(1, report.Created);
        Assert.Equal("41", Assert.Single(_tasks.List(includeClosed: true)).ExternalId);
        Assert.Equal(["41"], _triaged);
        Assert.Equal(["41"], seen!.Select(i => i.Id));
        Assert.Equal(["41"], report.AddedToPool);
        Assert.True(report.MasterDecided);
        Assert.Contains("1 tasks created, 1 triaged", report.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_run_with_no_change_creates_and_triages_nothing()
    {
        _items.Add(Item(41));
        await Automation().RunAsync(On(), default);

        var second = await Automation().RunAsync(On(), default);

        Assert.Equal(0, second.Created);
        Assert.Single(_tasks.List(includeClosed: true));
        Assert.Single(_triaged);
        Assert.False(second.HasNews);
        Assert.StartsWith(AdoIntakeReport.NothingNew, second.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_untriaged_earlier_item_and_an_item_with_stale_triage_are_triaged_within_the_budget()
    {
        _items.AddRange([Item(41), Item(42), Item(43)]);
        _triage["42"] = new TriageSummary("agent-ready", "low", "r", DateTimeOffset.UnixEpoch, Stale: true);
        _triage["43"] = new TriageSummary("agent-ready", "low", "r", DateTimeOffset.UnixEpoch, Stale: false);

        var report = await Automation(budget: 1).RunAsync(On(), default);

        Assert.Equal(["41"], _triaged);
        Assert.Equal(1, report.TriageLeft);
        Assert.NotNull(report.StoppedBecause);
    }

    [Fact]
    public async Task A_failed_import_returns_the_error_and_changes_no_task_and_triages_nothing()
    {
        _items.Add(Item(41));
        _importError = "Azure DevOps sign-in failed.";

        var report = await Automation().RunAsync(On(), default);

        Assert.False(report.Succeeded);
        Assert.Equal("Could not check: Azure DevOps sign-in failed.", report.Text);
        Assert.Empty(_tasks.List(includeClosed: true));
        Assert.Empty(_triaged);
    }

    [Fact]
    public async Task AutoQueue_agent_ready_queues_the_item_and_off_queues_nothing()
    {
        _items.Add(Item(41));
        var queued = new List<string>();

        var off = await Automation(queue: id => { queued.Add(id); return null; }).RunAsync(On() with { AutoQueue = IntakeAutoQueue.Off }, default);
        Assert.Empty(queued);
        Assert.Contains("agent-ready but autoQueue is off", off.Text, StringComparison.Ordinal);

        _triage.Clear();
        var ready = await Automation(queue: id => { queued.Add(id); return null; }).RunAsync(On() with { AutoQueue = IntakeAutoQueue.AgentReady }, default);
        Assert.Equal(["41"], queued);
        Assert.Equal(["41"], ready.AddedToPool);
    }
}
