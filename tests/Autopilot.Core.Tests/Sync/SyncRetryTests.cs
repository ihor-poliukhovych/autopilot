using Autopilot.Core.Config;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;
using Autopilot.TestSupport;
using Microsoft.Extensions.Time.Testing;

namespace Autopilot.Core.Tests.Sync;

/// <summary>Retries with backoff, the project warning and the single Inbox entry (#588, slice 3). No real sleeps: the delay is a fake.</summary>
[Collection(ProcessStateCollection.Name)]
public sealed class SyncRetryTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", "retry-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero));
    private readonly List<TimeSpan> _waits = [];

    public SyncRetryTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private string Out => Path.Combine(_temp, "out.txt");

    private string OutboxFolder => Path.Combine(_temp, "sync-outbox");

    private string AppendStdin => OperatingSystem.IsWindows() ? $"findstr \"^\" >> \"{Out}\"" : $"cat >> \"{Out}\"";

    private static LocalTask Task(int number) => new(
        number, "Fix the login", "body", false, [], "jira:ABC-" + number, null, "person",
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);

    /// <summary>The command is read on every flush, so a test can "repair" it between tries through <paramref name="command"/>.</summary>
    private OutboundSyncService Start(Func<string> command, Func<TimeSpan, CancellationToken, System.Threading.Tasks.Task>? delay = null) =>
        new("shop", _temp, () => new SyncOnChangeConfig { Command = command(), Events = [SyncEvents.Started, SyncEvents.Done] }, () => [],
            number => Task(number), _clock, TimeSpan.FromSeconds(20), new SyncOutbox(OutboxFolder),
            delay ?? ((span, _) => { _waits.Add(span); return System.Threading.Tasks.Task.CompletedTask; }),
            warnings: new SyncWarningStore(OutboxFolder));

    [Fact]
    public async Task A_failing_command_is_tried_again_on_the_backoff_schedule_without_sleeping()
    {
        var service = Start(() => "exit 3");

        await service.PublishAsync(new TaskSyncEvent("7", SyncEvents.Started, "started"), CancellationToken.None);

        Assert.Equal(OutboundSyncService.DefaultBackoff, _waits);
        Assert.Equal(TimeSpan.FromSeconds(5), _waits[0]);
        Assert.True(_waits[1] > _waits[0] && _waits[2] > _waits[1] && _waits[3] > _waits[2], "the waits grow");
        var item = Assert.Single(new SyncOutbox(OutboxFolder).Pending());
        Assert.Equal(DefaultTries, item.Attempts);
        Assert.Equal(3, item.LastExitCode);
    }

    private static int DefaultTries => OutboundSyncService.DefaultBackoff.Count + 1;

    [Fact]
    public async Task A_retry_that_succeeds_delivers_once_and_stops_retrying()
    {
        var healthy = false;
        var service = Start(() => healthy ? AppendStdin : "exit 1",
            (span, _) =>
            {
                _waits.Add(span);
                healthy = _waits.Count == 2; // Repaired during the second wait: the third try works.
                return System.Threading.Tasks.Task.CompletedTask;
            });

        await service.PublishAsync(new TaskSyncEvent("7", SyncEvents.Started, "started"), CancellationToken.None);

        Assert.Equal(2, _waits.Count);
        Assert.Equal(1, File.ReadAllLines(Out).Count(l => l.Contains("idempotencyKey", StringComparison.Ordinal)));
        Assert.Empty(new SyncOutbox(OutboxFolder).Pending());
        Assert.Equal(3, Assert.Single(new SyncOutbox(OutboxFolder).All()).Attempts);
    }

    [Fact]
    public async Task A_failure_sets_one_warning_for_the_project_and_a_success_clears_it()
    {
        var healthy = false;
        var service = Start(() => healthy ? AppendStdin : "exit 3");

        await service.PublishAsync(new TaskSyncEvent("7", SyncEvents.Started, "started"), CancellationToken.None);
        await service.PublishAsync(new TaskSyncEvent("8", SyncEvents.Started, "started"), CancellationToken.None);
        await service.PublishAsync(new TaskSyncEvent("9", SyncEvents.Done, "done"), CancellationToken.None);

        var warning = new SyncWarningStore(OutboxFolder).Current();
        Assert.NotNull(warning);
        Assert.Contains("code 3", warning.Message);
        Assert.Equal(_clock.GetUtcNow(), warning.Since);
        Assert.Single(Directory.EnumerateFiles(OutboxFolder, SyncWarningStore.FileName));

        healthy = true;
        await service.FlushPendingAsync(CancellationToken.None);

        Assert.Null(new SyncWarningStore(OutboxFolder).Current());
        Assert.Empty(new SyncOutbox(OutboxFolder).Pending());
    }

    [Fact]
    public async Task A_failing_command_does_not_throw_and_does_not_hold_up_a_caller_that_runs_it_beside_the_pool()
    {
        var gate = new TaskCompletionSource();
        var service = Start(() => "exit 3", async (_, ct) => await gate.Task.WaitAsync(ct));

        // The pool starts the delivery with Task.Run and goes on; the retry wait is in that task only.
        var delivery = System.Threading.Tasks.Task.Run(() => service.PublishAsync(new TaskSyncEvent("7", SyncEvents.Started, "started"), CancellationToken.None));
        var poolWork = System.Threading.Tasks.Task.FromResult(42);

        Assert.Equal(42, await poolWork);
        Assert.False(delivery.IsCompleted);
        gate.SetResult();
        await delivery;
        Assert.Single(new SyncOutbox(OutboxFolder).Pending());
    }

    [Fact]
    public async Task A_timed_out_command_is_retried_too()
    {
        var hang = OperatingSystem.IsWindows() ? "ping -n 30 127.0.0.1 > nul" : "sleep 30";
        var service = new OutboundSyncService("shop", _temp, () => new SyncOnChangeConfig { Command = hang, Events = [SyncEvents.Started] }, () => [],
            number => Task(number), _clock, TimeSpan.FromMilliseconds(500), new SyncOutbox(OutboxFolder),
            (span, _) => { _waits.Add(span); return System.Threading.Tasks.Task.CompletedTask; },
            [TimeSpan.FromSeconds(1)], new SyncWarningStore(OutboxFolder));

        await service.PublishAsync(new TaskSyncEvent("7", SyncEvents.Started, "started"), CancellationToken.None);

        Assert.Single(_waits);
        Assert.Equal(2, Assert.Single(new SyncOutbox(OutboxFolder).Pending()).Attempts);
        Assert.Contains("timed out", new SyncWarningStore(OutboxFolder).Current()!.Message);
    }
}
