using Autopilot.Core.Local;
using Autopilot.Core.Sync;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary><c>sync log</c> lists the last deliveries from the project's outbox.</summary>
public sealed class SyncCommandTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string WorkspacePath => _temp.Combine("ws");

    private async Task<TestRepo> SetUpAsync()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["a.cs"] = "class A {}" });
        var output = new StringWriter();
        var add = await CliApp.RunAsync(["project", "add", "shop", "--repo", repo.Root, "--workspace", WorkspacePath], new CliContext(TextReader.Null, output, output) { DoctorChecksTools = false });
        Assert.Equal(0, add);
        return repo;
    }

    private async Task<(int Exit, string Out)> RunAsync(params string[] extra)
    {
        var output = new StringWriter();
        var context = new CliContext(TextReader.Null, output, output) { DoctorChecksTools = false };
        var exit = await CliApp.RunAsync([.. new[] { "sync", "log", "--project", "shop", "--workspace", WorkspacePath }, .. extra], context);
        return (exit, output.ToString());
    }

    private static OutboxItem Item(string key, int task, string syncEvent, DateTimeOffset at) =>
        new(key, $$"""{"taskNumber":{{task}},"externalId":"EXT-{{task}}","event":"{{syncEvent}}"}""", at);

    [Fact]
    public async Task Lists_the_last_deliveries_with_event_task_exit_code_time_and_result()
    {
        using var repo = await SetUpAsync();
        var outbox = new SyncOutbox(ProjectPaths.SyncOutboxFolder(repo.Root, Path.Combine(WorkspacePath, "projects", "shop")));
        var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        outbox.TryAdd(Item("k1", 7, "merged", t0));
        outbox.MarkDelivered("k1", t0.AddMinutes(1), 0);
        outbox.TryAdd(Item("k2", 8, "failed", t0.AddHours(1)));
        outbox.MarkFailed("k2", 3, "boom");

        var (exit, text) = await RunAsync();

        Assert.Equal(0, exit);
        var lines = text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("merged", lines[^1]);
        Assert.Contains("#7", lines[^1]);
        Assert.Contains("2026-12-01 10:01:00", lines[^1]);
        Assert.Contains("delivered", lines[^1]);
        Assert.Contains("failed", lines[1]);
        Assert.Contains("#8", lines[1]);
        Assert.Contains(" 3 ", lines[1]);
        Assert.Contains("failing", lines[1]);
        Assert.Contains("boom", lines[1]);
    }

    [Fact]
    public async Task Limit_keeps_only_the_newest_deliveries()
    {
        using var repo = await SetUpAsync();
        var outbox = new SyncOutbox(ProjectPaths.SyncOutboxFolder(repo.Root, Path.Combine(WorkspacePath, "projects", "shop")));
        var t0 = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        outbox.TryAdd(Item("k1", 1, "queued", t0));
        outbox.TryAdd(Item("k2", 2, "started", t0.AddMinutes(1)));

        var (_, text) = await RunAsync("--limit", "1");

        Assert.Contains("#2", text);
        Assert.DoesNotContain("#1", text);
    }

    [Fact]
    public async Task With_tracker_numbers_on_it_prints_the_trackers_number()
    {
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["a.cs"] = "class A {}" });
        var output = new StringWriter();
        var add = await CliApp.RunAsync(["project", "add", "shop", "--repo", repo.Root, "--source", "azure-devops", "--workspace", WorkspacePath], new CliContext(TextReader.Null, output, output) { DoctorChecksTools = false });
        Assert.Equal(0, add);
        var folder = Path.Combine(WorkspacePath, "projects", "shop");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "autopilot.json"), """{ "version": 1, "tasks": { "numbers": "tracker" } }""");
        var copy = new Autopilot.Core.Tasks.LocalTaskService(new Autopilot.Core.Workspace.Workspace(WorkspacePath), "shop")
            .Import(new Autopilot.Core.Tasks.TaskImport("13757", "Title", "Body", [], false, null)).Task;
        var outbox = new SyncOutbox(ProjectPaths.SyncOutboxFolder(repo.Root, folder));
        outbox.TryAdd(Item("k1", copy.Number, "merged", new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero)));

        var (exit, text) = await RunAsync();

        Assert.Equal(0, exit);
        Assert.Contains("#13757", text);
    }

    [Fact]
    public async Task Without_deliveries_it_says_so()
    {
        using var repo = await SetUpAsync();

        var (exit, text) = await RunAsync();

        Assert.Equal(0, exit);
        Assert.Contains("No sync deliveries yet", text);
    }
}
