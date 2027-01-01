using Autopilot.Core.Config;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>With <c>tasks.numbers: tracker</c> a copy of a tracker item is named by the tracker's number (ADR 0132).</summary>
public sealed class TrackerTaskNumbersTests : IDisposable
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

    private LocalTaskService Project(string? numbers)
    {
        var ws = new Ws(Path.Combine(_temp, "ws"));
        var repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        new ProjectRegistry(ws).Add(new NewProject("shop", repo, TaskSource: ProjectRegistry.AzureDevOpsSource));
        if (numbers is not null)
        {
            var folder = ws.ProjectFolder("shop");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "autopilot.json"), "{ \"version\": 1, \"tasks\": { \"numbers\": \"" + numbers + "\" } }");
        }

        return new LocalTaskService(ws, "shop");
    }

    private static LocalTask Import(LocalTaskService tasks, string external) =>
        tasks.Import(new TaskImport(external, "Title " + external, "Body", [], false, null)).Task;

    [Fact]
    public void The_default_keeps_the_copys_own_number()
    {
        var tasks = Project(null);
        var copy = Import(tasks, "13757");

        Assert.Equal(copy.Id, tasks.DisplayNumber(copy));
        Assert.Equal(copy.Number, tasks.ResolveNumber(copy.Number));
        Assert.Equal(13757, tasks.ResolveNumber(13757));
    }

    [Fact]
    public void Tracker_numbers_show_and_accept_the_trackers_number()
    {
        var tasks = Project(TaskNumbers.Tracker);
        var copy = Import(tasks, "13757");

        Assert.Equal("13757", tasks.DisplayNumber(copy));
        Assert.Equal(copy.Number, tasks.ResolveNumber(13757));
    }

    [Fact]
    public void Closing_a_copy_takes_it_off_the_parked_list_and_the_pool_under_its_tracker_id()
    {
        var tasks = Project(null);
        var ws = new Ws(Path.Combine(_temp, "ws"));
        var state = new Autopilot.Core.Pool.PoolStateStore(ws, "shop");
        var pool = new Autopilot.Core.Pool.PoolService(ws, "shop");
        var copy = Import(tasks, "15459");
        var synced = Import(tasks, "15460");
        // The tracker item whose id is the own number of the first copy.
        var other = Import(tasks, copy.Id);
        foreach (var id in new[] { "15459", "15460", other.ExternalId! })
        {
            state.Park(id, null, "Held.", DateTimeOffset.UtcNow);
            pool.Add(id);
        }

        Assert.True(tasks.Close(copy.Number));

        Assert.Equal([copy.Id, "15460"], state.Parked().Select(p => p.WorkItemId).Order(StringComparer.Ordinal));
        Assert.Equal([copy.Id, "15460"], pool.List().Select(e => e.WorkItemId).Order(StringComparer.Ordinal));
        Assert.Contains(tasks.Show(copy.Number)!.History, e => e.Summary == "Removed from the parked list: closed.");

        // Closed in the tracker.
        tasks.Import(new TaskImport("15460", "Title", "Body", [], true, null));

        Assert.Equal([copy.Id], state.Parked().Select(p => p.WorkItemId));
        Assert.Equal([copy.Id], pool.List().Select(e => e.WorkItemId));
        Assert.True(tasks.Get(synced.Number)!.Closed);
    }

    [Fact]
    public void Closing_a_copy_that_was_parked_under_its_own_number_works_as_before()
    {
        var tasks = Project(null);
        var state = new Autopilot.Core.Pool.PoolStateStore(new Ws(Path.Combine(_temp, "ws")), "shop");
        var copy = Import(tasks, "15459");
        state.Park(copy.Id, null, "Held.", DateTimeOffset.UtcNow);

        Assert.True(tasks.Close(copy.Number));

        Assert.Empty(state.Parked());
    }

    [Fact]
    public void A_number_that_is_no_tracker_id_is_the_copys_own_number()
    {
        var tasks = Project(TaskNumbers.Tracker);
        var copy = Import(tasks, "13757");

        Assert.Equal(copy.Number, tasks.ResolveNumber(copy.Number));
    }

    [Fact]
    public void A_copy_without_a_numeric_tracker_id_keeps_its_own_number()
    {
        var tasks = Project(TaskNumbers.Tracker);
        var copy = Import(tasks, "github:12");

        Assert.Equal(copy.Id, tasks.DisplayNumber(copy));
    }

    [Theory]
    [InlineData(TaskNumbers.Tracker, "13757", "13757")]
    [InlineData(null, "13757", null)]
    [InlineData(TaskNumbers.Tracker, "github:12", null)]
    public void A_sync_log_entry_shows_the_number_the_project_uses(string? numbers, string external, string? expected)
    {
        var tasks = Project(numbers);
        var copy = Import(tasks, external);
        var outbox = new Autopilot.Core.Sync.SyncOutbox(Path.Combine(_temp, "outbox"));
        outbox.TryAdd(new Autopilot.Core.Sync.OutboxItem("k1", $$"""{"taskNumber":{{copy.Number}},"event":"merged"}""", DateTimeOffset.UtcNow));

        var entry = Assert.Single(Autopilot.Core.Sync.SyncLog.Last(outbox, 20, tasks));

        Assert.Equal(expected ?? copy.Id, entry.DisplayNumber);
    }

    [Fact]
    public void The_setting_defaults_to_local()
    {
        Assert.Equal(TaskNumbers.Local, ConfigLoader.Parse("{}").Tasks.Numbers);
        Assert.True(TaskNumbers.IsTracker(ConfigLoader.Parse("""{ "tasks": { "numbers": "tracker" } }""").Tasks.Numbers));
    }
}
