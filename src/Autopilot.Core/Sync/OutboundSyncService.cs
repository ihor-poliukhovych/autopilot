using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Process;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Sync;

/// <summary>Tells the other system that a task of the pool changed. Never throws and never blocks the caller's work.</summary>
public interface ITaskSyncPublisher
{
    Task PublishAsync(TaskSyncEvent syncEvent, CancellationToken ct);

    /// <summary>Delivers what an earlier run left pending (after a restart). Nothing to do for a publisher without an outbox.</summary>
    Task FlushPendingAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>What happened to a task. <see cref="Event"/> is one of <see cref="SyncEvents.All"/>.</summary>
public sealed record TaskSyncEvent(
    string TaskId,
    string Event,
    string State,
    string? Branch = null,
    string? PullRequest = null,
    string? Reason = null);

/// <summary>The JSON a sync command reads on its standard input.</summary>
public sealed record SyncPayload(
    int TaskNumber,
    string ExternalId,
    string Event,
    string State,
    string Title,
    string? Branch,
    string? PullRequest,
    string? Reason,
    string IdempotencyKey,
    DateTimeOffset Time,
    int? Attempt = null,
    TaskGateProgress? Gate = null,
    TaskCostProgress? Cost = null)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public string ToJson() => JsonSerializer.Serialize(this, Options);
}

/// <summary>What one run of the command did. <see cref="Sent"/> is false when nothing was due.</summary>
public sealed record SyncAttempt(bool Sent, bool Succeeded, int? ExitCode, bool TimedOut, string? Error, string? IdempotencyKey = null)
{
    public static SyncAttempt Skipped { get; } = new(false, true, null, false, null);
}

