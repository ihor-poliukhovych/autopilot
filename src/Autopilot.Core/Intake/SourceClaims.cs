using System.Globalization;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Pool;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Intake;

/// <summary>
/// What this machine knows about its claim on one task of the HTTP source. <see cref="Until"/> is when the lease of the last
/// confirmed claim runs out by this machine's clock; <see cref="Lost"/> is set when the claim keeper closed the local task
/// (another runner holds it, or a person took it back); <see cref="Queued"/> says the task was in the pool then;
/// <see cref="Cursor"/> is the last comment of the source that was taken or deliberately skipped.
/// <see cref="Claimed"/> is set while a claim of this machine was not given back or lost; <see cref="ReleaseDue"/> when a person
/// closed the task here and the claim is still to be given back; <see cref="Released"/> once that call is in the outbox, so no
/// later delivery claims the task again. <see cref="Asked"/> is set when the source got the question (the needs-human event):
/// only then is a later comment an answer. <see cref="SourceTitle"/> and <see cref="SourceBody"/> are the source's part of the
/// local copy as it was last applied, and <see cref="Tried"/> is when a renewal was last tried.
/// </summary>
public sealed record SourceClaimState(DateTimeOffset? Until = null, bool Lost = false, bool Queued = false, string? Cursor = null,
    bool Claimed = false, bool ReleaseDue = false, bool Released = false, bool Asked = false, string? SourceTitle = null,
    string? SourceBody = null, DateTimeOffset? Tried = null, string? LinkHintHost = null);

/// <summary>The claim file of a project is there but cannot be read. The source is stopped until a person repairs or deletes it.</summary>
public sealed class SourceClaimsUnreadableException(string path, Exception? inner = null)
    : IntakeReadException($"The claim file of the task source cannot be read: {path}. Nothing is claimed or released until it is repaired; deleting it forgets which claims are held and which tasks were lost.")
{
    public Exception? Cause { get; } = inner;
}

/// <summary>A claim answered 200, but its <c>leaseUntil</c> cannot be read or has already passed by this machine's clock.</summary>
public sealed class LeaseNotConfirmedException(string message) : IntakeReadException(message);

/// <summary>The claim states of a project's source tasks, by source id, in <c>source-claims.json</c> of its workspace folder.</summary>
public sealed class SourceClaimStore(string path)
{
    private static readonly Lock Gate = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static SourceClaimStore For(Workspace.Workspace workspace, string projectKey) =>
        new(Path.Combine(workspace.ProjectFolder(projectKey), "source-claims.json"));

    /// <summary>
    /// Called on every close of a task. A close by a person (not the merge into a release, not a lost claim) of a task of the
    /// source ends what the source may do to it here: it is no longer "lost", so it is never opened again. Its claim is
    /// given back with the next delivery only when the task never published anything; with a published branch or a pull request
    /// the claim is kept, so the source does not offer finished work again, and a later merge or release is still sent. A claim file that cannot be read does not stop the close.
    /// </summary>
    internal static void ClosedByPerson(Workspace.Workspace workspace, string projectKey, int number, string? externalId, string? reason)
    {
        if (HttpEventRelay.SourceIdOf(externalId) is not { } id
            || reason is Sync.TaskEventNames.CloseReasons.Released or SourceClaimGuard.LostReason or SourceClaimGuard.WithdrawnReason)
        {
            return;
        }

        try
        {
            var store = For(workspace, projectKey);
            var state = store.Get(id);
            if (state.Lost || state.Claimed)
            {
                var published = HasPublished(workspace, projectKey, number);
                store.Update(id, s => s with { Lost = false, Queued = false, ReleaseDue = !published && s.Claimed });
            }
        }
        catch (SourceClaimsUnreadableException)
        {
            // The source is stopped until the file is repaired; it says so itself.
        }
    }

