using Autopilot.Core.Local;
using Autopilot.Core.Sync;

namespace Autopilot.Web.Tests;

/// <summary>A failing sync command is one Inbox entry for the project, however many events failed (#588).</summary>
public sealed class InboxSyncWarningTests
{
    private const string Inbox = "/api/projects/demo/inbox";

    [Fact]
    public async Task A_sync_warning_is_one_inbox_entry_and_it_goes_when_the_warning_is_cleared()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var store = new SyncWarningStore(ProjectPaths.SyncOutboxFolder(ui.RepoFolder, ui.Workspace.ProjectFolder("demo")));
        var since = new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);
        store.Raise(new SyncWarning("The sync command exited with code 3", since));
        store.Raise(new SyncWarning("The sync command exited with code 4", since.AddMinutes(1))); // a second failing event

        var (_, items) = await ui.GetAsync(Inbox);

        var item = Assert.Single(items.EnumerateArray());
        Assert.Equal("sync", item.GetProperty("kind").GetString());
        Assert.Contains("code 3", item.GetProperty("parkReason").GetString());

        store.Clear();
        var (_, after) = await ui.GetAsync(Inbox);
        Assert.Empty(after.EnumerateArray());
    }
}
