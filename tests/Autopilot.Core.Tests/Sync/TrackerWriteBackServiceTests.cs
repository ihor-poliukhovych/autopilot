using Autopilot.Core.Config;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;
using Autopilot.TestSupport;
using Microsoft.Extensions.Time.Testing;

namespace Autopilot.Core.Tests.Sync;

/// <summary>Tracker write-back (ADR 0073) against a fake connector: off, preview, on, repeats, retries and refusals. No real sleeps.</summary>
public sealed class TrackerWriteBackServiceTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", "write-back-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.Zero));
    private readonly List<TimeSpan> _waits = [];
    private readonly List<(int Number, string Summary, string? Detail)> _history = [];
    private readonly FakeConnector _tracker = new();

    public void Dispose()
    {
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class FakeConnector : ITrackerWriteBackConnector
    {
        public List<TrackerWriteBackAction> Calls { get; } = [];

        /// <summary>Each call takes the next answer; null means success. After the list, every call succeeds.</summary>
        public Queue<string?> Failures { get; } = new();

        public string Name => "fake-tracker";

        public Task<IReadOnlyList<string>> ApplyAsync(TrackerWriteBackAction action, CancellationToken ct)
        {
            Calls.Add(action);
            if (Failures.TryDequeue(out var failure) && failure is not null)
            {
                throw new InvalidOperationException(failure);
            }

            return System.Threading.Tasks.Task.FromResult<IReadOnlyList<string>>(["event comment"]);
        }
    }

    private static readonly IReadOnlyDictionary<string, WriteBackRule> Rules = new Dictionary<string, WriteBackRule>
    {
        [SyncEvents.Started] = new() { Comment = "Autopilot started task #{taskNumber} ({title}).", Tag = "autopilot:running", State = "Active" },
        [SyncEvents.PullRequest] = new() { Comment = "Pull request: {pullRequest}\nBranch: {branch}" },
        [SyncEvents.NeedsHuman] = new() { Comment = "A person has to answer: {reason}" },
    };

    private static LocalTask Task(int number) => new(
        number, "Fix the login", "body", false, [], number == 99 ? null : "4" + number, null, "person",
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);

    private SyncOutbox Outbox => new(Path.Combine(_temp, "write-back-outbox"));

    private TrackerWriteBackService Start(Func<string> mode, bool withTracker = true) =>
        new("shop", () => new SyncWriteBackConfig { Mode = mode(), Events = Rules }, Task, () => withTracker ? _tracker : null, Outbox, _clock,
            (span, _) => { _waits.Add(span); return System.Threading.Tasks.Task.CompletedTask; },
            audit: (number, summary, detail) => _history.Add((number, summary, detail)));

    private static TaskSyncEvent Started(string task = "7") => new(task, SyncEvents.Started, "started");

    [Fact]
    public async Task A_tracker_project_matches_the_pool_id_to_the_external_id_never_to_the_local_number_and_logs_a_miss()
    {
        var copy = Task(12) with { ExternalId = "5000" };
        var impostor = Task(5000) with { ExternalId = "7777" };
        var lines = new List<string>();
        var service = new TrackerWriteBackService("shop",
            () => new SyncWriteBackConfig { Mode = WriteBackModes.On, States = new WriteBackStates { Started = "Active" } },
            n => n == 5000 ? impostor : copy, () => _tracker, Outbox, _clock,
            (span, _) => System.Threading.Tasks.Task.CompletedTask,
            findTrackerTask: id => id == "5000" ? copy : id == "7777" ? impostor : null,
            log: lines.Add);

        await service.PublishAsync(Started("5000"), CancellationToken.None);
        var call = Assert.Single(_tracker.Calls);
        Assert.Equal("5000", call.ExternalId);
        Assert.Equal("Active", call.State);
        Assert.Empty(lines);

        await service.PublishAsync(Started("6000"), CancellationToken.None);
        await service.PublishAsync(new TaskSyncEvent("6000", SyncEvents.Merged, "merged"), CancellationToken.None);
        Assert.Single(_tracker.Calls);
        var line = Assert.Single(lines);
        Assert.Contains("started", line);
        Assert.Contains("6000", line);
    }

    [Fact]
    public async Task Off_by_default_writes_and_stores_nothing()
    {
        var service = new TrackerWriteBackService("shop", () => new SyncWriteBackConfig { Events = Rules }, Task, () => _tracker, Outbox);

        await service.PublishAsync(Started(), CancellationToken.None);

        Assert.Equal(WriteBackModes.Off, new SyncWriteBackConfig().Mode);
        Assert.Empty(_tracker.Calls);
        Assert.Empty(Outbox.All());
    }

    private TrackerWriteBackService StartWithStates(string mode, WriteBackStates states) =>
        new("shop", () => new SyncWriteBackConfig { Mode = mode, States = states }, Task, () => _tracker, Outbox, _clock,
            (span, _) => { _waits.Add(span); return System.Threading.Tasks.Task.CompletedTask; },
            audit: (number, summary, detail) => _history.Add((number, summary, detail)));

    [Fact]
    public void States_fill_the_state_of_started_and_of_the_done_event_and_default_to_released()
    {
        var states = new WriteBackStates { Started = "Active", Done = "Resolved" };
        var config = new SyncWriteBackConfig { Mode = WriteBackModes.On, States = states };

        Assert.Equal("Active", config.RuleFor(SyncEvents.Started)?.State);
        Assert.Equal("Resolved", config.RuleFor(SyncEvents.Released)?.State);
        Assert.Null(config.RuleFor(SyncEvents.PullRequest));
        Assert.Equal("Resolved", (config with { States = states with { DoneOn = "merged" } }).RuleFor(SyncEvents.Merged)?.State);
        Assert.Null((config with { States = states with { DoneOn = "merged" } }).RuleFor(SyncEvents.Released));
        Assert.Equal("Active", (config with { States = new WriteBackStates { InProgress = "Active" } }).RuleFor(SyncEvents.Started)?.State);
        Assert.Null(new SyncWriteBackConfig { States = states }.RuleFor(SyncEvents.Started));
    }

    [Fact]
    public void A_state_set_by_hand_in_events_wins_over_states()
    {
        var config = new SyncWriteBackConfig
        {
            Mode = WriteBackModes.On,
            States = new WriteBackStates { Started = "Active" },
            Events = new Dictionary<string, WriteBackRule> { [SyncEvents.Started] = new() { Comment = "hi", State = "Doing" } },
        };

        Assert.Equal("Doing", config.RuleFor(SyncEvents.Started)?.State);
    }

    [Fact]
    public void Only_the_started_event_has_past_states()
    {
        var config = new SyncWriteBackConfig { States = new WriteBackStates { Started = "Active", Done = "Resolved" } };

        Assert.Equal(["Resolved"], config.PastStatesFor(SyncEvents.Started));
        Assert.Empty(config.PastStatesFor(SyncEvents.Released));
    }

    [Fact]
    public async Task States_write_the_started_state_once_and_pass_the_done_state_as_past()
    {
        var service = StartWithStates(WriteBackModes.On, new WriteBackStates { Started = "Active", Done = "Resolved" });

        await service.PublishAsync(Started(), CancellationToken.None);
        await service.PublishAsync(Started(), CancellationToken.None);

        var call = Assert.Single(_tracker.Calls);
        Assert.Equal("Active", call.State);
        Assert.Equal(["Resolved"], call.PastStates);
    }

    [Fact]
    public async Task States_in_preview_record_the_move_and_send_nothing()
    {
        await StartWithStates(WriteBackModes.Preview, new WriteBackStates { Started = "Active" }).PublishAsync(Started(), CancellationToken.None);

        Assert.Empty(_tracker.Calls);
        Assert.Equal("state \"Active\"", Assert.Single(WriteBackLog.Last(Outbox)).What);
    }

    [Fact]
    public async Task Preview_records_what_would_be_written_and_sends_nothing()
    {
        await Start(() => WriteBackModes.Preview).PublishAsync(Started(), CancellationToken.None);

        Assert.Empty(_tracker.Calls);
        var entry = Assert.Single(WriteBackLog.Last(Outbox));
        Assert.Equal(WriteBackLog.Previewed, entry.Result);
        Assert.Equal("47", entry.ExternalId);
        Assert.Equal("comment, tag \"autopilot:running\", state \"Active\"", entry.What);
        var (number, summary, detail) = Assert.Single(_history);
        Assert.Equal(7, number);
        Assert.Contains("would write to 47", summary, StringComparison.Ordinal);
        Assert.Contains("Nothing was sent", summary, StringComparison.Ordinal);
        Assert.Equal("Autopilot started task #7 (Fix the login).", detail);
    }

    [Fact]
    public async Task A_preview_is_not_sent_later_when_write_back_is_switched_on()
    {
        var mode = WriteBackModes.Preview;
        var service = Start(() => mode);
        await service.PublishAsync(Started(), CancellationToken.None);

        mode = WriteBackModes.On;
        await service.FlushPendingAsync(CancellationToken.None);
        await service.PublishAsync(Started(), CancellationToken.None);

        Assert.Empty(_tracker.Calls);
    }

    [Fact]
    public async Task On_writes_the_rendered_comment_tag_and_state_once_and_puts_it_on_the_history()
    {
        var service = Start(() => WriteBackModes.On);

        await service.PublishAsync(Started(), CancellationToken.None);
        await service.PublishAsync(Started(), CancellationToken.None);

        var call = Assert.Single(_tracker.Calls);
        Assert.Equal("47", call.ExternalId);
        Assert.Equal("Autopilot started task #7 (Fix the login).", call.Comment);
        Assert.Equal("autopilot:running", call.Tag);
        Assert.Equal("Active", call.State);
        Assert.Equal(64, call.Key.Length);
        Assert.Equal(WriteBackLog.Sent, Assert.Single(WriteBackLog.Last(Outbox)).Result);
        var (_, summary, _) = Assert.Single(_history);
        Assert.Contains("to 47 (fake-tracker): event comment", summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Placeholders_take_the_event_values_and_a_different_reason_is_a_new_comment()
    {
        var service = Start(() => WriteBackModes.On);

        await service.PublishAsync(new TaskSyncEvent("7", SyncEvents.PullRequest, "pull-request", "autopilot/7", "https://example.com/pr/9"), CancellationToken.None);
        await service.PublishAsync(new TaskSyncEvent("7", SyncEvents.NeedsHuman, "needs-human", Reason: "Which delimiter?"), CancellationToken.None);
        await service.PublishAsync(new TaskSyncEvent("7", SyncEvents.NeedsHuman, "needs-human", Reason: "Which encoding?"), CancellationToken.None);

        Assert.Equal(
            ["Pull request: https://example.com/pr/9\nBranch: autopilot/7", "A person has to answer: Which delimiter?", "A person has to answer: Which encoding?"],
            _tracker.Calls.Select(c => c.Comment));
        Assert.Equal(3, _tracker.Calls.Select(c => c.Key).Distinct().Count());
    }

    [Fact]
    public async Task An_event_without_a_rule_or_a_task_without_an_external_id_writes_nothing()
    {
        var service = Start(() => WriteBackModes.On);

        await service.PublishAsync(new TaskSyncEvent("7", SyncEvents.Done, "done"), CancellationToken.None);
        await service.PublishAsync(Started("99"), CancellationToken.None);

        Assert.Empty(_tracker.Calls);
        Assert.Empty(Outbox.All());
    }

    [Fact]
    public async Task A_failed_write_is_tried_again_on_the_backoff_schedule_and_written_once()
    {
        _tracker.Failures.Enqueue("The tracker answered HTTP 503.");
        _tracker.Failures.Enqueue("The tracker answered HTTP 503.");

        await Start(() => WriteBackModes.On).PublishAsync(Started(), CancellationToken.None);

        Assert.Equal(OutboundSyncService.DefaultBackoff.Take(2), _waits);
        Assert.Equal(3, _tracker.Calls.Count);
        Assert.Single(_tracker.Calls.Select(c => c.Key).Distinct());
        var entry = Assert.Single(WriteBackLog.Last(Outbox));
        Assert.Equal(WriteBackLog.Sent, entry.Result);
        Assert.Equal(3, entry.Attempts);
        Assert.Single(_history);
    }

    [Fact]
    public async Task A_write_that_keeps_failing_stays_pending_and_goes_out_after_a_restart()
    {
        foreach (var _ in Enumerable.Range(0, OutboundSyncService.DefaultBackoff.Count + 1))
        {
            _tracker.Failures.Enqueue("The tracker answered HTTP 503.");
        }

        await Start(() => WriteBackModes.On).PublishAsync(Started(), CancellationToken.None);

        var failing = Assert.Single(WriteBackLog.Last(Outbox));
        Assert.Equal(WriteBackLog.Failing, failing.Result);
        Assert.Contains("503", failing.Error, StringComparison.Ordinal);
        Assert.Contains("stays pending", Assert.Single(_history).Summary, StringComparison.Ordinal);

        // A new pool run: a new service over the same folder.
        await Start(() => WriteBackModes.On).FlushPendingAsync(CancellationToken.None);

        Assert.Equal(WriteBackLog.Sent, Assert.Single(WriteBackLog.Last(Outbox)).Result);
        Assert.Equal(_tracker.Calls[0].Key, _tracker.Calls[^1].Key);
    }

    [Fact]
    public async Task A_pending_write_is_held_while_write_back_is_off_or_in_preview()
    {
        _tracker.Failures.Enqueue("down");
        var mode = WriteBackModes.On;
        var service = new TrackerWriteBackService("shop", () => new SyncWriteBackConfig { Mode = mode, Events = Rules }, Task, () => _tracker, Outbox, _clock,
            (_, _) => { mode = WriteBackModes.Preview; return System.Threading.Tasks.Task.CompletedTask; });

        await service.PublishAsync(Started(), CancellationToken.None);

        Assert.Single(_tracker.Calls);
        Assert.Equal(WriteBackLog.Failing, Assert.Single(WriteBackLog.Last(Outbox)).Result);
    }

    [Fact]
    public async Task Without_a_tracker_module_the_write_stays_pending_with_the_reason()
    {
        await Start(() => WriteBackModes.On, withTracker: false).PublishAsync(Started(), CancellationToken.None);

        var entry = Assert.Single(WriteBackLog.Last(Outbox));
        Assert.Equal(WriteBackLog.Failing, entry.Result);
        Assert.Equal(TrackerWriteBackService.NoConnector, entry.Error);
    }

    [Fact]
    public async Task A_comment_with_a_secret_looking_string_is_refused_and_not_stored()
    {
        var service = Start(() => WriteBackModes.On);
        const string secret = "ghp_0123456789abcdefghijklmnopqrstuvwxyzAB";

        await service.PublishAsync(new TaskSyncEvent("7", SyncEvents.NeedsHuman, "needs-human", Reason: "Use the token " + secret), CancellationToken.None);

        Assert.Empty(_tracker.Calls);
        var entry = Assert.Single(WriteBackLog.Last(Outbox));
        Assert.Equal(WriteBackLog.Refused, entry.Result);
        Assert.DoesNotContain(secret, Assert.Single(Outbox.All()).Payload, StringComparison.Ordinal);
        Assert.Null(Assert.Single(_history).Detail);
    }

    [Fact]
    public async Task The_composite_gives_the_event_to_every_publisher_even_when_one_throws()
    {
        var service = Start(() => WriteBackModes.On);
        var composite = new CompositeSyncPublisher(new Throwing(), service);

        await composite.PublishAsync(Started(), CancellationToken.None);
        await composite.FlushPendingAsync(CancellationToken.None);

        Assert.Single(_tracker.Calls);
    }

    private sealed class Throwing : ITaskSyncPublisher
    {
        public Task PublishAsync(TaskSyncEvent syncEvent, CancellationToken ct) => throw new InvalidOperationException("broken");
    }

    [Fact]
    public void Write_back_settings_load_and_validate()
    {
        var config = ConfigLoader.Parse("""
            { "sync": { "writeBack": { "mode": "preview", "events": {
                "started": { "comment": "Started #{taskNumber}", "state": "Active" },
                "pull-request": { "comment": "{pullRequest}", "tag": "has-pr" } } } } }
            """);

        Assert.DoesNotContain(ConfigLoader.Validate(config), p => p.Contains("writeBack", StringComparison.Ordinal));
        Assert.True(config.Sync.WriteBack.Preview);
        Assert.Equal("Active", config.Sync.WriteBack.RuleFor("Started")!.State);
        Assert.Null(config.Sync.WriteBack.RuleFor(SyncEvents.Done));
        Assert.False(ConfigLoader.Parse("{}").Sync.WriteBack.Enabled);
    }

    [Fact]
    public void Wrong_write_back_settings_are_named_in_plain_words()
    {
        var config = ConfigLoader.Parse("""
            { "sync": { "writeBack": { "mode": "loud", "events": {
                "exploded": { "comment": "x" },
                "started": { },
                "failed": { "comment": "{reason} {password}", "tag": "a; b" } } } } }
            """);

        var problems = ConfigLoader.Validate(config).Where(p => p.Contains("sync.writeBack", StringComparison.Ordinal)).ToList();

        Assert.Contains(problems, p => p.Contains("mode is \"loud\"", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("has \"exploded\"", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("events.started writes nothing", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("uses {password}", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.Contains("events.failed.tag", StringComparison.Ordinal));
        Assert.Equal(5, problems.Count);
    }
}
