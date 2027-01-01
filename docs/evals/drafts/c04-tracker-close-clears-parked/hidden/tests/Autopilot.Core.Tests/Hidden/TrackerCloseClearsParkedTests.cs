using Autopilot.Core.Config;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Hidden;

/// <summary>Hidden acceptance tests of case c04: closing the copy of a tracker item clears it under its tracker id too.</summary>
public sealed class TrackerCloseClearsParkedTests : IDisposable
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

    private (LocalTaskService Tasks, PoolStateStore State, PoolService Pool) Project()
    {
        var ws = new Ws(Path.Combine(_temp, "ws"));
        var repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        new ProjectRegistry(ws).Add(new NewProject("shop", repo, TaskSource: ProjectRegistry.AzureDevOpsSource));
        return (new LocalTaskService(ws, "shop"), new PoolStateStore(ws, "shop"), new PoolService(ws, "shop"));
    }

    private static LocalTask Import(LocalTaskService tasks, string external) =>
        tasks.Import(new TaskImport(external, "Title " + external, "Body", [], false, null)).Task;

    [Fact]
    public void Closing_a_copy_takes_it_off_the_parked_list_and_the_pool_under_its_tracker_id()
    {
        var (tasks, state, pool) = Project();
        var copy = Import(tasks, "15459");
        var other = Import(tasks, "15460");
        foreach (var id in new[] { "15459", "15460" })
        {
            state.Park(id, null, "Held.", DateTimeOffset.UtcNow);
            pool.Add(id);
        }

        Assert.True(tasks.Close(copy.Number));

        Assert.Equal(["15460"], state.Parked().Select(p => p.WorkItemId));
        Assert.Equal(["15460"], pool.List().Select(e => e.WorkItemId));
        Assert.False(tasks.Get(other.Number)!.Closed);
    }

    [Fact]
    public void A_copy_parked_under_its_own_number_is_still_cleared()
    {
        var (tasks, state, _) = Project();
        var copy = Import(tasks, "15459");
        state.Park(copy.Id, null, "Held.", DateTimeOffset.UtcNow);

        Assert.True(tasks.Close(copy.Number));

        Assert.Empty(state.Parked());
    }
}
