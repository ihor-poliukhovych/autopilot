using Autopilot.Core.Config;
using Autopilot.Core.Notifications;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.TestSupport;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Notifications;

/// <summary>A failing webhook handler never blocks or fails the pool (#602, slice 2).</summary>
public sealed class PoolWebhookNonBlockingTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
    private readonly Ws _workspace;
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 11, 30, 13, 0, 0, TimeSpan.Zero));

    public PoolWebhookNonBlockingTests() => _workspace = new Ws(Path.Combine(_temp, "ws"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError));
        }
    }

    private sealed class ThrowingNotifier : ITaskNotifier
    {
        public Task<WebhookDelivery> NotifyAsync(string taskId, string state, string? link, CancellationToken ct) =>
            throw new InvalidOperationException("boom");
    }

    private async Task<PoolRunResult> RunAsync(ITaskNotifier notifier)
    {
        var pool = new PoolService(_workspace, "demo");
        pool.Add("1");
        pool.Add("2");
        var runner = new PoolRunner(pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false, () => 1, _clock), "demo",
            (id, _) => Task.FromResult(new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/" + id)),
            new PoolRunOptions
            {
                Config = () => new PoolConfig(),
                State = new PoolStateStore(_workspace, "demo"),
                Events = new PoolRunEventStore(_workspace),
                Tasks = new FakeTasks(),
                TaskLock = new TaskRunLock(_workspace, _ => false, () => 1, _clock),
                Clock = _clock,
                IsProcessAlive = _ => false,
                CurrentPid = () => 1,
                PollInterval = TimeSpan.FromMilliseconds(20),
                HeartbeatInterval = TimeSpan.FromMilliseconds(20),
                Notifier = notifier,
            });
        return await runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);
    }

    [Fact]
    public async Task A_failing_webhook_handler_is_retried_and_the_pool_still_finishes_every_task()
    {
        var handler = new FailingHandler();
        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
        var notifier = new WebhookNotifier(new HttpClient(handler), () => new WebhookConfig { Url = "https://hooks.example/x" },
            (id, _) => Task.FromResult<string?>("T"), _clock, (id, state, d) => failures.Add(id), (_, _) => Task.CompletedTask);

        var result = await RunAsync(notifier);

        Assert.Equal(2, result.Done.Count);
        Assert.Empty(result.Rejected);
        Assert.Null(result.StoppedBecause);
        Assert.Equal(2 * WebhookNotifier.MaxAttempts, handler.Calls);
        Assert.Equal(["1", "2"], failures.Order().ToArray());
    }

    private sealed class RecordingNotifier : ITaskNotifier
    {
        public System.Collections.Concurrent.ConcurrentBag<(string Id, string State)> Sent { get; } = [];

        public Task<WebhookDelivery> NotifyAsync(string taskId, string state, string? link, CancellationToken ct)
        {
            Sent.Add((taskId, state));
            return Task.FromResult(new WebhookDelivery(true, true, 200, null, 1));
        }
    }

    [Fact]
    public async Task The_real_pool_sends_exactly_one_notification_per_final_state_with_the_right_event()
    {
        var pool = new PoolService(_workspace, "demo");
        foreach (var id in new[] { "1", "2", "3" })
        {
            pool.Add(id);
        }

        var noted = new Autopilot.Core.Gate.GateDecision(Autopilot.Core.Gate.GateOutcome.Passed, [])
        {
            Warnings = [new Autopilot.Core.Gate.GateFinding("w", "test count unknown")],
        };
        var notifier = new RecordingNotifier();
        var runner = new PoolRunner(pool, new RunStore(_workspace, "demo"), new ProjectRunLock(_workspace, _ => false, () => 1, _clock), "demo",
            (id, _) => Task.FromResult(id switch
            {
                "1" => new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/1"),
                "2" => new ImplementResult(id, ImplementOutcome.Published, "ok", "autopilot/2", null, noted),
                _ => new ImplementResult(id, ImplementOutcome.Rejected, "no", "autopilot/3"),
            }),
            new PoolRunOptions
            {
                Config = () => new PoolConfig(),
                State = new PoolStateStore(_workspace, "demo"),
                Events = new PoolRunEventStore(_workspace),
                Tasks = new FakeTasks(),
                TaskLock = new TaskRunLock(_workspace, _ => false, () => 1, _clock),
                Clock = _clock,
                IsProcessAlive = _ => false,
                CurrentPid = () => 1,
                PollInterval = TimeSpan.FromMilliseconds(20),
                HeartbeatInterval = TimeSpan.FromMilliseconds(20),
                Notifier = notifier,
            });

        await runner.RunAsync(null, Path.Combine(_temp, "report"), CancellationToken.None);

        Assert.Equal([("1", "done"), ("2", "done-needs-check"), ("3", "failed")], notifier.Sent.OrderBy(s => s.Id).ToArray());
    }

    [Fact]
    public async Task A_notifier_that_throws_does_not_fail_the_pool()
    {
        var result = await RunAsync(new ThrowingNotifier());

        Assert.Equal(2, result.Done.Count);
        Assert.Null(result.StoppedBecause);
    }
}
