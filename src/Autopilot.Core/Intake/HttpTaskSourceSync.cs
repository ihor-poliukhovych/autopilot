using System.Globalization;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Intake;

/// <summary>One acceptance test of the contract's event body: its number (1-based) and status (passed, failed, manual, not-covered).</summary>
internal sealed record SourceAcceptanceStatus(int Number, string Status);

/// <summary>The body of the contract's <c>POST /tasks/{id}/events</c> (ADR 0261). Parts nothing is known for are left out.</summary>
internal sealed record SourceEventBody(string IdempotencyKey, string Event, DateTimeOffset At, string Runner, string? Branch, string? PullRequest, string? Reason,
    int? Attempt = null, TaskGateProgress? Gate = null, TaskCostProgress? Cost = null, IReadOnlyList<SourceAcceptanceStatus>? Acceptance = null);

/// <summary>One stored delivery: an event, a comment or a release, for the task with this source id.</summary>
internal sealed record SourceDelivery(string Kind, string SourceId, string? Json, string? Text = null);

/// <summary>
/// Writes the lifecycle events of tasks that came from the HTTP task source back to it (ADR 0261). Each event of the project's
/// event log is stored once in a file outbox (the id of the event is the idempotency key) and sent to
/// <c>POST /tasks/{id}/events</c>; a failed or unreachable source leaves the item pending and it goes out on a later run, in order.
/// A <c>failed</c> event with a reason also posts that reason as a comment (the gate report), and <c>released</c> ends with
/// <c>POST /tasks/{id}/release</c>. A 409 means this runner no longer holds the claim: the item is dropped, it can never be accepted.
/// </summary>
public sealed class HttpEventRelay(TaskEventLog log, SyncOutbox outbox, HttpTaskSourceClient client, TimeProvider? clock = null,
    Func<int, TaskProgress?>? progress = null, Func<int, IReadOnlyList<AtResult>>? acceptance = null) : ITaskSyncPublisher
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The events the contract knows (the eight of ADR 0261).</summary>
    public static IReadOnlyList<string> Events { get; } =
        [TaskEventNames.Queued, TaskEventNames.Started, TaskEventNames.NeedsHuman, TaskEventNames.Parked,
            TaskEventNames.PullRequest, TaskEventNames.Merged, TaskEventNames.Released, TaskEventNames.Failed];

    private static readonly TimeSpan Window = TimeSpan.FromDays(7);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>The pool recorded the event in the log just before this publisher runs; it is sent now.</summary>
    public async Task PublishAsync(TaskSyncEvent syncEvent, CancellationToken ct) => await RunAsync(ct).ConfigureAwait(false);

    public async Task FlushPendingAsync(CancellationToken ct) => await RunAsync(ct).ConfigureAwait(false);

    /// <summary>Stores what the log holds that is new and delivers what is pending. Returns how many deliveries went out. Never throws except for cancellation.</summary>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Enqueue();
            return await DeliverAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Enqueue()
    {
        foreach (var evt in log.Since(_clock.GetUtcNow() - Window))
        {
            if (!Events.Contains(evt.Event, StringComparer.Ordinal) || SourceIdOf(evt.ExternalId) is not { } id)
            {
                continue;
            }

            TaskProgress? now = null;
            IReadOnlyList<SourceAcceptanceStatus>? statuses = null;
            if (evt.TaskNumber is { } number)
            {
                now = SafeRead(() => progress?.Invoke(number));
                var results = SafeRead(() => acceptance?.Invoke(number));
                if (results is { Count: > 0 })
                {
                    statuses = results.Select((r, i) => new SourceAcceptanceStatus(i + 1, AtResult.StatusText(r.Status))).ToList();
                }
            }

            var body = new SourceEventBody(evt.Id, evt.Event, evt.At, client.Runner, evt.Branch, evt.PullRequest, evt.Reason,
                now?.Attempt, now?.Gate, now?.Cost, statuses);
            Add(evt.Id, evt.At, new SourceDelivery("event", id, JsonSerializer.Serialize(body, Json)));
            if (evt.Event == TaskEventNames.Failed && !string.IsNullOrWhiteSpace(evt.Reason) && !WriteBackTemplate.HoldsSecret(evt.Reason))
            {
                Add(evt.Id + "-comment", evt.At, new SourceDelivery("comment", id, null,"The run failed.\n\n" + evt.Reason.Trim()));
            }

            if (evt.Event == TaskEventNames.Released)
            {
                Add(evt.Id + "-release", evt.At, new SourceDelivery("release", id, null,"The task was released."));
            }
        }
    }

    // Progress is extra: a store that cannot be read never stops an event.
    private static T? SafeRead<T>(Func<T?> read) where T : class
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private void Add(string key, DateTimeOffset at, SourceDelivery delivery) =>
        outbox.TryAdd(new OutboxItem(key, JsonSerializer.Serialize(delivery, Json), at));

    private async Task<int> DeliverAsync(CancellationToken ct)
    {
        var delivered = 0;
        var blocked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in outbox.Pending())
        {
            if (JsonSerializer.Deserialize<SourceDelivery>(item.Payload, Json) is not { } delivery)
            {
                outbox.MarkDelivered(item.IdempotencyKey, _clock.GetUtcNow(), null);
                continue;
            }

            if (blocked.Contains(delivery.SourceId))
            {
                continue; // An earlier item of this task was refused: keep this task's order.
            }

            try
            {
                var accepted = delivery.Kind switch
                {
                    "event" => await client.PostEventAsync(delivery.SourceId, JsonSerializer.Deserialize<JsonElement>(delivery.Json!, Json), ct).ConfigureAwait(false),
                    "comment" => await client.PostCommentAsync(delivery.SourceId, item.IdempotencyKey, delivery.Text ?? string.Empty, ct).ConfigureAwait(false),
                    _ => await ReleaseAsync(delivery, ct).ConfigureAwait(false),
                };

                // A 409 is final: the claim is not ours, so the same call can never succeed. It is not retried.
                outbox.MarkDelivered(item.IdempotencyKey, _clock.GetUtcNow(), accepted ? null : 409);
                delivered++;
            }
            catch (SourceStatusException ex) when (ex.IsRefusal)
            {
                // The source refuses this one call (404, 400 ...): only this task waits behind it, and after a few tries it is given up,
                // so it never holds back the items of other tasks.
                var final = item.Attempts + 1 >= MaxRefusals;
                if (final)
                {
                    outbox.MarkDelivered(item.IdempotencyKey, _clock.GetUtcNow(), ex.Status);
                }
                else
                {
                    outbox.MarkFailed(item.IdempotencyKey, ex.Status, ex.Message);
                    blocked.Add(delivery.SourceId);
                }
            }
            catch (Exception ex) when (ex is IntakeReadException or InvalidOperationException or HttpRequestException or JsonException
                or TaskCanceledException && !ct.IsCancellationRequested)
            {
                // The source is down or has a server fault: the item stays, later ones wait behind it so the order is kept.
                outbox.MarkFailed(item.IdempotencyKey, null, ex.Message);
                break;
            }
        }

        return delivered;
    }

    /// <summary>How many times the source may refuse one delivery (a 4xx other than 409) before it is given up.</summary>
    public const int MaxRefusals = 5;

    private async Task<bool> ReleaseAsync(SourceDelivery delivery, CancellationToken ct)
    {
        await client.ReleaseAsync(delivery.SourceId, delivery.Text ?? string.Empty, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>The id in the source from <c>tasksource:&lt;id&gt;</c>, or null for a task that did not come from it.</summary>
    public static string? SourceIdOf(string? externalId)
    {
        const string prefix = HttpIntakeAutomation.SystemName + ":";
        return externalId is not null && externalId.StartsWith(prefix, StringComparison.Ordinal) && externalId.Length > prefix.Length ? externalId[prefix.Length..] : null;
    }
}

/// <summary>
/// The comment write of <c>sync.writeBack</c> for a task of the HTTP source: the triage comment and the final comment go to
/// <c>POST /tasks/{id}/comments</c> with the key of the event as <c>idempotencyKey</c> (ADR 0261). Tag, state and close are not part of the
/// contract and are left out.
/// </summary>
public sealed class HttpTaskSourceWriteBackConnector(Func<HttpTaskSourceClient> client) : ITrackerWriteBackConnector
{
    public string Name => "task-source";

    public async Task<IReadOnlyList<string>> ApplyAsync(TrackerWriteBackAction action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (HttpEventRelay.SourceIdOf(action.ExternalId) is not { } id)
        {
            throw new InvalidOperationException($"The external id \"{action.ExternalId}\" is not a task of the task source.");
        }

        if (string.IsNullOrWhiteSpace(action.Comment))
        {
            return [];
        }

        if (!await client().PostCommentAsync(id, action.Key, action.Comment, ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException("The task source says this runner does not hold the claim; the comment was not written.");
        }

        return ["comment added"];
    }
}

/// <summary>
/// Keeps the claims of the tasks this machine took from the HTTP source (ADR 0261). Each call delivers the pending events, asks
/// the source what this runner still holds, renews the lease of each claim it holds and closes the local copy of a task that was
/// lost or withdrawn, leaving its branch where it is. An unreachable source changes nothing: the pool goes on with what it holds.
/// It is called only while a pool runs, so a stopped pool renews no lease.
/// </summary>
public sealed class HttpClaimKeeper(LocalTaskService tasks, HttpTaskSourceClient client, HttpEventRelay? relay = null, HttpClaimHooks? hooks = null)
{
    public const string LostReason = "The claim on this task in the task source is lost.";
    public const string WithdrawnReason = "A person took this task back in the task source.";

    /// <summary>
    /// Renews the leases and returns the ids (task numbers) of the tasks whose claim is gone, which are closed locally now.
    /// </summary>
    public async Task<IReadOnlyList<string>> CheckAsync(CancellationToken ct)
    {
        var held = tasks.List().Where(t => HttpEventRelay.SourceIdOf(t.ExternalId) is not null).ToList();
        if (relay is not null)
        {
            await relay.RunAsync(ct).ConfigureAwait(false); // Events need the claim: they go out before it can be lost here.
        }

        if (held.Count == 0)
        {
            return [];
        }

        IReadOnlyList<SourceTask> claimed;
        try
        {
            claimed = await client.ListClaimedAsync(hooks?.Cursor?.Read(), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IntakeReadException or InvalidOperationException or HttpRequestException or JsonException
            or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return [];
        }

        var lost = new List<string>();
        var seen = new List<SourceComment>();
        foreach (var task in held)
        {
            var id = HttpEventRelay.SourceIdOf(task.ExternalId)!;
            var entry = claimed.FirstOrDefault(c => string.Equals(c.Id?.Trim(), id, StringComparison.Ordinal));
            string? reason = entry is null ? LostReason : entry.Withdrawn ? WithdrawnReason : null;
            if (reason is null)
            {
                try
                {
                    reason = (await client.ClaimAsync(id, ct).ConfigureAwait(false)).Won ? null : LostReason;
                }
                catch (Exception ex) when (ex is IntakeReadException or InvalidOperationException or HttpRequestException
                    or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    continue; // The lease is renewed on the next call.
                }
            }

            if (reason is null)
            {
                var current = ApplyEdit(task, entry!);
                seen.AddRange(await TakeAnswerAsync(current, entry!, ct).ConfigureAwait(false));
                continue;
            }

            tasks.Close(task.Number, "autopilot", reason);
            tasks.AppendHistory(task.Number, LocalTaskService.HistoryKind.Closed, reason, "Work on the task stopped. The branch is left in place.");
            lost.Add(task.Number.ToString(CultureInfo.InvariantCulture));
        }

        if (hooks?.Cursor is { } cursor && NewestCursor(seen) is { } newest)
        {
            cursor.Write(newest);
        }

        return lost;
    }

    // An edit reaches a waiting or parked task before its next step; a running step keeps the text it started with.
    // Only the title and the body (with the acceptance tests) are taken: labels, the link and the state of the copy stay as they are.
    private LocalTask ApplyEdit(LocalTask task, SourceTask entry)
    {
        if (task.Closed || string.IsNullOrWhiteSpace(entry.Title) || hooks?.IsRunning?.Invoke(task) == true)
        {
            return task;
        }

        var item = HttpIntakeAutomation.ToImport(entry, task.ExternalId!);
        if (item.Title == task.Title && item.Body == task.Body)
        {
            return task;
        }

        return tasks.Import(item with { Labels = task.Labels, Url = task.ExternalUrl ?? item.Url, Number = null }).Task;
    }

    // A person's comment after needs-human is the answer: it is recorded as `task answer` records it (a comment on the copy; the
    // text of the copy is the source's) and the task is triaged again. Comments of this runner itself are not answers.
    private async Task<IReadOnlyList<SourceComment>> TakeAnswerAsync(LocalTask task, SourceTask entry, CancellationToken ct)
    {
        var comments = (entry.Comments ?? []).Where(c => !string.IsNullOrWhiteSpace(c.Body)
            && !string.Equals(c.Author?.Trim(), client.Runner, StringComparison.OrdinalIgnoreCase)).ToList();
        if (comments.Count == 0 || task.Closed || hooks?.AwaitsAnswer is not { } awaits || !await awaits(task, ct).ConfigureAwait(false))
        {
            return comments;
        }

        var author = comments[^1].Author?.Trim() is { Length: > 0 } who ? who : "task source";
        TriageAnswer.Record(tasks, task.Number, string.Join("\n\n", comments.Select(c => c.Body.Trim())), author, trackerCopy: true);
        if (hooks.Answered is { } answered)
        {
            await answered(task, ct).ConfigureAwait(false);
        }

        return comments;
    }

    private static string? NewestCursor(IReadOnlyList<SourceComment> comments)
    {
        var withCursor = comments.Where(c => c.Cursor is not null).ToList();
        if (withCursor.Count == 0)
        {
            return null;
        }

        var dated = withCursor.Where(c => DateTimeOffset.TryParse(c.At, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _)).ToList();
        return (dated.Count == withCursor.Count
            ? dated.MaxBy(c => DateTimeOffset.Parse(c.At!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal))!
            : withCursor[^1]).Cursor;
    }
}
