using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Redaction;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Sync;

/// <summary>
/// One write to one tracker item: the parts that are null are left alone. <see cref="Key"/> is the idempotency key of
/// the event; a connector uses it so that a repeated call posts no second comment.
/// </summary>
public sealed record TrackerWriteBackAction(string ExternalId, string Key, string Event, string? Comment, string? Tag, string? State, string? Close = null, IReadOnlyList<string>? PastStates = null, bool Signed = true);

/// <summary>
/// The write tier of a tracker connector for <c>sync.writeBack</c> (ADR 0073, ADR 0110): it can add one comment, add one tag,
/// set one state and, when <see cref="CanClose"/>, close the item. It has no call that deletes or reassigns anything. A call must be safe to repeat.
/// </summary>
public interface ITrackerWriteBackConnector
{
    /// <summary>A short name for messages and history, such as "azure-devops".</summary>
    string Name { get; }

    /// <summary>True when the tracker has a generic close (GitHub). Azure DevOps has none: its rule uses a state name.</summary>
    bool CanClose => false;

    /// <summary>Applies the action and says in words what changed and what was already there. Throws when the tracker refused.</summary>
    Task<IReadOnlyList<string>> ApplyAsync(TrackerWriteBackAction action, CancellationToken ct);
}

/// <summary>The stored form of one write-back: what is (or would be) written for which task and event.</summary>
public sealed record WriteBackPayload(
    int TaskNumber,
    string ExternalId,
    string Event,
    string Title,
    string? Comment,
    string? Tag,
    string? TargetState,
    bool Preview,
    string IdempotencyKey,
    DateTimeOffset Time,
    string? Close = null,
    bool FromEventLog = false,
    bool Unsigned = false)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static WriteBackPayload? Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<WriteBackPayload>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The parts in words, for history and the log: <c>comment, tag "x", state "Active"</c>.</summary>
    public string Parts()
    {
        var parts = new List<string>();
        if (Comment is not null) { parts.Add("comment"); }
        if (Tag is not null) { parts.Add($"tag \"{Tag}\""); }
        if (TargetState is not null) { parts.Add($"state \"{TargetState}\""); }
        if (Close is not null) { parts.Add($"close ({Close})"); }
        return string.Join(", ", parts);
    }
}

/// <summary>Fills the placeholders of a write-back comment. An unknown placeholder is a settings error, found when the settings load.</summary>
public static partial class WriteBackTemplate
{
    [GeneratedRegex(@"\{([A-Za-z]+)\}")]
    private static partial Regex Placeholder();

    public static IReadOnlyList<string> UnknownPlaceholders(string? template) =>
        template is null
            ? []
            : Placeholder().Matches(template).Select(m => m.Groups[1].Value)
                .Where(name => !WriteBackPlaceholders.All.Contains(name, StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal).ToList();

    /// <summary>The text with every known placeholder replaced; a value that is missing becomes an empty text. Lines left empty at the end are cut.</summary>
    public static string Render(string template, int taskNumber, string externalId, string title, TaskSyncEvent syncEvent)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(syncEvent);
        var text = Placeholder().Replace(template, m => m.Groups[1].Value switch
        {
            "taskNumber" => taskNumber.ToString(CultureInfo.InvariantCulture),
            "externalId" => externalId,
            "title" => title,
            "event" => syncEvent.Event,
            "state" => syncEvent.State,
            "branch" => syncEvent.Branch ?? string.Empty,
            "pullRequest" => syncEvent.PullRequest ?? string.Empty,
            "reason" => syncEvent.Reason ?? string.Empty,
            "understanding" or "detailedDescription" or "plan" or "testing" or "acceptance" or "verdict" or "risk" => string.Empty,
            _ => m.Value,
        });
        return text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();
    }

