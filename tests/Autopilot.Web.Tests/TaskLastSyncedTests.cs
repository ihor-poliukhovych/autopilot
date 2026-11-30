using System.Net;
using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>The task detail response carries the project's last tracker sync time as lastSyncedAt (#579).</summary>
public sealed class TaskLastSyncedTests
{
    private sealed class Source(params WorkItem[] items) : IWorkItemSource
    {
        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<WorkItem>>(items);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult<WorkItem?>(null);

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task A_local_project_has_no_last_sync_time()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        new LocalTaskService(ui.Workspace, "demo").Add("Local task");

        var (status, body) = await ui.GetAsync("/api/projects/demo/tasks/1");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("lastSyncedAt").ValueKind);
    }

    [Fact]
    public async Task A_tracker_project_has_no_time_before_the_first_sync_and_the_stored_time_after_it()
    {
        await using var ui = new UiFixture();
        var (created, _) = await ui.PostAsync("/api/projects", ui.Draft("shop", "azure-devops"));
        Assert.Equal(HttpStatusCode.Created, created);
        var tasks = new LocalTaskService(ui.Workspace, "shop");
        var importer = new TrackerImportService(tasks);
        await importer.ImportAsync(new Source(new WorkItem("7", "From the tracker", "Body", [], null, "Active")), null, dryRun: true, default);
        tasks.Import(new TaskImport("7", "From the tracker", "Body", [], false));

        var (before, beforeBody) = await ui.GetAsync("/api/projects/shop/tasks/1");
        Assert.Equal(HttpStatusCode.OK, before);
        Assert.Equal(JsonValueKind.Null, beforeBody.GetProperty("lastSyncedAt").ValueKind);

        await importer.ImportAsync(new Source(new WorkItem("7", "From the tracker", "Body", [], null, "Active")), null, dryRun: false, default);
        var stored = tasks.LastSyncedAt();
        Assert.NotNull(stored);

        var (after, afterBody) = await ui.GetAsync("/api/projects/shop/tasks/1");
        Assert.Equal(HttpStatusCode.OK, after);
        Assert.Equal(stored, afterBody.GetProperty("lastSyncedAt").GetDateTimeOffset());
    }
}
