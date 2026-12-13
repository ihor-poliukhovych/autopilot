using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Autopilot.Core.Tasks;
using Microsoft.Data.Sqlite;

namespace Autopilot.Core.Sync;

/// <summary>
/// The names of the task lifecycle events (ADR 0110, section 1). The first seven are the names of ADR 0033 and do not
/// change. An automation reaches an event by its kind, <c>task-&lt;name&gt;</c> (<see cref="KindOf"/>).
/// </summary>
public static class TaskEventNames
{
    public const string Imported = "imported";
    public const string Triaged = "triaged";
    public const string Queued = "queued";
    public const string Started = "started";
    public const string PullRequest = "pull-request";
    public const string NeedsHuman = "needs-human";
    public const string Merged = "merged";
    public const string Done = "done";
    public const string Failed = "failed";
    public const string Parked = "parked";
    public const string Released = "released";
    public const string Closed = "closed";

    /// <summary>A task got a label. Recorded from the label history; the label is the detail.</summary>
    public const string Labelled = "labelled";

    /// <summary>An implementer step of a task ended without success. Kept at step level for the automation kind <c>task-run-failed</c>.</summary>
    public const string RunFailed = "run-failed";

    /// <summary>The review of a task ended (passed or stopped): its rounds and the outcome of each finding (ADR 0154). Not a lifecycle event: no automation kind is built on it.</summary>
    public const string ReviewOutcomes = "review-outcomes";

    /// <summary>A pool run finished: the one project event without a task.</summary>
    public const string PoolRunFinished = "pool-run-finished";

    /// <summary>The twelve lifecycle events of ADR 0110 section 1, in flow order.</summary>
    public static IReadOnlyList<string> Lifecycle { get; } =
        [Imported, Triaged, Queued, Started, PullRequest, NeedsHuman, Merged, Done, Failed, Parked, Released, Closed];

    /// <summary>Every name the log can hold.</summary>
    public static IReadOnlyList<string> All { get; } = [.. Lifecycle, Labelled, RunFailed, ReviewOutcomes, PoolRunFinished];

    /// <summary>The automation kind of an event: <c>task-released</c>; the project event keeps its own name.</summary>
    public static string KindOf(string name) => name == PoolRunFinished ? name : "task-" + name;

    /// <summary>The event name of an automation kind, or null for a kind that is not an event.</summary>
    public static string? NameOf(string kind) =>
        All.FirstOrDefault(n => string.Equals(KindOf(n), kind, StringComparison.Ordinal));

    /// <summary>The reasons of a <see cref="Closed"/> event.</summary>
    public static class CloseReasons
    {
        public const string Released = "released";
        public const string ByPerson = "by-person";
        public const string Split = "split";
        public const string Duplicate = "duplicate";
    }

    /// <summary>The sources of a task (the <c>source</c> field and filter).</summary>
    public static class Sources
    {
        public const string GitHub = "github";
        public const string AzureDevOps = "azure-devops";
        public const string Local = "local";

        /// <summary>The source read from an external id: <c>github:o/r#5</c> is github, no id is local, a bare number or an ado prefix is azure-devops, any other prefix is that word.</summary>
        public static string Of(string? externalId)
        {
            if (string.IsNullOrWhiteSpace(externalId))
            {
                return Local;
            }

            var colon = externalId.IndexOf(':', StringComparison.Ordinal);
            var prefix = colon > 0 ? externalId[..colon].ToLowerInvariant() : string.Empty;
            return prefix switch
            {
                "github" => GitHub,
                "ado" or "azdo" or "azure-devops" or "azuredevops" => AzureDevOps,
                "" when externalId.All(char.IsAsciiDigit) => AzureDevOps,
                "" => Local,
                _ => prefix,
            };
        }
    }
}

/// <summary>
/// One lifecycle event as it is stored once in the project's event log (ADR 0110). The common part is in every event; the
/// rest is filled only for the events that have it, and left out of the JSON otherwise. This JSON is the contract that the
/// prompt automations, and later the write-back (#898) and the release check (#900), read.
/// </summary>
public sealed record TaskEvent
{
    /// <summary>The idempotency key: a hash of project, task, event and the event's own identity. It is also the file name in the log.</summary>
    public string Id { get; init; } = string.Empty;

    public string Event { get; init; } = string.Empty;

    public DateTimeOffset At { get; init; }

    public string Project { get; init; } = string.Empty;

    /// <summary>Null for the project events (<c>pool-run-finished</c>).</summary>
    public int? TaskNumber { get; init; }

    public string? Title { get; init; }

    /// <summary><c>github</c>, <c>azure-devops</c> or <c>local</c> (see <see cref="TaskEventNames.Sources.Of"/>).</summary>
    public string? Source { get; init; }

    /// <summary>The external id of the task, empty for a local task.</summary>
    public string? ExternalId { get; init; }

    public IReadOnlyList<string> Labels { get; init; } = [];

    /// <summary><c>triaged</c>: the verdict, such as <c>agent-ready</c> or <c>needs-human</c>.</summary>
    public string? Verdict { get; init; }

    /// <summary><c>triaged</c>: the risk, such as <c>low</c>.</summary>
    public string? Risk { get; init; }

