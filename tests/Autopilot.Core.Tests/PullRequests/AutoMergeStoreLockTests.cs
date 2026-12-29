using Autopilot.Core.Gate;
using Autopilot.Core.PullRequests;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.PullRequests;

/// <summary>The lock file of <c>auto-merge.json</c> (ADR 0306): a writer that cannot get it gives up, and a publish survives that.</summary>
public sealed class AutoMergeStoreLockTests : IDisposable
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

    private static FileStream Hold(string folder)
    {
        Directory.CreateDirectory(folder);
        return new FileStream(Path.Combine(folder, AutoMergeStore.LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public void A_write_is_refused_while_another_handle_holds_the_lock_file()
    {
        var store = new AutoMergeStore(_temp, TimeSpan.Zero);
        using (Hold(_temp))
        {
            Assert.Throws<IOException>(() => store.Set("1", new AutoMergeDecision(true, "a")));
        }

        Assert.Empty(store.All());
    }

    [Fact]
    public async Task A_publish_succeeds_and_the_history_says_so_when_its_decision_cannot_be_stored()
    {
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        var tasks = new LocalTaskService(workspace, "shop");
        var task = tasks.Add("Add the thing");
        var publisher = new AutoMergeRecordingPublisher(new On(), tasks, lockWait: TimeSpan.Zero);
        PublishResult result;
        using (Hold(workspace.ProjectFolder("shop")))
        {
            result = await publisher.PublishAsync(new PublishRequest(new WorkItem(task.Id, task.Title, string.Empty, []), "autopilot/1", string.Empty,
                new GateDecision(GateOutcome.Passed, []), null!), default);
        }

        Assert.True(result.Succeeded);
        Assert.Contains(tasks.Show(task.Number)!.History, h => h.Summary == "The auto-merge decision could not be stored.");
        // ADR 0311: the history line is not the only trace; the Inbox gets a signal.
        var signal = Assert.Single(Autopilot.Core.Pool.TaskSignal.Since(new Autopilot.Core.Pool.PoolRunEventStore(workspace, "shop"), DateTimeOffset.MinValue));
        Assert.Equal(Autopilot.Core.Pool.TaskSignalKinds.AutoMergeNotStored, signal.Kind);
        Assert.Equal(task.Id, signal.TaskId);
    }

    private sealed class On : IPublisher
    {
        public Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct) => Task.FromResult(
            new PublishResult(true, "https://github.com/acme/shop/pull/7", null, AutoMerge: new AutoMergeDecision(true, "auto-merge on", "c1")));
    }
}
