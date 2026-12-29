using Autopilot.Core.Gate;
using Autopilot.Core.Local;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

public sealed class LocalTaskTests : IDisposable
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

    private LocalTaskService Service(string project = "demo") => new(new Ws(Path.Combine(_temp, "ws")), project);

    [Fact]
    public void Closing_a_task_removes_it_from_the_pool_and_says_so_in_the_history()
    {
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        var tasks = new LocalTaskService(workspace, "demo");
        var pool = new Autopilot.Core.Pool.PoolService(workspace, "demo");
        var first = tasks.Add("first");
        var second = tasks.Add("second");
        pool.Add(first.Id);
        pool.Add(second.Id);

        Assert.True(tasks.Close(first.Number));

        Assert.Equal([second.Id], pool.List().Select(e => e.WorkItemId));
        Assert.Contains(tasks.Show(first.Number)!.History, e => e.Kind == LocalTaskService.HistoryKind.Pool && e.Summary == "Removed from the pool: closed.");
        Assert.DoesNotContain(tasks.Show(second.Number)!.History, e => e.Kind == LocalTaskService.HistoryKind.Pool);
    }

    [Fact]
    public void Closing_a_parked_task_drops_its_parked_record_and_reopening_does_not_bring_it_back()
    {
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        var tasks = new LocalTaskService(workspace, "demo");
        var pool = new Autopilot.Core.Pool.PoolService(workspace, "demo");
        var state = new Autopilot.Core.Pool.PoolStateStore(workspace, "demo");
        var parked = tasks.Add("parked");
        var other = tasks.Add("other");
        state.Park(parked.Id, null, "It failed.", DateTimeOffset.UtcNow);
        state.Park(other.Id, null, "It failed.", DateTimeOffset.UtcNow);

        Assert.True(tasks.Close(parked.Number));

        Assert.Equal([other.Id], state.Parked().Select(p => p.WorkItemId));
        Assert.Contains(tasks.Show(parked.Number)!.History, e => e.Kind == LocalTaskService.HistoryKind.Pool && e.Summary == "Removed from the parked list: closed.");

        Assert.True(tasks.Reopen(parked.Number));

        Assert.Equal([other.Id], state.Parked().Select(p => p.WorkItemId));
        Assert.Empty(pool.List());
    }

    [Fact]
    public void Closing_a_parent_with_the_last_child_drops_the_parked_record_of_the_parent()
    {
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        var tasks = new LocalTaskService(workspace, "demo");
        var pool = new Autopilot.Core.Pool.PoolService(workspace, "demo");
        var state = new Autopilot.Core.Pool.PoolStateStore(workspace, "demo");
        var parent = tasks.Add("parent");
        var child = tasks.Add("child");
        tasks.SetParent(child.Number, parent.Number);
        state.Park(parent.Id, null, "Split.", DateTimeOffset.UtcNow);
        pool.Add(parent.Id);

        tasks.Close(child.Number);

        Assert.True(tasks.Get(parent.Number)!.Closed);
        Assert.Empty(state.Parked());
        Assert.Empty(pool.List());
    }

    [Fact]
    public void A_tracker_item_that_went_to_a_closed_state_leaves_the_parked_list()
    {
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        var tasks = new LocalTaskService(workspace, "demo");
        var state = new Autopilot.Core.Pool.PoolStateStore(workspace, "demo");
        var (task, _) = tasks.Import(new TaskImport("ext-1", "Imported", "body", [], false));
        state.Park(task.Id, null, "It failed.", DateTimeOffset.UtcNow);

        tasks.Import(new TaskImport("ext-1", "Imported", "body", [], true));

        Assert.Empty(state.Parked());
    }

    [Fact]
    public void A_tracker_item_that_went_to_a_closed_state_leaves_the_pool()
    {
        var workspace = new Ws(Path.Combine(_temp, "ws"));
        var tasks = new LocalTaskService(workspace, "demo");
        var pool = new Autopilot.Core.Pool.PoolService(workspace, "demo");
        var (task, _) = tasks.Import(new TaskImport("ext-1", "Imported", "body", [], false));
        pool.Add(task.Id);

        tasks.Import(new TaskImport("ext-1", "Imported", "body", [], true));

        Assert.Empty(pool.List());
    }

    [Fact]
    public void Numbers_are_per_project_and_start_at_one()
    {
        var a = Service("a");
        var b = Service("b");
        Assert.Equal(1, a.Add("first").Number);
        Assert.Equal(2, a.Add("second").Number);
        Assert.Equal(1, b.Add("other project").Number);
        Assert.Single(b.List());
    }

    [Fact]
    public void Update_changes_the_text_keeps_the_rest_and_records_it_in_the_history()
    {
        var tasks = Service();
        var task = tasks.Add("Old title", "Old body", ["a"]);
        Assert.False(tasks.Update(task.Number, null, null), "nothing to change");
        Assert.True(tasks.Update(task.Number, "New title", null));
        var changed = tasks.Get(task.Number)!;
        Assert.Equal("New title", changed.Title);
        Assert.Equal("Old body", changed.Body);
        Assert.Equal(["a"], changed.Labels);
        Assert.Contains(tasks.Show(task.Number)!.History, e => e.Kind == LocalTaskService.HistoryKind.Updated);
        Assert.Throws<WorkspaceException>(() => tasks.Update(task.Number, " ", null));
        Assert.Throws<WorkspaceException>(() => tasks.Update(99, "x", null));
    }

    [Fact]
    public void Add_requires_a_title_and_normalizes_labels()
    {
        var tasks = Service();
        Assert.Throws<WorkspaceException>(() => tasks.Add("  "));
        var task = tasks.Add(" Fix 404 ", "body", ["bug, ui", "BUG"], "me");
        Assert.Equal("Fix 404", task.Title);
        Assert.Equal(["bug", "ui"], task.Labels);
        Assert.Equal("me", task.Author);
        Assert.False(task.Closed);
    }

    [Fact]
    public void Close_reopen_comment_and_labels_are_recorded_in_history()
    {
        var tasks = Service();
        var n = tasks.Add("task").Number;
        Assert.True(tasks.Close(n));
        Assert.False(tasks.Close(n));
        Assert.Empty(tasks.List());
        Assert.Single(tasks.List(includeClosed: true));
        Assert.True(tasks.Reopen(n));
        tasks.Comment(n, "looks good", "ann");
        Assert.Equal(["a", "b"], tasks.ChangeLabels(n, ["a", "b"], null));
        Assert.Equal(["b"], tasks.ChangeLabels(n, null, ["A"]));
        Assert.Throws<WorkspaceException>(() => tasks.Comment(n, " "));
        Assert.Throws<WorkspaceException>(() => tasks.Close(99));

        var detail = tasks.Show(n)!;
        Assert.Equal("looks good", Assert.Single(detail.Comments).Body);
        Assert.Equal(["created", "closed", "reopened", "labels", "labels"], detail.History.Select(h => h.Kind));
        Assert.Single(tasks.List(label: "b"));
        Assert.Empty(tasks.List(label: "a"));
    }

    [Fact]
    public void Import_is_idempotent_by_external_id()
    {
        var tasks = Service();
        var item = new TaskImport("ado:7", "Title", "Body", ["x"], false, "https://example.test/7");
        Assert.Equal(ImportOutcome.Created, tasks.Import(item).Outcome);
        Assert.Equal(ImportOutcome.Unchanged, tasks.Import(item).Outcome);
        var (task, outcome) = tasks.Import(item with { Title = "New title", Closed = true });
        Assert.Equal(ImportOutcome.Updated, outcome);
        Assert.Equal("New title", task.Title);
        Assert.True(task.Closed);
        Assert.Equal("https://example.test/7", task.ExternalUrl);
        Assert.Single(tasks.List(includeClosed: true));
    }

    [Fact]
    public async Task Pool_work_item_source_reads_the_updated_title_description_and_at_on_the_next_read()
    {
        var tasks = Service();
        var number = tasks.Add("Old title", "Old story\n\n## Acceptance tests\n1. old one", ["a"]).Number;
        var source = new LocalTaskWorkItemSource(tasks, new TriageStore(Path.Combine(_temp, "repo"), Path.Combine(_temp, "data")));
        var before = (await source.GetAsync(number.ToString(), default))!;
        Assert.Equal("Old title", before.Title);
        Assert.Contains("old one", before.Body);

        tasks.UpdateTask(number, "New title", "cli", "New story", new AcceptanceTestsChange { Replace = ["fresh one"] });

        var after = (await source.GetAsync(number.ToString(), default))!;
        Assert.Equal("New title", after.Title);
        Assert.Contains("New story", after.Body);
        Assert.Contains("fresh one", after.Body);
        Assert.DoesNotContain("Old story", after.Body);
        Assert.DoesNotContain("old one", after.Body);
        Assert.Equal(["a"], after.Labels);
    }

    [Fact]
    public async Task Work_item_source_reads_open_tasks_and_records_triage_in_history()
    {
        var root = Path.Combine(_temp, "repo");
        var data = Path.Combine(_temp, "data");
        var tasks = Service();
        tasks.Add("Open one", "do it", ["bug"]);
        tasks.Close(tasks.Add("Closed one").Number);
        var source = new LocalTaskWorkItemSource(tasks, new TriageStore(root, data));

        var open = Assert.Single(await source.ListOpenAsync(default));
        Assert.Equal(("1", "Open one", "do it"), (open.Id, open.Title, open.Body));
        Assert.Equal("open", open.State);
        Assert.Null(await source.GetAsync("nope", default));
        Assert.Equal("1", (await source.GetAsync("#1", default))!.Id);

        await source.RecordTriageAsync("1", new TriageResult(TriageLabel.AgentReady, "clear enough", [], RiskLevel.Low), default);
        Assert.NotNull(await new TriageStore(root, data).LoadAsync("1", default));
        var entry = tasks.Show(1)!.History.Last();
        Assert.Equal("triage", entry.Kind);
        Assert.Equal("clear enough", entry.Detail);
    }

    [Fact]
    public async Task Publisher_decorator_appends_gate_and_draft_to_history()
    {
        var tasks = Service();
        tasks.Add("task");
        var publisher = new TaskHistoryPublisher(new StubPublisher(), tasks);
        var request = new PublishRequest(new WorkItem("1", "task", "", []), "autopilot/1", "diff",
            new GateDecision(GateOutcome.Passed, [new GateFinding("r1", "all fine")]),
            new Evidence("1", null, null, null));
        await publisher.PublishAsync(request, default);

        var kinds = tasks.Show(1)!.History.Select(h => h.Kind).ToList();
        Assert.Equal(["created", "gate", "draft"], kinds);

        // ADR 0323: a refused text shows on the task with its reason.
        const string reason = "The pull request body holds a GitHub token, so nothing was published.";
        await new TaskHistoryPublisher(new RefusingPublisher(reason), tasks).PublishAsync(request, default);
        var last = tasks.Show(1)!.History.Last();
        Assert.Equal("draft", last.Kind);
        Assert.Contains("refused", last.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(reason, last.Detail);
    }

    private sealed class RefusingPublisher(string reason) : IPublisher
    {
        public Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct) =>
            Task.FromResult(new PublishResult(false, string.Empty, reason, Refused: true));
    }

    [Fact]
    public async Task Sync_imports_files_then_exports_only_what_was_not_sent()
    {
        var repo = Path.Combine(_temp, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".autopilot", "tasks"));
        await File.WriteAllTextAsync(Path.Combine(repo, ".autopilot", "tasks", "001-fix.md"), "# Fix it\nLabels: bug\nSome text");
        await File.WriteAllTextAsync(Path.Combine(repo, ".autopilot", "tasks", "002-old.md"), "# Old\nStatus: done");
        var tasks = Service();

        var files = new TaskSyncService(tasks, new FileTaskTracker(new LocalWorkItemSource(repo)));
        Assert.Equal(new SyncImportReport(2, 0, 0), await files.ImportAsync(default));
        Assert.Equal(new SyncImportReport(0, 0, 2), await files.ImportAsync(default));
        Assert.Equal(["Fix it"], tasks.List().Select(t => t.Title));
        Assert.Equal(["bug"], tasks.Get(1)!.Labels);

        // Export: a fake tracker sees comments and results once.
        var tracker = new RecordingTracker();
        var sync = new TaskSyncService(tasks, tracker);
        Assert.True(await sync.ExportAsync(1, default));
        Assert.Equal("file:001", tracker.Writes.Single().Id);
        tracker.Writes.Clear();

        tasks.Comment(1, "hello", "ann");
        tasks.AppendHistory(1, LocalTaskService.HistoryKind.Draft, "Draft ready.", "https://example.test/pr/1");
        Assert.True(await sync.ExportAsync(1, default));
        var write = tracker.Writes.Single().Write;
        Assert.Equal(["ann", "autopilot"], write.Comments!.Select(c => c.Author));
        Assert.Equal("https://example.test/pr/1", write.DraftLink);
        Assert.False(write.Closed);

        tracker.Writes.Clear();
        await sync.ExportAsync(1, default);
        Assert.Empty(tracker.Writes.Single().Write.Comments!);
        Assert.False(await sync.ExportAsync(99, default));
    }

    [Fact]
    public void Migration_creates_the_task_tables()
    {
        using var connection = new Ws(Path.Combine(_temp, "ws")).Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
        using var reader = command.ExecuteReader();
        var tables = new List<string>();
        while (reader.Read())
        {
            tables.Add(reader.GetString(0));
        }

        Assert.Contains("tasks", tables);
        Assert.Contains("task_comments", tables);
        Assert.Contains("task_history", tables);
    }

    private sealed class StubPublisher : IPublisher
    {
        public Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken ct) => Task.FromResult(new PublishResult(true, "/out/1", null));
    }

    private sealed class RecordingTracker : IWorkItemTracker
    {
        public List<(string Id, TrackerWrite Write)> Writes { get; } = [];

        public string Name => "fake";

        public Task<IReadOnlyList<TrackerItem>> ReadAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<TrackerItem>>([]);

        public Task WriteAsync(string externalId, TrackerWrite write, CancellationToken ct)
        {
            Writes.Add((externalId, write));
            return Task.CompletedTask;
        }
    }
}