    /// <summary><c>triaged</c>: how the task was understood (ADR 0137).</summary>
    public string? Understanding { get; init; }

    /// <summary><c>triaged</c>: triage's detailed description of a badly described item (ADR 0156).</summary>
    public TriageDetail? DetailedDescription { get; init; }

    /// <summary><c>triaged</c>: the planned steps (ADR 0137).</summary>
    public IReadOnlyList<string>? Plan { get; init; }

    /// <summary><c>triaged</c>: the acceptance criteria (ADR 0137).</summary>
    public IReadOnlyList<string>? Acceptance { get; init; }

    /// <summary><c>triaged</c>, needs-human: the options of the question, only when there are two or more.</summary>
    public IReadOnlyList<string>? Options { get; init; }

    /// <summary><c>triaged</c>, needs-human: the recommended option, 1-based as in <c>TriageResult.Recommended</c>.</summary>
    public int? Recommended { get; init; }

    /// <summary><c>queued</c>: <c>person</c>, <c>master</c> or <c>auto-queue</c>, when known.</summary>
    public string? By { get; init; }

    /// <summary><c>started</c>, <c>pull-request</c>, <c>merged</c>, <c>done</c>, <c>released</c>: the task's branch.</summary>
    public string? Branch { get; init; }

    /// <summary><c>pull-request</c>, <c>merged</c>: the task pull request. <c>released</c>: the final pull request into the base branch, when known.</summary>
    public string? PullRequest { get; init; }

    /// <summary><c>released</c>: the merged pull request that was the evidence, when the task was found through it (ADR 0121) and not through its branch.</summary>
    public string? MergedPullRequest { get; init; }

    /// <summary><c>merged</c>, <c>done</c>, <c>released</c>: the commit.</summary>
    public string? Commit { get; init; }

    /// <summary><c>released</c>: the base branch the work reached.</summary>
    public string? BaseBranch { get; init; }

    /// <summary><c>merged</c>, <c>done</c>: the pool's integration branch.</summary>
    public string? IntegrationBranch { get; init; }

    /// <summary><c>released</c>: what was done, in the implementer's words, when the task's run kept it.</summary>
    public string? Summary { get; init; }

    /// <summary><c>released</c>: how to check the change (the tests that prove it), when the run kept them.</summary>
    public IReadOnlyList<string>? Testing { get; init; }

    /// <summary><c>released</c>: the review findings still open when the review loop stopped without an approval; the final comment then says the work is not complete.</summary>
    public IReadOnlyList<string>? Remaining { get; init; }

    /// <summary><c>released</c>: why the review loop stopped without an approval (a cap, a timeout, an unavailable integration), when it said.</summary>
    public string? StopReason { get; init; }

    /// <summary><c>released</c>: true when no review round ran (the reviewer was unavailable or timed out); <see cref="StopReason"/> then says why.</summary>
    public bool? ReviewNotRun { get; init; }

    /// <summary><c>released</c>: the files the released commit changed, when they could be read.</summary>
    public IReadOnlyList<string>? Files { get; init; }

    /// <summary><c>needs-human</c>, <c>failed</c>, <c>parked</c>, <c>closed</c>: why. For <c>closed</c> one of <see cref="TaskEventNames.CloseReasons"/>.</summary>
    public string? Reason { get; init; }

    /// <summary><c>labelled</c>: the label that was added.</summary>
    public string? Label { get; init; }

    /// <summary><c>pool-run-finished</c>: the end state and counts. <c>run-failed</c>: the first line of the failure.</summary>
    public string? Result { get; init; }

    /// <summary><c>review-outcomes</c>: the review rounds the task took (each fix round and re-review counts).</summary>
    public int? ReviewRounds { get; init; }

    /// <summary><c>review-outcomes</c>: true when the last review verdict was approve, false when the task stopped without it.</summary>
    public bool? ReviewPassed { get; init; }

    /// <summary><c>review-outcomes</c>: each blocking finding with the round it was raised in and its outcome.</summary>
    public IReadOnlyList<Review.FindingOutcomeRecord>? ReviewFindings { get; init; }

    /// <summary><c>review-outcomes</c>: how many remarks were dismissed as not important (non-blocking notes, findings code dropped).</summary>
    public int? ReviewDismissed { get; init; }
}