    private static bool HasPublished(Workspace.Workspace workspace, string projectKey, int number) =>
        new Runs.RunStore(workspace, projectKey).List(number.ToString(CultureInfo.InvariantCulture))
            .Any(r => r.PullRequest is not null || string.Equals(r.Outcome, nameof(Pipeline.ImplementOutcome.Published), StringComparison.OrdinalIgnoreCase))
        || Sync.TaskEventLog.For(workspace, projectKey).Since(DateTimeOffset.MinValue).Any(e => e.TaskNumber == number
            && e.Event is Sync.TaskEventNames.PullRequest or Sync.TaskEventNames.Merged or Sync.TaskEventNames.Released);

    public SourceClaimState Get(string id) => All().GetValueOrDefault(id) ?? new SourceClaimState();

    /// <summary>Every stored state by source id.</summary>
    public IReadOnlyDictionary<string, SourceClaimState> All() => File.Exists(path) ? Locked(Read) : [];

    public void Update(string id, Func<SourceClaimState, SourceClaimState> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        Locked(() =>
        {
            var all = Read();
            all[id] = change(all.GetValueOrDefault(id) ?? new SourceClaimState());
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(all, Json));
            File.Move(temp, path, overwrite: true);
            return all;
        });
    }

    // Two programs write the file (a pool, the schedule, a command), so the read and the write happen under a lock file.
    private T Locked<T>(Func<T> work)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var held = OpenLock();
            return work();
        }
    }

    private FileStream OpenLock()
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (waited.Elapsed < LockWait)
            {
                Thread.Sleep(20);
            }
            catch (IOException ex)
            {
                throw new SourceClaimsUnreadableException(path, ex);
            }
        }
    }

    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Claims (or renews) and remembers until when the lease holds: the earlier of what was asked for, counted by this machine's
    /// clock from before the call, and the <c>leaseUntil</c> the source granted. A grant that cannot be read or has passed by
    /// this machine's clock confirms nothing and throws <see cref="LeaseNotConfirmedException"/>.
    /// </summary>
    public async Task<ClaimResult> ClaimAsync(HttpTaskSourceClient client, string id, TimeProvider clock, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(clock);
        var start = clock.GetUtcNow();
        var result = await client.ClaimAsync(id, ct).ConfigureAwait(false);
        if (!result.Won)
        {
            return result;
        }

        var asked = start.AddSeconds(client.LeaseSeconds);
        DateTimeOffset? granted = DateTimeOffset.TryParse(result.LeaseUntil, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var until) ? until : null;
        if (granted is null || granted <= clock.GetUtcNow())
        {
            // The source says it holds the claim for us, so it is still ours to give back; it is no lease to work under.
            Update(id, s => s with { Until = null, Claimed = true, ReleaseDue = false, Released = false });
            throw new LeaseNotConfirmedException(granted is null
                ? "The task source granted a claim without a leaseUntil that can be read."
                : $"The task source granted a claim whose leaseUntil {granted:O} has already passed by this machine's clock.");
        }

        var end = granted.Value;
        Update(id, s => s with { Until = end < asked ? end : asked, Claimed = true, ReleaseDue = false, Released = false });
        return result;
    }

    private Dictionary<string, SourceClaimState> Read()
    {
        try
        {
            if (!File.Exists(path))
            {
                return [];
            }

            return JsonSerializer.Deserialize<Dictionary<string, SourceClaimState>>(File.ReadAllText(path), Json) is { } all && !all.Values.Contains(null!)
                ? all
                : throw new SourceClaimsUnreadableException(path);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new SourceClaimsUnreadableException(path, ex);
        }
    }
}

