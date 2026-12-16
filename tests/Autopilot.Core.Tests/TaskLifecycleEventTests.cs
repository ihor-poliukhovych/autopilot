using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Scheduling;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests;

/// <summary>Task 897 (ADR 0110): lifecycle events are written once per change into the project's event log and handed once to each automation.</summary>
public sealed class TaskLifecycleEventTests : IDisposable
{
    private const string Link = "https://github.com/acme/widgets/pull/9";
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly LocalTaskService _tasks;
    private readonly PromptScheduleStore _store;
    private readonly FakeAgent _agent = new();

    public TaskLifecycleEventTests()
    {
        Directory.CreateDirectory(Path.Combine(_temp, "repo"));
        _workspace = new Ws(Path.Combine(_temp, "ws"));
        _tasks = new LocalTaskService(_workspace, "shop");
        _store = new PromptScheduleStore(_workspace, "shop");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class FakeAgent : IAgentRunner
    {
        public List<string> Prompts { get; } = [];

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
        {
            lock (Prompts)
            {
                Prompts.Add(request.Prompt);
            }

            return Task.FromResult(new AgentRunResult(true, "ok", null, 1, TokenUsage.Zero, TimeSpan.FromSeconds(1), "m", null, 0.1m));
        }
    }

    private TaskEventLog Log => TaskEventLog.For(_workspace, "shop");

    private PromptSchedule Automation(string id, string kind, string? source = null, string? reason = null, string? label = null) =>
        _store.Add(new PromptSchedule(id, id, "Handle it.", ScheduleEventKinds.RepeatWord, "00:00")
        {
            Enabled = true,
            EventKind = kind,
            EventSource = source,
            EventReason = reason,
            EventLabel = label,
        });

    private async Task<int> TickAsync()
    {
        var runner = new ScheduledPromptRunner(_store, _agent, Path.Combine(_temp, "repo"), Path.Combine(_temp, "runs"), ["dotnet build"]);
        var fired = await new ScheduleTicker(_store, runner, new WorkspaceScheduleEventSource(_workspace, "shop")).TickAsync(CancellationToken.None);
        return fired.Count;
    }

    private MergedTaskCloser Closer() =>
        new(_tasks, new RunStore(_workspace, "shop"), new PoolStateStore(_workspace, "shop"), new PoolService(_workspace, "shop"),
            new GitClient(Path.Combine(_temp, "repo")), "main", prLink: () => Link);

    [Fact]
    public void A_new_task_writes_imported_once_with_the_common_payload()
    {
        var task = _tasks.Import(new TaskImport("github:acme/widgets#41", "From github", "text", ["bug"], false)).Task;
        _tasks.Import(new TaskImport("github:acme/widgets#41", "From github", "text", ["bug"], false));

        var evt = Assert.Single(Log.OfTask(task.Number));
        Assert.Equal(TaskEventNames.Imported, evt.Event);
        Assert.Equal("github", evt.Source);
        Assert.Equal("github:acme/widgets#41", evt.ExternalId);
        Assert.Equal("From github", evt.Title);
        Assert.Equal(["bug"], evt.Labels);
        Assert.Equal("shop", evt.Project);
        Assert.False(Log.Record(TaskEventNames.Imported, task.Number, "github:acme/widgets#41"), "a replay records nothing");
        Assert.Equal("local", Assert.Single(Log.OfTask(_tasks.Add("local one").Number)).Source);
    }

    [Fact]
    public async Task Released_comes_before_closed_and_a_second_close_writes_nothing_new()
    {
        var task = _tasks.Import(new TaskImport("github:acme/widgets#7", "Fix it", "x", [], false)).Task;
        var released = new ReleasedTask(task.Number, task.Title, $"autopilot/{task.Number}", "abc1234567");

        Assert.Equal(1, await Closer().CloseAsync([released]));
        Assert.Equal(0, await Closer().CloseAsync([released]));

        var events = Log.OfTask(task.Number).Select(e => e.Event).ToList();
        Assert.Equal([TaskEventNames.Imported, TaskEventNames.Released, TaskEventNames.Closed], events.OrderBy(e => Log.OfTask(task.Number).First(x => x.Event == e).At).ToList());
        var evt = Log.OfTask(task.Number).Single(e => e.Event == TaskEventNames.Released);
        Assert.Equal("abc1234567", evt.Commit);
        Assert.Equal("main", evt.BaseBranch);
        Assert.Equal(Link, evt.PullRequest);
        Assert.Equal(TaskEventNames.CloseReasons.Released, Log.OfTask(task.Number).Single(e => e.Event == TaskEventNames.Closed).Reason);
    }

    [Fact]
    public async Task An_automation_on_task_released_gets_the_facts_and_a_second_tick_does_not_fire_it_again()
    {
        Automation("on-release", "task-released");
        var task = _tasks.Import(new TaskImport("github:acme/widgets#7", "Fix the thing", "x", [], false)).Task;
        await Closer().CloseAsync([new ReleasedTask(task.Number, task.Title, "autopilot/1", "deadbeef01")]);

        Assert.Equal(1, await TickAsync());
        Assert.Equal(0, await TickAsync());

        var prompt = Assert.Single(_agent.Prompts);
        Assert.Contains($"Task: #{task.Number} Fix the thing", prompt);
        Assert.Contains("External id: github:acme/widgets#7", prompt);
        Assert.Contains("Commit: deadbeef01", prompt);
        Assert.Contains($"Pull request: {Link}", prompt);
    }

    [Fact]
    public async Task Each_automation_handles_an_event_once_and_none_blocks_another()
    {
        Automation("one", "task-imported");
        Automation("two", "task-imported");
        _tasks.Add("anything");

        Assert.Equal(2, await TickAsync());
        Assert.Equal(0, await TickAsync());
    }

    [Fact]
    public async Task A_source_filter_fires_only_for_that_source_and_a_reason_filter_for_that_reason()
    {
        Automation("gh-only", "task-imported", source: "github");
        Automation("by-person", "task-closed", reason: "by-person");
        var local = _tasks.Add("local task");
        var github = _tasks.Import(new TaskImport("github:acme/widgets#3", "Gh task", "x", [], false)).Task;

        Assert.Equal(1, await TickAsync());
        Assert.Contains("External id: github:acme/widgets#3", Assert.Single(_agent.Prompts));

        _tasks.Close(local.Number, "me");
        await Closer().CloseAsync([new ReleasedTask(github.Number, github.Title, "b", "c0ffee")]);
        Assert.Equal(1, await TickAsync());
        Assert.Contains($"Task: #{local.Number}", _agent.Prompts[1]);
    }

    [Fact]
    public async Task The_three_old_kinds_fire_from_the_log()
    {
        Automation("labelled", "task-labelled", label: "bug");
        Automation("pool", "pool-run-finished");
        Automation("failed", "task-run-failed");
        var task = _tasks.Add("Flaky");
        _tasks.ChangeLabels(task.Number, ["bug"], null);
        var now = DateTimeOffset.UtcNow;
        new PoolRunHistoryStore(_workspace).Add(new PoolRunHistoryRecord("run-1", "shop", now, now, PoolRunEnd.Done, null, null, 2, 0, 1, 0, 3, null, "r"));
        var steps = new AgentRunStore(_workspace, "shop");
        var step = steps.Start(task.Id, AgentRunRoles.Builder, null, 1, null, now);
        steps.Finish(step, now, false, TokenUsage.Zero, null, null, "Build failed\nmore");

        Assert.Equal(3, await TickAsync());
        Assert.Equal(0, await TickAsync());

        Assert.Contains(_agent.Prompts, p => p.Contains("Label: bug"));
        Assert.Contains(_agent.Prompts, p => p.Contains("Result: Done, 2 done, 1 parked"));
        Assert.Contains(_agent.Prompts, p => p.Contains("Result: Build failed") && p.Contains("Flaky"));
    }

    [Fact]
    public async Task Pool_events_and_parking_are_recorded_for_a_task_without_an_external_id()
    {
        var task = _tasks.Add("Pooled");
        var publisher = new TaskEventPublisher(Log);
        await publisher.PublishAsync(new TaskSyncEvent(task.Id, SyncEvents.PullRequest, "pull-request", "autopilot/1", Link), CancellationToken.None);
        await publisher.PublishAsync(new TaskSyncEvent(task.Id, SyncEvents.PullRequest, "pull-request", "autopilot/1", Link), CancellationToken.None);
        new PoolStateStore(_workspace, "shop").Park(task.Id, null, "needs a decision", DateTimeOffset.UtcNow);

        var events = Log.OfTask(task.Number);
        Assert.Equal(1, events.Count(e => e.Event == TaskEventNames.PullRequest));
        Assert.Equal(Link, events.Single(e => e.Event == TaskEventNames.PullRequest).PullRequest);
        Assert.Equal("needs a decision", events.Single(e => e.Event == TaskEventNames.Parked).Reason);
    }

    [Fact]
    public void The_payload_is_camel_case_json_without_empty_fields()
    {
        var task = _tasks.Add("Json");
        var json = JsonSerializer.Serialize(Log.OfTask(task.Number).Single(), TaskEventLog.Json);

        using var doc = JsonDocument.Parse(json);
        Assert.Equal("imported", doc.RootElement.GetProperty("event").GetString());
        Assert.Equal(task.Number, doc.RootElement.GetProperty("taskNumber").GetInt32());
        Assert.False(doc.RootElement.TryGetProperty("commit", out _));
    }
}