    /// <summary>The same for an event of the event log (ADR 0110): <c>commit</c>, <c>baseBranch</c> and <c>integrationBranch</c> are filled too.</summary>
    public static string Render(string template, int taskNumber, string externalId, string title, TaskEvent evt)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(evt);
        var text = Placeholder().Replace(template, m => m.Groups[1].Value switch
        {
            "taskNumber" => taskNumber.ToString(CultureInfo.InvariantCulture),
            "externalId" => externalId,
            "title" => title,
            "event" => evt.Event,
            "state" => evt.Event,
            "branch" => evt.Branch ?? string.Empty,
            "pullRequest" => evt.PullRequest ?? evt.MergedPullRequest ?? string.Empty,
            "reason" => evt.Reason ?? string.Empty,
            "commit" => evt.Commit ?? string.Empty,
            "baseBranch" => evt.BaseBranch ?? string.Empty,
            "integrationBranch" => evt.IntegrationBranch ?? string.Empty,
            "summary" => evt.Summary?.Trim() ?? string.Empty,
            "testing" => string.Join("\n\n", evt.Testing ?? []),
            "files" => string.Join("\n", evt.Files ?? []),
            "understanding" => evt.Understanding ?? string.Empty,
            "detailedDescription" => evt.DetailedDescription is { } detail ? Prompts.TriageDetailText.Render(detail, Prompts.TriageDetailText.English) : string.Empty,
            "plan" => Lines(evt.Plan),
            "acceptance" => Lines(evt.Acceptance),
            "verdict" => evt.Verdict ?? string.Empty,
            "risk" => evt.Risk ?? string.Empty,
            _ => m.Value,
        });
        return text.ReplaceLineEndings("\n").TrimEnd();
    }

    /// <summary>A list as text: one line, so one paragraph in the tracker, per item (ADR 0137).</summary>
    public static string Lines(IReadOnlyList<string>? items) =>
        items is null ? string.Empty : string.Join('\n', items.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i.ReplaceLineEndings(" ").Trim()));

    /// <summary>True when the template uses <c>{pullRequest}</c>.</summary>
    public static bool UsesPullRequest(string? template) =>
        template is not null && Placeholder().Matches(template).Any(m => m.Groups[1].Value == "pullRequest");

    /// <summary>True when the project's redactor finds a token, key, password or connection string in the text. Paths, hosts and addresses do not count.</summary>
    public static bool HoldsSecret(string text)
    {
        var redacted = SecretRedactor.Redact(text);
        string[] markers = [SecretRedactor.Token, SecretRedactor.PrivateKey, SecretRedactor.Secret,
            SecretRedactor.ConnectionString, SecretRedactor.Credentials, SecretRedactor.Unprocessable];
        return markers.Any(m => redacted.Contains(m, StringComparison.Ordinal));
    }
}

/// <summary>What <see cref="TrackerWriteBackService.EnqueueEvent"/> did with one event of the event log.</summary>
public enum WriteBackStage
{
    /// <summary>No rule applies, or the event was seen before.</summary>
    Nothing,
    Queued,
    Previewed,

    /// <summary>The item cannot be written to (no external id, a source without write-back, no link); <see cref="WriteBackStageResult.Detail"/> says why.</summary>
    Skipped,

    /// <summary>The comment holds a secret-looking string and is never sent.</summary>
    Refused,
}

public sealed record WriteBackStageResult(WriteBackStage Stage, string? Detail = null, int TaskNumber = 0, string Event = "");

