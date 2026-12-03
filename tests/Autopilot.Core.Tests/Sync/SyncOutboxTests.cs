using Autopilot.Core.Config;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;
using Autopilot.TestSupport;
using Microsoft.Extensions.Time.Testing;

namespace Autopilot.Core.Tests.Sync;

/// <summary>The persistent outbox of the sync command (#588, slice 2): kept across a restart, never delivered twice.</summary>
[Collection(ProcessStateCollection.Name)]
public sealed class SyncOutboxTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", "outbox-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero));

    public SyncOutboxTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private string Out => Path.Combine(_temp, "out.txt");

    private string OutboxFolder => Path.Combine(_temp, "sync-outbox");

    /// <summary>A fake command that appends its standard input to <see cref="Out"/>.</summary>
    private string AppendStdin => OperatingSystem.IsWindows() ? $"findstr \"^\" >> \"{Out}\"" : $"cat >> \"{Out}\"";

    private int Deliveries => File.Exists(Out) ? File.ReadAllLines(Out).Count(l => l.Contains("idempotencyKey", StringComparison.Ordinal)) : 0;

    private static LocalTask Task(int number) => new(
        number, "Fix the login", "body", false, [], "jira:ABC-12", null, "person",
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);

    /// <summary>A new service over the same outbox folder: a pool that was started again.</summary>
    private OutboundSyncService Start(string command) =>
        new("shop", _temp, () => new SyncOnChangeConfig { Command = command, Events = [SyncEvents.Started, SyncEvents.Done] }, () => [],
            number => number == 7 ? Task(7) : null, _clock, TimeSpan.FromSeconds(20), new SyncOutbox(OutboxFolder),
            backoff: []); // These tests are about the outbox: one try per flush. Retries are in SyncRetryTests.

    [Fact]
    public async Task A_delivered_event_is_marked_delivered_in_the_outbox()
    {
        var service = Start(AppendStdin);

        await service.PublishAsync(new TaskSyncEvent("7", SyncEvents.Started, "started"), CancellationToken.None);

        Assert.Equal(1, Deliveries);
        var item = Assert.Single(new SyncOutbox(OutboxFolder).All());
        Assert.True(item.Delivered);
        Assert.Equal(0, item.LastExitCode);
        Assert.Equal(_clock.GetUtcNow(), item.DeliveredAt);
        Assert.Empty(new SyncOutbox(OutboxFolder).Pending());
    }

    [Fact]
    public async Task A_failed_event_stays_pending_and_is_delivered_after_a_simulated_restart()
    {
        var failing = Start("exit 3");
        await failing.PublishAsync(new TaskSyncEvent("7", SyncEvents.Started, "started"), CancellationToken.None);

        var pending = Assert.Single(new SyncOutbox(OutboxFolder).Pending());
        Assert.Equal(3, pending.LastExitCode);
        Assert.Equal(1, pending.Attempts);
        Assert.Equal(0, Deliveries);

        var restarted = Start(AppendStdin);
        await restarted.FlushPendingAsync(CancellationToken.None);

        Assert.Equal(1, Deliveries);
        Assert.Empty(new SyncOutbox(OutboxFolder).Pending());
        Assert.True(Assert.Single(new SyncOutbox(OutboxFolder).All()).Delivered);
    }

    [Fact]
    public async Task A_duplicate_event_is_not_delivered_twice()
    {
        var service = Start(AppendStdin);
        var started = new TaskSyncEvent("7", SyncEvents.Started, "started", "autopilot/7");

        await service.PublishAsync(started, CancellationToken.None);
        await service.PublishAsync(started, CancellationToken.None);

        Assert.Equal(1, Deliveries);
        Assert.Single(new SyncOutbox(OutboxFolder).All());
    }

    [Fact]
    public async Task A_delivered_key_is_not_sent_again_after_a_restart()
    {
        var started = new TaskSyncEvent("7", SyncEvents.Started, "started");
        await Start(AppendStdin).PublishAsync(started, CancellationToken.None);

        var restarted = Start(AppendStdin);
        await restarted.PublishAsync(started, CancellationToken.None);
        await restarted.FlushPendingAsync(CancellationToken.None);

        Assert.Equal(1, Deliveries);
    }

    [Fact]
    public async Task Different_events_of_one_task_are_each_delivered_once_with_their_own_key()
    {
        var service = Start(AppendStdin);

        await service.PublishAsync(new TaskSyncEvent("7", SyncEvents.Started, "started"), CancellationToken.None);
        await service.PublishAsync(new TaskSyncEvent("7", SyncEvents.Done, "done"), CancellationToken.None);

        Assert.Equal(2, Deliveries);
        Assert.Equal(2, new SyncOutbox(OutboxFolder).All().Select(i => i.IdempotencyKey).Distinct().Count());
    }

    [Fact]
    public async Task An_event_that_is_not_due_is_not_stored()
    {
        var service = Start(AppendStdin);

        await service.PublishAsync(new TaskSyncEvent("7", SyncEvents.Failed, "failed"), CancellationToken.None);
        await service.PublishAsync(new TaskSyncEvent("8", SyncEvents.Started, "started"), CancellationToken.None);

        Assert.Empty(new SyncOutbox(OutboxFolder).All());
        Assert.Equal(0, Deliveries);
    }

    [Fact]
    public async Task Pending_items_wait_while_the_command_is_not_set_and_go_out_when_it_is_back()
    {
        await Start("exit 1").PublishAsync(new TaskSyncEvent("7", SyncEvents.Started, "started"), CancellationToken.None);

        var off = new OutboundSyncService("shop", _temp, () => new SyncOnChangeConfig(), () => [], _ => Task(7), _clock, null, new SyncOutbox(OutboxFolder));
        await off.FlushPendingAsync(CancellationToken.None);
        Assert.Single(new SyncOutbox(OutboxFolder).Pending());

        await Start(AppendStdin).FlushPendingAsync(CancellationToken.None);
        Assert.Equal(1, Deliveries);
    }
}