/// <summary>
/// Runs the <c>sync.onChange</c> command for a task event (<see cref="SyncConfig"/>). Only a task with an external id and an
/// event in the list runs it. The command gets the payload on standard input, a short timeout and an environment of the
/// <see cref="ChildEnvironment"/> allow-list plus the project's <c>passEnvironment</c>, nothing else.
/// With a <see cref="SyncOutbox"/> each event is written to disk first and marked delivered after the command succeeded;
/// an idempotency key is never sent again once it was delivered, also after a restart.
/// </summary>
public sealed class OutboundSyncService(
    string projectKey,
    string workingDirectory,
    Func<SyncOnChangeConfig> config,
    Func<IReadOnlyList<string>> passEnvironment,
    Func<int, LocalTask?> findTask,
    TimeProvider? clock = null,
    TimeSpan? timeout = null,
    SyncOutbox? outbox = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    IReadOnlyList<TimeSpan>? backoff = null,
    SyncWarningStore? warnings = null,
    Func<int, TaskProgress?>? progress = null) : ITaskSyncPublisher
{
    /// <summary>One run's limit.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The waits between the tries of one item: the first try, then a retry after each of these (5 tries in all).</summary>
    public static readonly IReadOnlyList<TimeSpan> DefaultBackoff =
        [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)];

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly IReadOnlyList<TimeSpan> _backoff = backoff ?? DefaultBackoff;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? ((span, token) => Task.Delay(span, clock ?? TimeProvider.System, token));
    private readonly SemaphoreSlim _flush = new(1, 1);

    /// <summary>Writes the event to the outbox (when there is one) and delivers what is pending.</summary>
    public async Task PublishAsync(TaskSyncEvent syncEvent, CancellationToken ct)
    {
        if (outbox is null)
        {
            await DeliverAsync(syncEvent, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            Enqueue(syncEvent);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An unwritable outbox must not stop the pool; the event is lost for this one.
            return;
        }

        await FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Stores the event in the outbox when it is due. False for an event that is not due or was seen before.</summary>
    public bool Enqueue(TaskSyncEvent syncEvent)
    {
        if (outbox is null || BuildPayload(syncEvent) is not { } payload)
        {
            return false;
        }

        return outbox.TryAdd(new OutboxItem(payload.IdempotencyKey, payload.ToJson(), payload.Time));
    }

    public async Task FlushPendingAsync(CancellationToken ct) => await FlushAsync(ct).ConfigureAwait(false);

    /// <summary>Delivers every pending item, oldest first, e.g. after a restart. A failed item stays pending. Never throws except for cancellation.</summary>
    public async Task<int> FlushAsync(CancellationToken ct)
    {
        if (outbox is null)
        {
            return 0;
        }

        await _flush.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var delivered = 0;
            foreach (var item in outbox.Pending())
            {
                var succeeded = false;
                for (var round = 0; ; round++)
                {
                    // Read again before every try: a command that was repaired in the config is used by the next retry.
                    SyncOnChangeConfig settings;
                    try
                    {
                        settings = config();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        return delivered;
                    }

                    if (string.IsNullOrWhiteSpace(settings.Command))
                    {
                        return delivered; // Sync was switched off: keep the items for when it is back on.
                    }

                    var attempt = await RunAsync(settings, item.Payload, item.IdempotencyKey, ct).ConfigureAwait(false);
                    if (attempt.Succeeded)
                    {
                        outbox.MarkDelivered(item.IdempotencyKey, _clock.GetUtcNow(), attempt.ExitCode);
                        warnings?.Clear();
                        delivered++;
                        succeeded = true;
                        break;
                    }

                    outbox.MarkFailed(item.IdempotencyKey, attempt.ExitCode, attempt.Error);
                    RaiseWarning(attempt);
                    if (round >= _backoff.Count)
                    {
                        break;
                    }

                    // The wait runs here, beside the pool (the pool never waits for it); the item stays in the outbox meanwhile.
                    await _delay(_backoff[round], ct).ConfigureAwait(false);
                }

                if (!succeeded)
                {
                    break; // The command is failing: later items stay pending, in order, for the next flush.
                }
            }

            return delivered;
        }
        finally
        {
            _flush.Release();
        }
    }

    /// <summary>Runs the command once when it is due, without the outbox. Never throws except for the caller's own cancellation.</summary>
    public async Task<SyncAttempt> DeliverAsync(TaskSyncEvent syncEvent, CancellationToken ct)
    {
        try
        {
            if (BuildPayload(syncEvent) is not { } payload)
            {
                return SyncAttempt.Skipped;
            }

            return await RunAsync(config(), payload.ToJson(), payload.IdempotencyKey, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new SyncAttempt(true, false, null, false, ex.Message);
        }
    }

    private void RaiseWarning(SyncAttempt attempt)
    {
        if (warnings is null)
        {
            return;
        }

        try
        {
            var how = attempt.TimedOut ? "timed out" : attempt.ExitCode is { } code ? $"exited with code {code}" : "could not run";
            var detail = string.IsNullOrWhiteSpace(attempt.Error) ? string.Empty : ": " + attempt.Error;
            warnings.Raise(new SyncWarning($"The sync command {how}{detail}", _clock.GetUtcNow()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The warning is a hint; an unwritable folder must not stop the pool.
        }
    }

    private SyncPayload? BuildPayload(TaskSyncEvent syncEvent)
    {
        var settings = config();
        if (!settings.Wants(syncEvent.Event) || !int.TryParse(syncEvent.TaskId, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            return null;
        }

        var task = findTask(number);
        if (task?.ExternalId is not { Length: > 0 } externalId)
        {
            return null;
        }

        var detail = string.Join('|', syncEvent.State, syncEvent.Branch, syncEvent.PullRequest, syncEvent.Reason);
        var key = IdempotencyKey(projectKey, number, externalId, syncEvent.Event, detail);
        TaskProgress? known = null;
        try
        {
            known = progress?.Invoke(number);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Progress is extra: the event still goes out without it.
        }

        return new SyncPayload(number, externalId, syncEvent.Event, syncEvent.State, task.Title,
            syncEvent.Branch, syncEvent.PullRequest, syncEvent.Reason, key, _clock.GetUtcNow(),
            known?.Attempt, known?.Gate?.WithoutSecrets(), known?.Cost);
    }

    private async Task<SyncAttempt> RunAsync(SyncOnChangeConfig settings, string payloadJson, string key, CancellationToken ct)
    {
        try
        {
            var result = await ShellRunner.RunAsync(settings.Command!, workingDirectory, timeout ?? DefaultTimeout,
                null, ct, passEnvironment(), payloadJson, isolateProfile: false).ConfigureAwait(false);
            var error = result.TimedOut
                ? "The command timed out and was stopped."
                : result.Succeeded ? null : Short(result.StandardError.Length > 0 ? result.StandardError : result.Output);
            return new SyncAttempt(true, result.Succeeded, result.TimedOut ? null : result.ExitCode, result.TimedOut, error, key);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new SyncAttempt(true, false, null, false, ex.Message, key);
        }
    }

    /// <summary>
    /// The key of one event: the same project, task, event and details (state, branch, pull request, reason) always give the
    /// same key, so a repeated event is recognised. The time is not part of it.
    /// </summary>
    public static string IdempotencyKey(string projectKey, int number, string externalId, string syncEvent, string? detail = null)
    {
        var text = string.Join('|', projectKey, number.ToString(CultureInfo.InvariantCulture), externalId, syncEvent, detail ?? string.Empty);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private static string Short(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length <= 500 ? trimmed : trimmed[..500];
    }
}