/// <summary>
/// Asked before each step of a task and right before its work leaves this machine (ADR 0261). Only a 409 or
/// <c>withdrawn</c> is a lost claim: the local task is then closed and its branch stays. When the source cannot confirm the
/// claim, the work goes on while the lease of the last confirmed claim holds by this machine's clock; after that it waits.
/// </summary>
public sealed class SourceClaimGuard(LocalTaskService tasks, Func<HttpIntakeConfig, HttpTaskSourceClient>? clients = null,
    TimeProvider? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    public const string LostReason = "The claim on this task in the task source is lost.";
    public const string WithdrawnReason = "A person took this task back in the task source.";

    /// <summary>How long to wait before the source is asked again for a claim it could not confirm.</summary>
    public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(15);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>
    /// True when the work on the task may go on: it did not come from the source, the claim is confirmed, or the lease still
    /// holds. False when the claim is lost, or (with <paramref name="wait"/> off) when it cannot be confirmed now.
    /// </summary>
    public async Task<bool> ConfirmAsync(string workItemId, Action<string>? say, bool wait, CancellationToken ct)
    {
        if (!LocalTaskService.TryParseNumber(workItemId, out var number) || tasks.Get(number) is not { } task
            || HttpEventRelay.SourceIdOf(task.ExternalId) is not { } id)
        {
            return true;
        }

        var store = SourceClaimStore.For(tasks.Workspace, tasks.ProjectKey);
        var said = false;
        while (true)
        {
            SourceClaimState state;
            try
            {
                state = store.Get(id);
            }
            catch (SourceClaimsUnreadableException ex)
            {
                say?.Invoke($"{workItemId}: {ex.Message}");
                return false;
            }

            if (task.Closed && state.Lost)
            {
                return false;
            }

            if (!SourceTaskCreator.TryRead(tasks, out var http))
            {
                say?.Invoke($"{workItemId}: the task came from the task source and the project's settings cannot be read, so the claim cannot be confirmed.");
                return false;
            }

            if (http is null)
            {
                return true; // The person switched the source off: the task is theirs now.
            }

            string problem;
            try
            {
                var client = (clients ?? HttpTaskSourceClient.Create)(http);
                if (await IsWithdrawnAsync(client, id, ct).ConfigureAwait(false))
                {
                    Lose(tasks, store, task, id, WithdrawnReason);
                    return false;
                }

                if ((await store.ClaimAsync(client, id, _clock, ct).ConfigureAwait(false)).Won)
                {
                    return true;
                }

                Lose(tasks, store, task, id, LostReason);
                return false;
            }
            catch (Exception ex) when (ex is IntakeReadException or InvalidOperationException or HttpRequestException or JsonException
                or OperationCanceledException && !ct.IsCancellationRequested)
            {
                problem = ex.Message;
            }

            if (store.Get(id).Until is { } until && until > _clock.GetUtcNow())
            {
                return true; // Still ours: the lease has not run out.
            }

            if (!wait)
            {
                say?.Invoke($"{workItemId}: the claim in the task source cannot be confirmed: {problem}");
                return false;
            }

            if (!said)
            {
                said = true;
                say?.Invoke($"{workItemId}: the claim in the task source cannot be confirmed and its lease has run out; waiting. {problem}");
            }

            await (delay ?? ((span, token) => Task.Delay(span, _clock, token)))(RetryEvery, ct).ConfigureAwait(false);
            task = tasks.Get(number) ?? task;
        }
    }

    private static async Task<bool> IsWithdrawnAsync(HttpTaskSourceClient client, string id, CancellationToken ct)
    {
        var claimed = await client.ListClaimedAsync(null, ct).ConfigureAwait(false);
        return claimed.Any(c => c.Withdrawn && string.Equals(c.Id?.Trim(), id, StringComparison.Ordinal));
    }

    /// <summary>Closes the local copy of a task whose claim is gone and remembers it, so that a later claim opens it again.</summary>
    internal static void Lose(LocalTaskService tasks, SourceClaimStore store, LocalTask task, string id, string reason)
    {
        if (tasks.Get(task.Number) is not { Closed: false })
        {
            store.Update(id, s => s with { Until = null, Claimed = false }); // A person closed it first: it stays closed.
            return;
        }

        var item = task.Number.ToString(CultureInfo.InvariantCulture);
        var queued = new PoolService(tasks.Workspace, tasks.ProjectKey).List().Any(e => e.WorkItemId == item);
        store.Update(id, s => s with { Until = null, Claimed = false, Lost = true, Queued = queued || s.Queued });
        tasks.Close(task.Number, "autopilot", reason);
        tasks.AppendHistory(task.Number, LocalTaskService.HistoryKind.Closed, reason, "Work on the task stopped. The branch is left in place.");
    }
}
