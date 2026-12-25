using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;
using Autopilot.TestSupport;
using Microsoft.Extensions.Time.Testing;

namespace Autopilot.Core.Tests.Sync;

/// <summary>The sync.onChange command (#588, slice 1): it runs once per due event, with the payload on stdin and a clean environment.</summary>
[Collection(ProcessStateCollection.Name)]
public sealed class OutboundSyncServiceTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-tests", "sync-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly FakeTimeProvider _clock = TestClock.At(new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero));

    public OutboundSyncServiceTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        if (Directory.Exists(_temp))
        {
            Directory.Delete(_temp, recursive: true);
        }
    }

    private string Out => Path.Combine(_temp, "out.txt");

    /// <summary>A fake command that copies its standard input to <see cref="Out"/>.</summary>
    private string CopyStdin => OperatingSystem.IsWindows() ? $"findstr \"^\" > \"{Out}\"" : $"cat > \"{Out}\"";

    private static LocalTask Task(int number, string? externalId) => new(
        number, "Fix the login", "body", false, [], externalId, null, "person",
        DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null);

    private OutboundSyncService Service(string command, string[] events, LocalTask? task, string[]? pass = null, TimeSpan? timeout = null) =>
        new("shop", _temp, () => new SyncOnChangeConfig { Command = command, Events = events }, () => pass ?? [],
            number => task is not null && task.Number == number ? task : null, _clock, timeout ?? TimeSpan.FromSeconds(20));

    [Fact]
    public async Task The_payload_reaches_the_command_on_stdin_with_every_field_and_an_idempotency_key()
    {
        var service = Service(CopyStdin, [SyncEvents.Started, SyncEvents.Failed], Task(7, "jira:ABC-12"));

        var attempt = await service.DeliverAsync(
            new TaskSyncEvent("7", SyncEvents.Started, "started", "autopilot/7", "https://example.test/pr/1", "why"), CancellationToken.None);

        Assert.True(attempt.Sent);
        Assert.True(attempt.Succeeded, attempt.Error);
        Assert.Equal(0, attempt.ExitCode);
        using var json = JsonDocument.Parse(File.ReadAllText(Out).Trim());
        var root = json.RootElement;
        Assert.Equal(7, root.GetProperty("taskNumber").GetInt32());
        Assert.Equal("jira:ABC-12", root.GetProperty("externalId").GetString());
        Assert.Equal("started", root.GetProperty("event").GetString());
        Assert.Equal("started", root.GetProperty("state").GetString());
        Assert.Equal("Fix the login", root.GetProperty("title").GetString());
        Assert.Equal("autopilot/7", root.GetProperty("branch").GetString());
        Assert.Equal("https://example.test/pr/1", root.GetProperty("pullRequest").GetString());
        Assert.Equal("why", root.GetProperty("reason").GetString());
        Assert.Equal(attempt.IdempotencyKey, root.GetProperty("idempotencyKey").GetString());
        Assert.False(string.IsNullOrEmpty(attempt.IdempotencyKey));
    }

    [Fact]
    public async Task The_payload_carries_the_attempt_the_gate_verdict_and_the_cost_so_far()
    {
        var task = Task(7, "jira:ABC-12");
        var progress = new TaskProgress(2, new TaskGateProgress("rejected", "Tests failed."), new TaskCostProgress(1.25m, "USD", TaskProgress.CostMark));
        var service = new OutboundSyncService("shop", _temp, () => new SyncOnChangeConfig { Command = CopyStdin, Events = [SyncEvents.Failed] }, () => [],
            _ => task, _clock, TimeSpan.FromSeconds(20), progress: _ => progress);

        var attempt = await service.DeliverAsync(new TaskSyncEvent("7", SyncEvents.Failed, "failed"), CancellationToken.None);

        Assert.True(attempt.Succeeded, attempt.Error);
        using var json = JsonDocument.Parse(File.ReadAllText(Out).Trim());
        var root = json.RootElement;
        Assert.Equal(2, root.GetProperty("attempt").GetInt32());
        Assert.Equal("rejected", root.GetProperty("gate").GetProperty("verdict").GetString());
        Assert.Equal("Tests failed.", root.GetProperty("gate").GetProperty("summary").GetString());
        Assert.Equal(1.25m, root.GetProperty("cost").GetProperty("amount").GetDecimal());
        Assert.Equal("USD", root.GetProperty("cost").GetProperty("currency").GetString());
    }

    [Fact]
    public void The_gate_verdict_is_read_from_the_run_folders_gate_json()
    {
        File.WriteAllText(Path.Combine(_temp, "gate.json"),
            """{"outcome":"rejected","findings":[{"ruleId":"tests.fail","message":"Two tests failed."}]}""");

        var gate = TaskProgress.ReadGate(_temp);

        Assert.Equal("rejected", gate?.Verdict);
        Assert.Equal("Two tests failed.", gate?.Summary);
        Assert.Null(TaskProgress.ReadGate(Path.Combine(_temp, "missing")));
    }

    [Fact]
    public void The_idempotency_key_differs_by_event_and_is_stable_for_the_same_one()
    {
        Assert.Equal(
            OutboundSyncService.IdempotencyKey("shop", 7, "jira:A-1", "started"),
            OutboundSyncService.IdempotencyKey("shop", 7, "jira:A-1", "started"));
        Assert.NotEqual(
            OutboundSyncService.IdempotencyKey("shop", 7, "jira:A-1", "started"),
            OutboundSyncService.IdempotencyKey("shop", 7, "jira:A-1", "done"));
    }

    [Fact]
    public async Task A_task_without_an_external_id_runs_no_command()
    {
        var service = Service(CopyStdin, [SyncEvents.Started], Task(7, null));

        var attempt = await service.DeliverAsync(new TaskSyncEvent("7", SyncEvents.Started, "started"), CancellationToken.None);

        Assert.False(attempt.Sent);
        Assert.False(File.Exists(Out));
    }

    [Fact]
    public async Task An_event_that_is_not_in_the_list_runs_no_command()
    {
        var service = Service(CopyStdin, [SyncEvents.Done], Task(7, "jira:ABC-12"));

        var attempt = await service.DeliverAsync(new TaskSyncEvent("7", SyncEvents.Started, "started"), CancellationToken.None);

        Assert.False(attempt.Sent);
        Assert.False(File.Exists(Out));
    }

    [Fact]
    public async Task A_gate_summary_that_looks_like_it_holds_a_secret_is_left_out_of_the_payload()
    {
        var progress = new TaskProgress(1, new TaskGateProgress("rejected", "Failed with ghp_0123456789abcdefghijklmnopqrstuvwxyz"), null);
        var service = new OutboundSyncService("shop", _temp, () => new SyncOnChangeConfig { Command = CopyStdin, Events = [SyncEvents.Failed] }, () => [],
            _ => Task(7, "jira:ABC-12"), _clock, TimeSpan.FromSeconds(20), progress: _ => progress);

        var attempt = await service.DeliverAsync(new TaskSyncEvent("7", SyncEvents.Failed, "failed"), CancellationToken.None);

        Assert.True(attempt.Succeeded, attempt.Error);
        var sent = File.ReadAllText(Out);
        Assert.Contains("rejected", sent, StringComparison.Ordinal);
        Assert.DoesNotContain("ghp_", sent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_command_nothing_runs()
    {
        var service = new OutboundSyncService("shop", _temp, () => new SyncOnChangeConfig(), () => [], _ => Task(7, "jira:ABC-12"), _clock);

        var attempt = await service.DeliverAsync(new TaskSyncEvent("7", SyncEvents.Started, "started"), CancellationToken.None);

        Assert.False(attempt.Sent);
    }

    [Fact]
    public async Task A_variable_that_is_not_passed_stays_hidden_and_a_passed_one_is_visible()
    {
        Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY_SYNC_TEST", "key-secret");
        Environment.SetEnvironmentVariable("OTHER_SECRET_SYNC_TEST", "other-secret");
        Environment.SetEnvironmentVariable("PASSED_SYNC_TEST", "passed-value");
        try
        {
            var dump = OperatingSystem.IsWindows() ? $"set > \"{Out}\"" : $"env > \"{Out}\"";
            var service = Service(dump, [SyncEvents.Started], Task(7, "jira:ABC-12"), pass: ["PASSED_SYNC_TEST"]);

            var attempt = await service.DeliverAsync(new TaskSyncEvent("7", SyncEvents.Started, "started"), CancellationToken.None);

            Assert.True(attempt.Succeeded, attempt.Error);
            var text = File.ReadAllText(Out);
            Assert.Contains("PASSED_SYNC_TEST=passed-value", text);
            Assert.DoesNotContain("key-secret", text);
            Assert.DoesNotContain("other-secret", text);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY_SYNC_TEST", null);
            Environment.SetEnvironmentVariable("OTHER_SECRET_SYNC_TEST", null);
            Environment.SetEnvironmentVariable("PASSED_SYNC_TEST", null);
        }
    }

    [Fact]
    public async Task A_hanging_command_is_killed_and_recorded_as_a_failed_attempt()
    {
        var hang = OperatingSystem.IsWindows() ? "ping -n 30 127.0.0.1 > nul" : "sleep 30";
        var service = Service(hang, [SyncEvents.Started], Task(7, "jira:ABC-12"), timeout: TimeSpan.FromSeconds(1));

        var attempt = await service.DeliverAsync(new TaskSyncEvent("7", SyncEvents.Started, "started"), CancellationToken.None);

        Assert.True(attempt.Sent);
        Assert.False(attempt.Succeeded);
        Assert.True(attempt.TimedOut);
        Assert.Contains("timed out", attempt.Error);
    }

    [Fact]
    public async Task A_command_that_exits_with_an_error_is_a_failed_attempt_with_its_exit_code()
    {
        var service = Service("exit 3", [SyncEvents.Started], Task(7, "jira:ABC-12"));

        var attempt = await service.DeliverAsync(new TaskSyncEvent("7", SyncEvents.Started, "started"), CancellationToken.None);

        Assert.True(attempt.Sent);
        Assert.False(attempt.Succeeded);
        Assert.Equal(3, attempt.ExitCode);
    }
}
