using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>projects.last_synced_at: set after a real, successful read from the tracker only (#579).</summary>
public sealed class LastSyncedAtTests : IDisposable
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

    private Ws Workspace => new(Path.Combine(_temp, "ws"));

    private LocalTaskService TrackerProject(string key = "shop", string source = ProjectRegistry.AzureDevOpsSource)
    {
        var repo = Path.Combine(_temp, "repo-" + key);
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        new ProjectRegistry(Workspace).Add(new NewProject(key, repo, TaskSource: source));
        return new LocalTaskService(Workspace, key);
    }

    private static WorkItem Item(string id) => new(id, "Title " + id, "Body", [], null, "Active");

    private sealed class Source(bool fail, params WorkItem[] items) : IWorkItemSource
    {
        public Task<IReadOnlyList<WorkItem>> ListOpenAsync(CancellationToken ct) =>
            fail ? throw new InvalidOperationException("tracker down") : Task.FromResult<IReadOnlyList<WorkItem>>(items);

        public Task<WorkItem?> GetAsync(string id, CancellationToken ct) => Task.FromResult<WorkItem?>(null);

        public Task RecordTriageAsync(string id, TriageResult result, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Tracker(bool fail) : IWorkItemTracker
    {
        public string Name => "fake";

        public Task<IReadOnlyList<TrackerItem>> ReadAsync(CancellationToken ct) =>
            fail ? throw new InvalidOperationException("tracker down") : Task.FromResult<IReadOnlyList<TrackerItem>>([new TrackerItem("gh:1", "One", "Body", [], false)]);

        public Task WriteAsync(string externalId, TrackerWrite write, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public void A_project_has_no_sync_time_before_its_first_sync()
    {
        Assert.Null(TrackerProject().LastSyncedAt());
        Assert.Null(TrackerProject("local", ProjectRegistry.LocalSource).LastSyncedAt());
    }

    [Fact]
    public async Task A_successful_sync_sets_the_time()
    {
        var tasks = TrackerProject();
        var before = DateTimeOffset.UtcNow;

        await new TaskSyncService(tasks, new Tracker(fail: false)).ImportAsync(default);

        var at = Assert.NotNull(tasks.LastSyncedAt());
        Assert.InRange(at, before, DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task A_failed_sync_leaves_the_time_unchanged()
    {
        var tasks = TrackerProject();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new TaskSyncService(tasks, new Tracker(fail: true)).ImportAsync(default));
        Assert.Null(tasks.LastSyncedAt());

        await new TaskSyncService(tasks, new Tracker(fail: false)).ImportAsync(default);
        var first = tasks.LastSyncedAt();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new TaskSyncService(tasks, new Tracker(fail: true)).ImportAsync(default));
        Assert.Equal(first, tasks.LastSyncedAt());
    }

    [Fact]
    public async Task A_real_import_sets_the_time_and_a_dry_run_or_a_failed_import_does_not()
    {
        var tasks = TrackerProject();
        var importer = new TrackerImportService(tasks);

        await importer.ImportAsync(new Source(false, Item("1")), null, dryRun: true, default);
        Assert.Null(tasks.LastSyncedAt());
        await Assert.ThrowsAsync<InvalidOperationException>(() => importer.ImportAsync(new Source(true), null, false, default));
        Assert.Null(tasks.LastSyncedAt());

        var before = DateTimeOffset.UtcNow;
        await importer.ImportAsync(new Source(false, Item("1")), null, dryRun: false, default);
        var first = Assert.NotNull(tasks.LastSyncedAt());
        Assert.InRange(first, before, DateTimeOffset.UtcNow);

        await importer.ImportAsync(new Source(false, Item("2")), null, dryRun: true, default);
        Assert.Equal(first, tasks.LastSyncedAt());
        await Assert.ThrowsAsync<InvalidOperationException>(() => importer.ImportAsync(new Source(true), null, false, default));
        Assert.Equal(first, tasks.LastSyncedAt());
    }

    [Fact]
    public void Migration_19_adds_a_nullable_column_and_existing_projects_stay_valid()
    {
        TrackerProject();
        using (var connection = Workspace.Open())
        using (var command = connection.CreateCommand())
        {
            // Back to a database from before migration 019, with the project row already in it.
            command.CommandText = "ALTER TABLE kb_proposals DROP COLUMN base_commit; ALTER TABLE kb_proposals DROP COLUMN revision; ALTER TABLE kb_proposals DROP COLUMN edited; ALTER TABLE kb_proposals DROP COLUMN keeper_prompt_version; ALTER TABLE kb_proposals DROP COLUMN rewrite_reason; ALTER TABLE projects DROP COLUMN last_intake_note; ALTER TABLE projects DROP COLUMN last_intake_at; ALTER TABLE projects DROP COLUMN last_synced_at; DROP INDEX IF EXISTS ix_pool_run_events_project; ALTER TABLE pool_run_events DROP COLUMN project_key; ALTER TABLE runs DROP COLUMN model; ALTER TABLE runs DROP COLUMN model_source; ALTER TABLE runs DROP COLUMN effort; ALTER TABLE runs DROP COLUMN effort_source; ALTER TABLE pool_parked DROP COLUMN code; ALTER TABLE pool_decisions DROP COLUMN chosen_option; ALTER TABLE pool_decisions DROP COLUMN options_json; ALTER TABLE pool_decisions DROP COLUMN carried_from; ALTER TABLE pool_status DROP COLUMN step; ALTER TABLE task_locks DROP COLUMN token; ALTER TABLE task_locks DROP COLUMN expires_at; ALTER TABLE project_locks DROP COLUMN token; ALTER TABLE project_locks DROP COLUMN expires_at; DELETE FROM schema_version WHERE version >= 19;";
            command.ExecuteNonQuery();
        }

        SqliteConnection.ClearAllPools();
        Assert.NotNull(new ProjectRegistry(Workspace).Get("shop"));
        Assert.Null(new LocalTaskService(Workspace, "shop").LastSyncedAt());
    }
}