/// <summary>
/// The per-project record of task lifecycle events (ADR 0110). It is the file outbox of ADR 0033 (<see cref="SyncOutbox"/>),
/// a second folder of the same store beside the delivery queue of <c>sync.onChange</c>, so an event is written once per
/// idempotency key, also after a restart, and a second call with the same identity records nothing. Writing never throws: an
/// unwritable log must not stop the change that caused the event.
/// <para>
/// Who is told is not decided here. A prompt automation marks an event handled by its once-only key <c>event:&lt;id&gt;</c> in
/// the schedule store, so each automation handles an event once and none blocks another.
/// </para>
/// </summary>
public sealed class TaskEventLog(Workspace.Workspace workspace, string projectKey, TimeProvider? clock = null)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The folder of the log: <c>task-events</c> in the project's folder of the workspace.</summary>
    public static string FolderOf(Workspace.Workspace workspace, string projectKey) => Path.Combine(workspace.ProjectFolder(projectKey), "task-events");

    public static TaskEventLog For(Workspace.Workspace workspace, string projectKey) => new(workspace, projectKey);

    public string Folder => FolderOf(workspace, projectKey);

    /// <summary>The idempotency key of an event: project, task, event and the event's identity (ADR 0110, section 1).</summary>
    public static string KeyOf(string projectKey, int? taskNumber, string name, string? identity)
    {
        var text = string.Join('|', projectKey, taskNumber?.ToString(CultureInfo.InvariantCulture) ?? string.Empty, name, identity ?? string.Empty);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    /// <summary>
    /// Records an event for a task of this project, once per key. The common part (title, source, external id, labels) is read from
    /// the task; <paramref name="fill"/> adds the extra payload. Returns true when the event was new. A task that does not exist in the
    /// workspace (a tracker item the pool knows by its tracker id) records nothing.
    /// </summary>
    public bool Record(string name, int taskNumber, string? identity, Func<TaskEvent, TaskEvent>? fill = null, DateTimeOffset? at = null)
    {
        try
        {
            if (new LocalTaskService(workspace, projectKey).Get(taskNumber) is not { } task)
            {
                return false;
            }

            var evt = new TaskEvent
            {
                Event = name,
                Project = projectKey,
                TaskNumber = taskNumber,
                Title = task.Title,
                Source = TaskEventNames.Sources.Of(task.ExternalId),
                ExternalId = task.ExternalId ?? string.Empty,
                Labels = task.Labels,
            };
            return Write(fill is null ? evt : fill(evt), identity, at);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or Workspace.WorkspaceException or JsonException)
        {
            return false;
        }
    }

    /// <summary>Records a project event that has no task (<c>pool-run-finished</c>), once per key.</summary>
    public bool RecordProject(string name, string? identity, Func<TaskEvent, TaskEvent>? fill = null, DateTimeOffset? at = null)
    {
        try
        {
            var evt = new TaskEvent { Event = name, Project = projectKey };
            return Write(fill is null ? evt : fill(evt), identity, at);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private bool Write(TaskEvent evt, string? identity, DateTimeOffset? at)
    {
        var key = KeyOf(projectKey, evt.TaskNumber, evt.Event, identity);
        var when = at ?? _clock.GetUtcNow();
        evt = evt with { Id = key, At = when };
        return new SyncOutbox(Folder).TryAdd(new OutboxItem(key, JsonSerializer.Serialize(evt, Json), when));
    }

    /// <summary>The events that happened at or after <paramref name="since"/>, oldest first. A file that cannot be read is skipped.</summary>
    public IReadOnlyList<TaskEvent> Since(DateTimeOffset since)
    {
        var events = new List<TaskEvent>();
        foreach (var item in new SyncOutbox(Folder).All())
        {
            try
            {
                if (JsonSerializer.Deserialize<TaskEvent>(item.Payload, Json) is { Id.Length: > 0 } evt && evt.At >= since)
                {
                    events.Add(evt);
                }
            }
            catch (JsonException)
            {
                // A record that cannot be read is skipped, as the outbox does.
            }
        }

        return [.. events.OrderBy(e => e.At).ThenBy(e => e.Id, StringComparer.Ordinal)];
    }

    /// <summary>All events of one task, oldest first.</summary>
    public IReadOnlyList<TaskEvent> OfTask(int taskNumber) => [.. Since(DateTimeOffset.MinValue).Where(e => e.TaskNumber == taskNumber)];
}

/// <summary>
/// Records the pool's seven events (ADR 0033: queued, started, pull-request, needs-human, merged, done, failed) in the event log, for
/// every task the workspace knows, with or without an external id. It is one more publisher beside <c>sync.onChange</c> and the write-back.
/// </summary>
public sealed class TaskEventPublisher(TaskEventLog log, Func<string, string?>? runFolder = null) : ITaskSyncPublisher
{
    public Task PublishAsync(TaskSyncEvent syncEvent, CancellationToken ct)
    {
        if (Config.SyncEvents.All.Contains(syncEvent.Event, StringComparer.OrdinalIgnoreCase)
            && int.TryParse(syncEvent.TaskId, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            var name = syncEvent.Event.ToLowerInvariant();
            var identity = string.Join('|', syncEvent.State, syncEvent.Branch, syncEvent.PullRequest, syncEvent.Reason);
            log.Record(name, number, identity, e => e with
            {
                Branch = syncEvent.Branch,
                PullRequest = syncEvent.PullRequest,
                Reason = name is TaskEventNames.NeedsHuman or TaskEventNames.Failed ? syncEvent.Reason : null,
            });

            // A pool pass that ends a task's review one way or the other also records how the review came out (ADR 0154).
            if (name is TaskEventNames.Done or TaskEventNames.NeedsHuman or TaskEventNames.Failed && runFolder?.Invoke(syncEvent.TaskId) is { } folder)
            {
                Review.ReviewOutcomeRecorder.Record(log, number, folder);
            }
        }

        return Task.CompletedTask;
    }
}
