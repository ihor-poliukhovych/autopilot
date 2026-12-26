using System.Globalization;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Net;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Intake;

/// <summary>One acceptance test of the contract's event body: its number (1-based) and status (passed, failed, manual, not-covered).</summary>
internal sealed record SourceAcceptanceStatus(int Number, string Status);

/// <summary>The body of the contract's <c>POST /tasks/{id}/events</c> (ADR 0261). Parts nothing is known for are left out.</summary>
internal sealed record SourceEventBody(string IdempotencyKey, string Event, DateTimeOffset At, string Runner, string? Branch, string? PullRequest, string? Reason,
    int? Attempt = null, TaskGateProgress? Gate = null, TaskCostProgress? Cost = null, IReadOnlyList<SourceAcceptanceStatus>? Acceptance = null);

/// <summary>One stored delivery: an event, a comment or a release, for the task with this source id.</summary>
internal sealed record SourceDelivery(string Kind, string SourceId, string? Json, string? Text = null, bool Question = false);

/// <summary>
/// Writes the lifecycle events of tasks that came from the HTTP task source back to it (ADR 0261). Each event of the project's
/// event log is stored once in a file outbox (the id of the event is the idempotency key) and sent to
/// <c>POST /tasks/{id}/events</c>; a failed or unreachable source leaves the item pending and it goes out on a later run, in order.
/// A <c>failed</c> event with a reason also posts that reason as a comment (the gate report), and <c>released</c> ends with
/// <c>POST /tasks/{id}/release</c>. A 409 means this runner does not hold the claim: it claims again and sends once more, and
/// drops the item only when the claim is finally lost (the claim answers 409, the claim keeper already closed the task, or
/// this runner gave the claim back). A task a person closed here is released too (<see cref="SourceClaimState.ReleaseDue"/>).
/// With <paramref name="tasks"/>, the comments the source holds when the question (needs-human) goes out are kept on the task
/// as plain comments: only later ones are answers.
/// </summary>
public sealed class HttpEventRelay(TaskEventLog log, SyncOutbox outbox, HttpTaskSourceClient client, TimeProvider? clock = null,
    Func<int, TaskProgress?>? progress = null, Func<int, IReadOnlyList<AtResult>>? acceptance = null, SourceClaimStore? claims = null,
    LocalTaskService? tasks = null) : ITaskSyncPublisher
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    /// <summary>The events the contract knows (the eight of ADR 0261).</summary>
    public static IReadOnlyList<string> Events { get; } =
        [TaskEventNames.Queued, TaskEventNames.Started, TaskEventNames.NeedsHuman, TaskEventNames.Parked,
            TaskEventNames.PullRequest, TaskEventNames.Merged, TaskEventNames.Released, TaskEventNames.Failed];

    private static readonly TimeSpan Window = TimeSpan.FromDays(7);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Why the last delivery stopped when the source refused the token, else null.</summary>
    public string? Problem { get; private set; }

    /// <summary>Gets <see cref="Problem"/> when a delivery stops on it.</summary>
    public Action<string>? Say { get; init; }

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

            // A text that looks like it holds a secret never leaves the machine, in the event as in the comment.
            var reason = string.IsNullOrWhiteSpace(evt.Reason) || !WriteBackTemplate.HoldsSecret(evt.Reason) ? evt.Reason : null;
            var gate = now?.Gate?.WithoutSecrets();
            var body = new SourceEventBody(evt.Id, evt.Event, evt.At, client.Runner, evt.Branch, evt.PullRequest, reason,
                now?.Attempt, gate, now?.Cost, statuses);
            Add(evt.Id, evt.At, new SourceDelivery("event", id, JsonSerializer.Serialize(body, Json), Question: evt.Event == TaskEventNames.NeedsHuman));
            if (evt.Event == TaskEventNames.Failed && !string.IsNullOrWhiteSpace(evt.Reason) && !WriteBackTemplate.HoldsSecret(evt.Reason))
            {
                Add(evt.Id + "-comment", evt.At, new SourceDelivery("comment", id, null,"The run failed.\n\n" + evt.Reason.Trim()));
            }

            if (evt.Event == TaskEventNames.Released)
            {
                Add(evt.Id + "-release", evt.At, new SourceDelivery("release", id, null,"The task was released."));
            }
        }

        // A person closed these here: the claim goes back, after the events that were waiting.
        if (claims is null)
        {
            return;
        }

        foreach (var (id, _) in claims.All().Where(s => s.Value.ReleaseDue).ToList())
        {
            var now = _clock.GetUtcNow();
            Add(string.Create(CultureInfo.InvariantCulture, $"closed-{id}-{now.UtcTicks}-release"), now,
                new SourceDelivery("release", id, null, "A person closed the task in Autopilot."));
            claims.Update(id, s => s with { ReleaseDue = false });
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
        Problem = null;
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
                // Read before the question goes out, so a comment written after it can only be an answer.
                var earlier = delivery.Question && claims is not null ? await EarlierCommentsAsync(delivery.SourceId, ct).ConfigureAwait(false) : null;
                var accepted = await SendAsync(item, delivery, ct).ConfigureAwait(false);
                if (!accepted && claims is not null && claims.Get(delivery.SourceId) is { Lost: false, Released: false }
                    && (await claims.ClaimAsync(client, delivery.SourceId, _clock, ct).ConfigureAwait(false)).Won)
                {
                    accepted = await SendAsync(item, delivery, ct).ConfigureAwait(false);
                    if (!accepted)
                    {
                        // The claim is ours and the call is still refused: keep it for a few more runs.
                        throw new SourceStatusException(409, "The task source answered 409 although the claim is held.");
                    }
                }

                if (accepted && delivery.Question && claims is not null)
                {
                    Asked(delivery.SourceId, earlier ?? []);
                }

                if (accepted && delivery.Kind == "release")
                {
                    claims?.Update(delivery.SourceId, s => s with { Claimed = false, Released = true, Until = null });
                }

                // Not accepted here means the claim is finally lost: the same call can never succeed.
                outbox.MarkDelivered(item.IdempotencyKey, _clock.GetUtcNow(), accepted ? null : 409);
                delivered++;
            }
            catch (LeaseNotConfirmedException ex)
            {
                // Only this task's claim is in doubt: it waits, the others go on.
                outbox.MarkFailed(item.IdempotencyKey, null, ex.Message);
                blocked.Add(delivery.SourceId);
            }
            catch (SourceStatusException ex) when (ex.Status is 401 or 403)
            {
                // The token is the trouble, not this item: everything waits, in order, and no try is used up.
                Problem = string.Create(CultureInfo.InvariantCulture,
                    $"The task source answered {ex.Status}: check the token in the environment variable {client.TokenEnvVar}. The events wait in the outbox.");
                Say?.Invoke(Problem);
                break;
            }
            catch (SourceStatusException ex) when (ex.IsRefusal || ex.Status == 409)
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
                or OperationCanceledException && !ct.IsCancellationRequested)
            {
                // The source is down or has a server fault: the item stays, later ones wait behind it so the order is kept.
                outbox.MarkFailed(item.IdempotencyKey, null, ex.Message);
                break;
            }
        }

        return delivered;
    }

    private async Task<IReadOnlyList<SourceComment>> EarlierCommentsAsync(string id, CancellationToken ct)
    {
        var listed = await client.ListClaimedAsync(claims!.Get(id).Cursor, ct).ConfigureAwait(false);
        return listed.FirstOrDefault(c => string.Equals(c.Id.Trim(), id, StringComparison.Ordinal))?.Comments ?? [];
    }

    // The question is out: what the source held before it is context, not an answer, and the cursor moves past it.
    private void Asked(string id, IReadOnlyList<SourceComment> earlier)
    {
        if (tasks?.FindByExternalId(HttpIntakeAutomation.ExternalId(id)) is { } task)
        {
            foreach (var comment in earlier.Where(c => !HttpClaimKeeper.Skipped(c, client.Runner)))
            {
                tasks.Comment(task.Number, "Comment in the task source from before the question:\n\n" + IssueText.Body(comment.Body), HttpClaimKeeper.AuthorOf(comment));
            }
        }

        var cursor = earlier.LastOrDefault(c => c.Cursor is not null)?.Cursor;
        claims!.Update(id, s => s with { Asked = true, Cursor = cursor ?? s.Cursor });
    }

    private async Task<bool> SendAsync(OutboxItem item, SourceDelivery delivery, CancellationToken ct) => delivery.Kind switch
    {
        "event" => await client.PostEventAsync(delivery.SourceId, JsonSerializer.Deserialize<JsonElement>(delivery.Json!, Json), ct).ConfigureAwait(false),
        "comment" => await client.PostCommentAsync(delivery.SourceId, item.IdempotencyKey, delivery.Text ?? string.Empty, ct).ConfigureAwait(false),
        _ => await ReleaseAsync(delivery, ct).ConfigureAwait(false),
    };

    /// <summary>How many times the source may refuse one delivery (a 4xx) before it is given up.</summary>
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
/// Keeps the claims of the tasks this machine took from the HTTP source (ADR 0261). Each call first renews the lease of each
/// task it holds, then takes the source's edits and answers and delivers the pending events. Only a 409 or <c>withdrawn</c> is
/// a lost claim: the local copy is then closed and its branch stays. A lease that ran out while nothing renewed it is claimed
/// again. An unreachable source changes nothing. While a pool runs it keeps every open task; the schedule
/// <c>task-source-intake</c> keeps only the tasks that wait for a person (<see cref="HttpClaimHooks.Keeps"/>).
/// </summary>
public sealed class HttpClaimKeeper(LocalTaskService tasks, HttpTaskSourceClient client, HttpEventRelay? relay = null, HttpClaimHooks? hooks = null,
    TimeProvider? clock = null)
{
    public const string LostReason = SourceClaimGuard.LostReason;
    public const string WithdrawnReason = SourceClaimGuard.WithdrawnReason;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>
    /// <see cref="RenewAsync"/>, then <see cref="FollowUpAsync"/>. Returns the ids (task numbers) of the tasks whose claim is
    /// gone, which are closed locally now. <paramref name="ct"/> limits the calls to the source; <paramref name="answerCt"/>
    /// (else <paramref name="ct"/>) is what the triage of an answer runs under.
    /// </summary>
    public async Task<IReadOnlyList<string>> CheckAsync(CancellationToken ct, CancellationToken? answerCt = null)
    {
        var lost = await RenewAsync(ct, answerCt).ConfigureAwait(false);
        return [.. lost, .. await FollowUpAsync(ct, answerCt).ConfigureAwait(false)];
    }

    /// <summary>
    /// Renews the leases, the task tried longest ago first, so a call that runs out of time does not leave the same tasks last
    /// every time. Returns the tasks whose claim is gone.
    /// </summary>
    public async Task<IReadOnlyList<string>> RenewAsync(CancellationToken ct, CancellationToken? answerCt = null)
    {
        var store = SourceClaimStore.For(tasks.Workspace, tasks.ProjectKey);
        var held = await HeldAsync(ct).ConfigureAwait(false);
        var lost = new List<string>();
        if (held.Count == 0)
        {
            return lost;
        }

        var claimed = await ListAsync(null, ct, answerCt).ConfigureAwait(false);
        var states = store.All();
        foreach (var task in held.OrderBy(t => states.GetValueOrDefault(SourceId(t))?.Tried ?? DateTimeOffset.MinValue).ThenBy(t => t.Number))
        {
            answerCt?.ThrowIfCancellationRequested();
            var id = SourceId(task);
            var reason = claimed.Any(c => c.Withdrawn && Is(c, id)) ? WithdrawnReason : null;
            if (reason is null)
            {
                if (ct.IsCancellationRequested)
                {
                    break; // Out of time: the ones not tried come first next time.
                }

                store.Update(id, s => s with { Tried = _clock.GetUtcNow() });
                try
                {
                    reason = (await store.ClaimAsync(client, id, _clock, ct).ConfigureAwait(false)).Won ? null : LostReason;
                }
                catch (Exception ex) when (ex is IntakeReadException and not SourceClaimsUnreadableException or InvalidOperationException
                    or HttpRequestException or OperationCanceledException && answerCt?.IsCancellationRequested != true)
                {
                    continue; // The lease is renewed on the next call.
                }
            }

            if (reason is not null)
            {
                SourceClaimGuard.Lose(tasks, store, task, id, reason);
                lost.Add(task.Number.ToString(CultureInfo.InvariantCulture));
            }
        }

        return lost;
    }

    /// <summary>
    /// Takes the source's edits and answers, delivers what is pending and triages the tasks that got an answer, renewing the
    /// leases meanwhile. Returns the tasks whose claim was found gone during that.
    /// </summary>
    public async Task<IReadOnlyList<string>> FollowUpAsync(CancellationToken ct, CancellationToken? answerCt = null)
    {
        var store = SourceClaimStore.For(tasks.Workspace, tasks.ProjectKey);
        var held = await HeldAsync(ct).ConfigureAwait(false);
        var answered = new List<LocalTask>();

        // One claimed list per cursor, so each task's comments are read from where that task left off.
        foreach (var group in held.GroupBy(t => store.Get(SourceId(t)).Cursor, StringComparer.Ordinal))
        {
            var claimed = await ListAsync(group.Key, ct, answerCt).ConfigureAwait(false);
            foreach (var task in group)
            {
                var id = SourceId(task);
                if (claimed.FirstOrDefault(c => Is(c, id)) is { Withdrawn: false } entry)
                {
                    var current = ApplyEdit(task, id, entry, store);
                    if (await TakeAnswerAsync(current, id, entry, store, ct).ConfigureAwait(false))
                    {
                        answered.Add(current);
                    }
                }
            }
        }

        if (relay is not null)
        {
            try
            {
                await relay.RunAsync(ct).ConfigureAwait(false); // After the renewal: an event needs the claim.
            }
            catch (OperationCanceledException) when (answerCt?.IsCancellationRequested != true)
            {
                // What did not go out stays in the outbox.
            }
        }

        var lost = new List<string>();
        foreach (var task in answered)
        {
            if (hooks?.Answered is { } triage)
            {
                var token = answerCt ?? ct;
                var work = triage(task, token);

                // A triage can outlast a lease, and nothing else renews while this call runs.
                while (hooks.RenewEvery is { } every && !token.IsCancellationRequested
                    && await Task.WhenAny(work, Task.Delay(every, _clock, token)).ConfigureAwait(false) != work)
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                    limit.CancelAfter(every);
                    lost.AddRange(await RenewAsync(limit.Token, token).ConfigureAwait(false));
                }

                await work.ConfigureAwait(false);

                // The triage can ask again without a needs-human event; the next comment then answers that question.
                if (hooks.AwaitsAnswer is { } asks && await asks(task, token).ConfigureAwait(false))
                {
                    store.Update(SourceId(task), s => s with { Asked = true });
                }
            }
        }

        return lost;
    }

    private async Task<List<LocalTask>> HeldAsync(CancellationToken ct)
    {
        var held = new List<LocalTask>();
        foreach (var task in tasks.List().Where(t => HttpEventRelay.SourceIdOf(t.ExternalId) is not null))
        {
            if (hooks?.Keeps is not { } keeps || await keeps(task, ct).ConfigureAwait(false))
            {
                held.Add(task);
            }
        }

        return held;
    }

    private async Task<IReadOnlyList<SourceTask>> ListAsync(string? after, CancellationToken ct, CancellationToken? answerCt)
    {
        try
        {
            return await client.ListClaimedAsync(after, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IntakeReadException or InvalidOperationException or HttpRequestException or JsonException
            or OperationCanceledException && answerCt?.IsCancellationRequested != true)
        {
            return []; // The leases are renewed all the same.
        }
    }

    private static string SourceId(LocalTask task) => HttpEventRelay.SourceIdOf(task.ExternalId)!;

    private static bool Is(SourceTask entry, string id) => string.Equals(entry.Id.Trim(), id, StringComparison.Ordinal);

    // An edit reaches a waiting or parked task before its next step; a running step keeps the text it started with.
    // Only the source's part of the title and body changes: labels, the link, the state and what was added here stay.
    private LocalTask ApplyEdit(LocalTask task, string id, SourceTask entry, SourceClaimStore store)
    {
        if (task.Closed || string.IsNullOrWhiteSpace(entry.Title) || hooks?.IsRunning?.Invoke(task) == true)
        {
            return task;
        }

        return SourceText.Apply(tasks, store, id, task, HttpIntakeAutomation.ToImport(entry, task.ExternalId!));
    }

    // A person's comment after needs-human is the answer: it is recorded as `task answer` records it, a comment and a section
    // of the text, which the implementer and the reviewer read; and the task is triaged again. The text of the answer is the
    // source's, so it is quoted in the body. The cursor of the task moves only past comments that were taken, or skipped on
    // purpose (this runner's own and empty ones); a person's comment on a task that does not wait stays unread.
    private async Task<bool> TakeAnswerAsync(LocalTask task, string id, SourceTask entry, SourceClaimStore store, CancellationToken ct)
    {
        var all = entry.Comments ?? [];
        var answers = all.Where(c => !Skipped(c, client.Runner)).ToList();
        var awaits = answers.Count > 0 && !task.Closed && store.Get(id).Asked
            && hooks?.AwaitsAnswer is { } asks && await asks(task, ct).ConfigureAwait(false);
        // ADR 0275: a comment of the source proves no person, so it cannot trust a site. Only "no" is taken as the answer to that question.
        if (awaits && hooks?.LinkQuestion is { } linkQuestion && await linkQuestion(task, ct).ConfigureAwait(false) is { } question
            && LinkTrust.HostOf(question.Topic, question.Reason) is { } host)
        {
            if (LinkTrust.IsDecline(Clean(answers[^1].Body), question))
            {
                new TrustedSiteStore(tasks.Workspace, tasks.ProjectKey).Decline(task.Id, host);
            }
            else
            {
                await KeepLinkQuestionAsync(task, id, host, all, answers, store, ct).ConfigureAwait(false);
                return false;
            }
        }

        if (awaits)
        {
            var text = string.Join("\n\n", answers.Select(c => Clean(c.Body)));
            TriageAnswer.Record(tasks, task.Number, text, AuthorOf(answers[^1]), trackerCopy: true);
            var body = tasks.Get(task.Number)!.Body.TrimEnd();
            tasks.Update(task.Number, null, (body.Length == 0 ? string.Empty : body + "\n\n") + TriageAnswer.SectionHeading + "\n\n" + IssueText.Body(text) + "\n",
                AuthorOf(answers[^1]));
        }

        var passed = awaits ? all.ToList() : all.TakeWhile(c => Skipped(c, client.Runner)).ToList();
        if (passed.LastOrDefault(c => c.Cursor is not null)?.Cursor is { } cursor)
        {
            store.Update(id, s => s with { Cursor = cursor, Asked = s.Asked && !awaits });
        }
        else if (awaits)
        {
            store.Update(id, s => s with { Asked = false });
        }

        return awaits;
    }

    // The question stays open and nothing is triaged again. The comments are kept and passed over, and the source is told once
    // for each site where the answer is given.
    private async Task KeepLinkQuestionAsync(LocalTask task, string id, string host, IReadOnlyList<SourceComment> all, IReadOnlyList<SourceComment> comments,
        SourceClaimStore store, CancellationToken ct)
    {
        if (all.LastOrDefault(c => c.Cursor is not null)?.Cursor is { } cursor)
        {
            foreach (var comment in comments)
            {
                tasks.Comment(task.Number, "Comment in the task source, not taken as an answer to the question about a site:\n\n" + IssueText.Body(comment.Body), AuthorOf(comment));
            }

            store.Update(id, s => s with { Cursor = cursor });
        }

        if (string.Equals(store.Get(id).LinkHintHost, host, StringComparison.Ordinal))
        {
            return;
        }

        var hint = $"Autopilot asks whether to trust the site {host}, and a comment here cannot answer yes. {LinkTrust.WhereToTrust} "
            + "To go on without the link, comment: no";
        try
        {
            if (await client.PostCommentAsync(id, $"link-trust-{task.Number}-{host}", hint, ct).ConfigureAwait(false))
            {
                store.Update(id, s => s with { LinkHintHost = host });
            }
        }
        catch (Exception ex) when (ex is IntakeReadException or InvalidOperationException or HttpRequestException or JsonException
            or OperationCanceledException && !ct.IsCancellationRequested)
        {
            // The next comment tries again.
        }
    }

    internal static bool Skipped(SourceComment comment, string runner) => string.IsNullOrWhiteSpace(IssueText.Body(comment.Body))
        || string.Equals(comment.Author?.Trim(), runner, StringComparison.OrdinalIgnoreCase);

    internal static string AuthorOf(SourceComment comment) =>
        IssueText.Visible(comment.Author ?? string.Empty).ReplaceLineEndings(" ").Trim() is { Length: > 0 and <= 100 } who ? who : "task source";

    // The answer is the person's words, so the comment is not quoted; hidden and invisible text goes and the length is capped.
    private static string Clean(string body)
    {
        var text = IssueText.Visible(IssueText.StripHidden(body)).Trim();
        return text.Length <= IssueText.MaxBodyLength ? text : text[..IssueText.MaxBodyLength];
    }
}
