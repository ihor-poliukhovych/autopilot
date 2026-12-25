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
/// </summary>
public sealed record SourceClaimState(DateTimeOffset? Until = null, bool Lost = false, bool Queued = false, string? Cursor = null);

/// <summary>The claim states of a project's source tasks, by source id, in <c>source-claims.json</c> of its workspace folder.</summary>
public sealed class SourceClaimStore(string path)
{
    private static readonly Lock Gate = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static SourceClaimStore For(Workspace.Workspace workspace, string projectKey) =>
        new(Path.Combine(workspace.ProjectFolder(projectKey), "source-claims.json"));

    public SourceClaimState Get(string id)
    {
        lock (Gate)
        {
            return Read().GetValueOrDefault(id) ?? new SourceClaimState();
        }
    }

    public void Update(string id, Func<SourceClaimState, SourceClaimState> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (Gate)
        {
            var all = Read();
            all[id] = change(all.GetValueOrDefault(id) ?? new SourceClaimState());
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(all, Json));
            File.Move(temp, path, overwrite: true);
        }
    }

    /// <summary>Claims (or renews) and remembers until when the lease holds. The lease is counted from before the call, so it is never too long.</summary>
    public async Task<ClaimResult> ClaimAsync(HttpTaskSourceClient client, string id, TimeProvider clock, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(clock);
        var start = clock.GetUtcNow();
        var result = await client.ClaimAsync(id, ct).ConfigureAwait(false);
        if (result.Won)
        {
            Update(id, s => s with { Until = start.AddSeconds(client.LeaseSeconds) });
        }

        return result;
    }

    private Dictionary<string, SourceClaimState> Read()
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, SourceClaimState>>(File.ReadAllText(path), Json) ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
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
            if (task.Closed && store.Get(id).Lost)
            {
                return false;
            }

            if (SourceTaskCreator.ActiveFor(tasks) is not { } http)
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
        var item = task.Number.ToString(CultureInfo.InvariantCulture);
        var queued = new PoolService(tasks.Workspace, tasks.ProjectKey).List().Any(e => e.WorkItemId == item);
        store.Update(id, s => s with { Until = null, Lost = true, Queued = queued || s.Queued });
        tasks.Close(task.Number, "autopilot", reason);
        tasks.AppendHistory(task.Number, LocalTaskService.HistoryKind.Closed, reason, "Work on the task stopped. The branch is left in place.");
    }
}