/// <summary>
/// Writes a task's events back to its tracker item as <c>sync.writeBack</c> says (ADR 0073): for an event that has a rule
/// and a task that has an external id, the comment, tag and state of the rule are stored in a persistent outbox and then
/// applied through the project's <see cref="ITrackerWriteBackConnector"/>.
/// In preview mode the write is stored and put on the task's history, and nothing is sent. A key is written at most
/// once, also after a restart; a failed write is tried again with the backoff of the sync command. Every write, preview
/// and final failure is put on the task's history through <paramref name="audit"/>. Never throws except for cancellation.
/// </summary>
public sealed class TrackerWriteBackService(
    string projectKey,
    Func<SyncWriteBackConfig> config,
    Func<int, LocalTask?> findTask,
    Func<ITrackerWriteBackConnector?> connector,
    SyncOutbox outbox,
    TimeProvider? clock = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    IReadOnlyList<TimeSpan>? backoff = null,
    Action<int, string, string?>? audit = null,
    Func<string, LocalTask?>? findTrackerTask = null,
    Action<string>? log = null) : ITaskSyncPublisher
{
    public const string SecretRefusal = "Not sent: the comment holds a secret-looking string (token, key, password or connection string).";
    public const string NoConnector = "The project has no tracker module that can be written to.";

    /// <summary>A write for an event of the event log is tried once per tick and given up after this many tries (ADR 0110).</summary>
    public const int LogDrivenMaxAttempts = 3;

    public const string SkippedPrefix = "Skipped: ";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly IReadOnlyList<TimeSpan> _backoff = backoff ?? OutboundSyncService.DefaultBackoff;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? ((span, token) => Task.Delay(span, clock ?? TimeProvider.System, token));
    private readonly SemaphoreSlim _flush = new(1, 1);
    private IReadOnlyList<string> _failures = [];

    /// <summary>The tries that failed in the last <see cref="FlushAsync"/>, one line each. Empty when all went through.</summary>
    public IReadOnlyList<string> LastFailures => _failures;

    public async Task PublishAsync(TaskSyncEvent syncEvent, CancellationToken ct)
    {
        try
        {
            if (!Enqueue(syncEvent))
            {
                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A bad settings file or an unwritable outbox must not stop the pool; this event is not written back.
            return;
        }

        await FlushAsync(ct).ConfigureAwait(false);
    }

    public async Task FlushPendingAsync(CancellationToken ct) => await FlushAsync(ct).ConfigureAwait(false);

    /// <summary>Stores the write of an event when one is due. False when nothing is due, the event was seen before, or it was only a preview.</summary>
    public bool Enqueue(TaskSyncEvent syncEvent)
    {
        ArgumentNullException.ThrowIfNull(syncEvent);
        // A tracker project's pool id is the tracker's number, which is the copy's external id, not its local number.
        var found = findTrackerTask is not null
            ? findTrackerTask(syncEvent.TaskId)
            : int.TryParse(syncEvent.TaskId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? findTask(parsed) : null;
        if (found is null)
        {
            if (config().For(null).RuleFor(syncEvent.Event) is not null)
            {
                log?.Invoke($"write-back: no task found for event \"{syncEvent.Event}\" of task id {syncEvent.TaskId}; nothing is written back");
            }

            return false;
        }

        if (found is not { ExternalId: { Length: > 0 } externalId } task)
        {
            return false;
        }

        var number = task.Number;

        var settings = config().For(TaskEventNames.Sources.Of(externalId));
        if (settings.RuleFor(syncEvent.Event) is not { } rule)
        {
            return false;
        }

        if (!rule.Matches(TaskEventNames.Sources.Of(externalId), syncEvent.Reason))
        {
            return false;
        }

        if (WriteBackTemplate.UsesPullRequest(rule.Comment) && !IsHttpLink(syncEvent.PullRequest))
        {
            Audit(number, SkippedPrefix + "no pull request link to write back", $"The {syncEvent.Event} event has no http(s) link to a pull request.");
            return false;
        }

        var comment = string.IsNullOrWhiteSpace(rule.Comment) ? null : WriteBackTemplate.Render(rule.Comment, number, externalId, task.Title, syncEvent);
        var detail = string.Join('|', syncEvent.State, syncEvent.Branch, syncEvent.PullRequest, syncEvent.Reason);
        var key = OutboundSyncService.IdempotencyKey(projectKey, number, externalId, "write-back:" + syncEvent.Event, detail);
        var payload = new WriteBackPayload(number, externalId, syncEvent.Event.ToLowerInvariant(), task.Title,
            string.IsNullOrWhiteSpace(comment) ? null : comment, Blank(rule.Tag), Blank(rule.State), settings.Preview, key, _clock.GetUtcNow(), Blank(rule.Close));
        return Store(payload).Stage == WriteBackStage.Queued;
    }

    /// <summary>
    /// Stores the write of one event of the event log when a rule of <c>sync.writeBack</c> wants it (ADR 0110): a rule filter
    /// (<c>source</c>, <c>reason</c>) that does not match gives nothing; an item that cannot be written to is stored as skipped, once, with the
    /// reason. The key comes from the event's own id, so a replay, a second tick or a restart stores nothing new.
    /// </summary>
    public WriteBackStageResult EnqueueEvent(TaskEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        var nothing = new WriteBackStageResult(WriteBackStage.Nothing);
        try
        {
            var settings = config().For(evt.Source ?? TaskEventNames.Sources.Of(evt.ExternalId ?? string.Empty));
            if (evt.TaskNumber is not { } number || settings.Resolve(evt.Event) is not { } resolved || !resolved.Rule.MatchesReason(evt.Reason))
            {
                return nothing;
            }

            var rule = resolved.Rule;
            var triaged = string.Equals(evt.Event, TaskEventNames.Triaged, StringComparison.OrdinalIgnoreCase);
            if (triaged && !TriagedComment.Wants(settings.OnlyVerdict, evt.Verdict))
            {
                return nothing;
            }

            var externalId = evt.ExternalId ?? string.Empty;
            var eventName = evt.Event.ToLowerInvariant();
            var key = OutboundSyncService.IdempotencyKey(projectKey, number, externalId, "write-back:" + eventName, evt.Id);
            if (outbox.Get(key) is not null)
            {
                return nothing;
            }

            var source = evt.Source ?? TaskEventNames.Sources.Of(externalId);
            var skip = string.IsNullOrWhiteSpace(externalId) ? "the task has no external id (it did not come from a tracker)"
                : source is not (TaskEventNames.Sources.GitHub or TaskEventNames.Sources.AzureDevOps or Intake.HttpIntakeAutomation.SystemName) ? $"the source \"{source}\" has no write-back"
                : null;
            if (skip is null && !rule.Matches(source, evt.Reason))
            {
                return nothing; // A source filter that names the other tracker: this rule is not for this item.
            }

            var title = evt.Title ?? string.Empty;
            var comment = triaged
                ? TriagedComment.Build(rule, settings, evt, number, externalId, title)
                : resolved.BuiltInComment ? FinalCommentText.Build(evt, title, settings.FinalComment.Language, settings.FinalComment.Signature)
                : string.IsNullOrWhiteSpace(rule.Comment) ? null : WriteBackTemplate.Render(rule.Comment, number, externalId, title, evt);
            if (skip is null && WriteBackTemplate.UsesPullRequest(rule.Comment) && string.IsNullOrWhiteSpace(evt.PullRequest ?? evt.MergedPullRequest))
            {
                skip = "the event has no link to the pull request for {pullRequest}";
            }

            var payload = new WriteBackPayload(number, externalId, eventName, title, string.IsNullOrWhiteSpace(comment) ? null : comment, Blank(rule.Tag),
                Blank(rule.State), resolved.Preview, key, _clock.GetUtcNow(), Blank(rule.Close), FromEventLog: true,
                Unsigned: triaged || (resolved.BuiltInComment && !FinalCommentText.Signs(settings.FinalComment.Signature)));
            if (triaged && payload.Comment is null && payload.Tag is null && payload.TargetState is null && payload.Close is null)
            {
                return nothing; // A triaged result with nothing to say (no understanding, plan or question) writes nothing.
            }

            if (skip is not null)
            {
                var skipped = payload with { Comment = null };
                if (!outbox.TryAdd(new OutboxItem(key, skipped.ToJson(), payload.Time, Delivered: true, DeliveredAt: payload.Time, LastError: SkippedPrefix + skip)))
                {
                    return nothing;
                }

                Audit(number, $"Write-back for \"{eventName}\" skipped: {skip}.", null);
                return new WriteBackStageResult(WriteBackStage.Skipped, skip, number, eventName);
            }

            return Store(payload);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return nothing;
        }
    }

    private WriteBackStageResult Store(WriteBackPayload payload)
    {
        var key = payload.IdempotencyKey;
        var number = payload.TaskNumber;
        var externalId = payload.ExternalId;
        var none = new WriteBackStageResult(WriteBackStage.Nothing, null, number, payload.Event);
        if (payload.Comment is not null && WriteBackTemplate.HoldsSecret(payload.Comment))
        {
            // Final: the text will not change, so it is never tried. The comment is kept out of the outbox and the history.
            var refused = payload with { Comment = null };
            if (outbox.TryAdd(new OutboxItem(key, refused.ToJson(), payload.Time, Delivered: true, DeliveredAt: payload.Time, LastError: SecretRefusal)))
            {
                Audit(number, $"Write-back for \"{payload.Event}\" to {externalId}: {SecretRefusal}", null);
                return new WriteBackStageResult(WriteBackStage.Refused, SecretRefusal, number, payload.Event);
            }

            return none;
        }

        if (payload.Preview)
        {
            if (!outbox.TryAdd(new OutboxItem(key, payload.ToJson(), payload.Time, Delivered: true, DeliveredAt: payload.Time)))
            {
                return none;
            }

            Audit(number, $"Write-back preview for \"{payload.Event}\": would write to {externalId}: {payload.Parts()}. Nothing was sent.", payload.Comment);
            return new WriteBackStageResult(WriteBackStage.Previewed, null, number, payload.Event);
        }

        return outbox.TryAdd(new OutboxItem(key, payload.ToJson(), payload.Time))
            ? new WriteBackStageResult(WriteBackStage.Queued, null, number, payload.Event)
            : none;
    }

    /// <summary>Applies every pending write, oldest first. A failed one stays pending and holds the later ones back, in order.</summary>
    public async Task<int> FlushAsync(CancellationToken ct)
    {
        await _flush.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var written = 0;
            var failures = new List<string>();
            _failures = failures;
            foreach (var item in outbox.Pending())
            {
                if (WriteBackPayload.Parse(item.Payload) is not { } payload)
                {
                    outbox.MarkDelivered(item.IdempotencyKey, _clock.GetUtcNow(), null);
                    continue;
                }

                // An event of the event log gets one try per call and LogDrivenMaxAttempts tries in all; it never holds back the others.
                var capped = payload.FromEventLog;
                if (capped && item.Attempts >= LogDrivenMaxAttempts)
                {
                    continue;
                }

                var succeeded = false;
                for (var round = 0; ; round++)
                {
                    // Read again before every try: write-back that was switched off or to preview sends nothing more.
                    SyncWriteBackConfig settings;
                    try
                    {
                        settings = config();
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        return written;
                    }

                    if (!string.Equals(settings.For(TaskEventNames.Sources.Of(payload.ExternalId)).ModeFor(payload.Event), WriteBackModes.On, StringComparison.OrdinalIgnoreCase))
                    {
                        return written; // Kept for when it is on again.
                    }

                    var error = await ApplyAsync(payload, ct).ConfigureAwait(false);
                    if (error is null)
                    {
                        outbox.MarkDelivered(item.IdempotencyKey, _clock.GetUtcNow(), null);
                        written++;
                        succeeded = true;
                        break;
                    }

                    outbox.MarkFailed(item.IdempotencyKey, null, error);
                    if (capped)
                    {
                        var attempt = item.Attempts + 1;
                        failures.Add($"#{payload.TaskNumber} {payload.Event} to {payload.ExternalId}: {error} (try {attempt} of {LogDrivenMaxAttempts})");
                        Audit(payload.TaskNumber, attempt >= LogDrivenMaxAttempts
                            ? $"Write-back for \"{payload.Event}\" to {payload.ExternalId} failed {attempt} times and is given up: {error}"
                            : $"Write-back for \"{payload.Event}\" to {payload.ExternalId} failed (try {attempt} of {LogDrivenMaxAttempts}), tried again on the next tick: {error}", null);
                        break;
                    }

                    if (round >= _backoff.Count)
                    {
                        Audit(payload.TaskNumber, $"Write-back for \"{payload.Event}\" to {payload.ExternalId} failed after {round + 1} attempt(s) and stays pending: {error}", null);
                        break;
                    }

                    await _delay(_backoff[round], ct).ConfigureAwait(false);
                }

                if (!succeeded && !capped)
                {
                    break;
                }
            }

            return written;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return 0;
        }
        finally
        {
            _flush.Release();
        }
    }

    /// <summary>Null when the write went through, else the short reason.</summary>
    private async Task<string?> ApplyAsync(WriteBackPayload payload, CancellationToken ct)
    {
        try
        {
            if (connector() is not { } tracker)
            {
                return NoConnector;
            }

            // Forward only (ADR 0135): an item already in the done state is not moved back to the started state.
            var past = config().PastStatesFor(payload.Event);
            var result = await tracker.ApplyAsync(
                new TrackerWriteBackAction(payload.ExternalId, payload.IdempotencyKey, payload.Event, payload.Comment, payload.Tag, payload.TargetState, payload.Close,
                    past.Count == 0 ? null : past, !payload.Unsigned), ct).ConfigureAwait(false);
            Audit(payload.TaskNumber,
                $"Write-back for \"{payload.Event}\" to {payload.ExternalId} ({tracker.Name}): {(result.Count == 0 ? "nothing to change" : string.Join("; ", result))}.",
                payload.Comment);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var text = SecretRedactor.Redact(ex.Message).Trim();
            return text.Length <= 500 ? text : text[..500];
        }
    }

    private void Audit(int number, string summary, string? detail)
    {
        try
        {
            audit?.Invoke(number, summary, detail);
        }
        catch (Exception)
        {
            // The history entry is a record; failing to write it must not undo or repeat the write.
        }
    }

    private static bool IsHttpLink(string? link) =>
        link is not null && !link.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
            && Uri.TryCreate(link, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            && string.IsNullOrEmpty(uri.UserInfo);

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}

/// <summary>Gives each event to every publisher in turn. One that throws does not stop the others.</summary>
public sealed class CompositeSyncPublisher(params ITaskSyncPublisher[] publishers) : ITaskSyncPublisher
{
    public async Task PublishAsync(TaskSyncEvent syncEvent, CancellationToken ct)
    {
        foreach (var publisher in publishers)
        {
            try
            {
                await publisher.PublishAsync(syncEvent, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One failing publisher must not keep the others from seeing the event; each keeps its own failure record.
            }
        }
    }

    public async Task FlushPendingAsync(CancellationToken ct)
    {
        foreach (var publisher in publishers)
        {
            try
            {
                await publisher.FlushPendingAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The pending events stay queued and the next flush tries them again.
            }
        }
    }
}

/// <summary>One line of the write-back log.</summary>
public sealed record WriteBackLogEntry(string Event, int TaskNumber, string ExternalId, string What, DateTimeOffset Time, string Result, int Attempts, string? Error);

/// <summary>Reads the last write-backs from their outbox. The comment text is not shown here; it is on the task's history.</summary>
public static class WriteBackLog
{
    public const string Sent = "sent";
    public const string Previewed = "preview";
    public const string Pending = "pending";
    public const string Failing = "failing";
    public const string Refused = "refused";
    public const string Skipped = "skipped";

    public static IReadOnlyList<WriteBackLogEntry> Last(SyncOutbox outbox, int limit = 20) =>
        outbox.All()
            .Select(Entry)
            .OfType<WriteBackLogEntry>()
            .OrderByDescending(e => e.Time)
            .Take(Math.Max(1, limit))
            .ToList();

    public static WriteBackLogEntry? Entry(OutboxItem item)
    {
        if (WriteBackPayload.Parse(item.Payload) is not { } payload)
        {
            return null;
        }

        var result = item.Delivered
            ? item.LastError is { } note ? note.StartsWith(TrackerWriteBackService.SkippedPrefix, StringComparison.Ordinal) ? Skipped : Refused : payload.Preview ? Previewed : Sent
            : item.Attempts > 0 ? Failing : Pending;
        return new WriteBackLogEntry(payload.Event, payload.TaskNumber, payload.ExternalId, payload.Parts(),
            item.DeliveredAt ?? item.CreatedAt, result, item.Attempts, item.LastError);
    }

    public static string Format(IReadOnlyList<WriteBackLogEntry> entries)
    {
        if (entries.Count == 0)
        {
            return "No write-backs yet.";
        }

        var lines = new List<string> { "TIME (UTC)           EVENT         TASK   ITEM        RESULT   WHAT" };
        foreach (var e in entries)
        {
            var line = string.Create(CultureInfo.InvariantCulture,
                $"{e.Time.UtcDateTime:yyyy-MM-dd HH:mm:ss}  {e.Event,-12}  #{e.TaskNumber,-5} {e.ExternalId,-11} {e.Result,-8} {e.What}");
            if (e.Result is Failing or Refused or Skipped && !string.IsNullOrWhiteSpace(e.Error))
            {
                line += " (" + e.Error.ReplaceLineEndings(" ") + ")";
            }

            lines.Add(line);
        }

        return string.Join(Environment.NewLine, lines);
    }
}
