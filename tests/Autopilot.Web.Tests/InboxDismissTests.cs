using System.Net;
using Autopilot.Core.Local;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>
/// #857: a schedule, sync, report or self-update item of the Inbox can be dismissed, and the dismiss undone. A dismissed
/// item stays away until a newer occurrence comes. Parked tasks cannot be dismissed (a question can: InboxQuestionDismissTests).
/// </summary>
public sealed class InboxDismissTests
{
    private const string Inbox = "/api/projects/demo/inbox";

    [Fact]
    public async Task A_sync_item_can_be_dismissed_and_restored_and_a_newer_failure_shows_again()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var store = new SyncWarningStore(ProjectPaths.SyncOutboxFolder(ui.RepoFolder, ui.Workspace.ProjectFolder("demo")));
        var since = new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);
        store.Raise(new SyncWarning("The sync command exited with code 3", since));

        var (status, body) = await ui.PostAsync($"{Inbox}/sync/sync/dismiss");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(body.GetProperty("dismissed").GetBoolean());
        Assert.Empty((await ui.GetAsync(Inbox)).Body.EnumerateArray());
        Assert.Equal(0, (await ui.GetAsync("/api/projects/demo/counts")).Body.GetProperty("inbox").GetInt32());

        var (_, restored) = await ui.PostAsync($"{Inbox}/sync/sync/restore");
        Assert.True(restored.GetProperty("restored").GetBoolean());
        Assert.Equal("sync", Assert.Single((await ui.GetAsync(Inbox)).Body.EnumerateArray()).GetProperty("kind").GetString());

        // Dismissed again, then the sync recovers and fails anew: the new failure is not hidden.
        await ui.PostAsync($"{Inbox}/sync/sync/dismiss");
        store.Clear();
        store.Raise(new SyncWarning("The sync command exited with code 4", since.AddHours(1)));
        var item = Assert.Single((await ui.GetAsync(Inbox)).Body.EnumerateArray());
        Assert.Contains("code 4", item.GetProperty("parkReason").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_report_can_be_dismissed_and_read()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var task = new LocalTaskService(ui.Workspace, "demo").Add("Study it", "Question.", ["research"]);
        var folder = Path.Combine(ui.Workspace.ProjectFolder("demo"), "research");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, task.Number + ".md"), "# Report\nThe findings.");

        var (_, report) = await ui.GetAsync($"{Inbox}/report/{task.Number}");
        Assert.Contains("The findings.", report.GetProperty("text").GetString(), StringComparison.Ordinal);

        var (status, _) = await ui.PostAsync($"{Inbox}/report/{task.Number}/dismiss");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty((await ui.GetAsync(Inbox)).Body.EnumerateArray());
    }

    [Fact]
    public async Task A_parked_task_cannot_be_dismissed_an_unknown_item_is_not_found_and_an_unknown_report_too()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        Assert.Equal(HttpStatusCode.BadRequest, (await ui.PostAsync($"{Inbox}/parked/1/dismiss")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await ui.PostAsync($"{Inbox}/sync/sync/dismiss")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await ui.GetAsync($"{Inbox}/report/99")).Status);
        Assert.False((await ui.PostAsync($"{Inbox}/sync/sync/restore")).Body.GetProperty("restored").GetBoolean());
    }
}
