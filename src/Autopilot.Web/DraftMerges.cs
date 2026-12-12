using System.Collections.Concurrent;
using Autopilot.Core.Config;
using Autopilot.Core.Runs;
using Autopilot.Core.Sync;
using Autopilot.Core.Tasks;

namespace Autopilot.Web;

/// <summary>
/// Reads the status of a run's draft pull request on the tracker (#495). Only a tracker with pull request code handles it (Azure DevOps);
/// the command line project supplies it. The answer is the tracker's word: <see cref="DraftMerges.Active"/>, <see cref="DraftMerges.Completed"/>
/// or <see cref="DraftMerges.Abandoned"/>; null when the address is not one of this tracker's pull requests. Throws when the tracker cannot be read.
/// </summary>
public interface IDraftPullRequestReader
{
    bool Handles(AutopilotConfig config);

    Task<string?> StatusAsync(AutopilotConfig config, string repositoryFolder, string pullRequestUrl, CancellationToken ct);
}

/// <summary>
/// Notices that a person merged the draft pull request of a single-task run (one started with Start, no pool) on the tracker (#495).
/// <para>
/// Cost: one status read per waiting draft at most every <see cref="Fresh"/>, cached per address across requests. Only the last run of
/// a task that waits for a person (it published a draft, the gate passed, nobody decided yet) and stored a pull request address is read.
/// The task list never waits for the tracker: it uses the cached answer and starts a read in the background when the cached one is old;
/// the task's step panel waits for a fresh one. A tracker that cannot be read is asked again after <see cref="Fresh"/>.
/// </para>
/// <para>
/// A completed pull request is recorded as a person's merge on the run (the same record as the Merged button) and, when the workspace
/// has a copy of the task, as its <c>released</c> event with the merged pull request (ADR 0121); from then on the run reads as merged
/// without asking the tracker again. An abandoned one is only shown (the draft was closed without a merge); it records nothing.
/// </para>
/// </summary>
public static class DraftMerges
{
    public const string Active = "active";
    public const string Completed = "completed";
    public const string Abandoned = "abandoned";

    /// <summary>How long an answer of the tracker is used before it is read again.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromSeconds(60);

    private sealed record Entry(DateTimeOffset At, Task<string?> Status);

    private static readonly ConcurrentDictionary<string, Entry> Cache = new(StringComparer.Ordinal);

    /// <summary>For the tests: forget every cached answer.</summary>
    public static void Reset() => Cache.Clear();

    /// <summary>True when the run published a draft pull request that waits for a person and its address is known.</summary>
    public static bool Waits(RunRecord? run) =>
        run is { PullRequest: { Length: > 0 }, HumanDecision: null } && RunOutcomes.MadeDraft(run.Outcome, run.GateVerdict);

    /// <summary>
    /// The list entry with what the cache knows about its draft, without waiting for the tracker: a completed pull request is recorded
    /// and the entry's run reads as merged. An old or missing answer starts a read in the background for a later request.
    /// </summary>
    public static WorkItemListEntry Notice(ProjectScope scope, WorkItemListEntry item, AutopilotConfig? config = null)
    {
        if (!Waits(item.LastRun) || scope.Options.DraftPullRequests is not { } reader)
        {
            return item;
        }

        config ??= scope.Settings.Read().Config;
        if (!reader.Handles(config))
        {
            return item;
        }

        var status = StatusTask(scope, reader, config, item.LastRun!.PullRequest!);
        return status.IsCompletedSuccessfully ? Apply(scope, item, status.Result) : item;
    }

    /// <summary>The status of the run's draft pull request, read now when the cached answer is old; null when it is unknown.</summary>
    public static async Task<string?> StatusAsync(ProjectScope scope, RunRecord? run, CancellationToken ct)
    {
        if (run?.PullRequest is not { Length: > 0 } url || scope.Options.DraftPullRequests is not { } reader)
        {
            return null;
        }

        var config = scope.Settings.Read().Config;
        if (!reader.Handles(config))
        {
            return null;
        }

        if (run.HumanDecision == HumanDecision.Merged)
        {
            return Completed;
        }

        var status = await StatusTask(scope, reader, config, url).WaitAsync(ct).ConfigureAwait(false);
        if (status == Completed && Waits(run))
        {
            Record(scope, run);
        }

        return status;
    }

    private static Task<string?> StatusTask(ProjectScope scope, IDraftPullRequestReader reader, AutopilotConfig config, string url)
    {
        var key = scope.Project.Key + "\n" + url;
        var now = DateTimeOffset.UtcNow;
        var entry = Cache.AddOrUpdate(key,
            _ => new Entry(now, ReadAsync(reader, config, scope.Project.RepositoryFolder, url)),
            (_, old) => old.Status.IsCompleted && now - old.At >= Fresh && old.Status.Result != Completed
                ? new Entry(now, ReadAsync(reader, config, scope.Project.RepositoryFolder, url))
                : old);
        return entry.Status;
    }

    private static async Task<string?> ReadAsync(IDraftPullRequestReader reader, AutopilotConfig config, string folder, string url)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            return (await reader.StatusAsync(config, folder, url, timeout.Token).ConfigureAwait(false))?.Trim().ToLowerInvariant();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The tracker could not be read: nothing is known, and the next read waits for Fresh like any other.
            return null;
        }
    }

    private static WorkItemListEntry Apply(ProjectScope scope, WorkItemListEntry item, string? status)
    {
        if (status != Completed)
        {
            return item;
        }

        var run = item.LastRun!;
        var at = Record(scope, run);
        return item with { LastRun = run with { HumanDecision = HumanDecision.Merged, HumanDecidedAt = at } };
    }

    /// <summary>Records the merge a person made on the tracker: on the run, and as the task's released event when the workspace has the task.</summary>
    private static DateTimeOffset Record(ProjectScope scope, RunRecord run)
    {
        scope.Runs.RecordDecision(run.Id, HumanDecision.Merged);
        var service = scope.LocalTasks ?? new LocalTaskService(scope.Workspace, scope.Project.Key);
        // A tracker project keeps its items by their tracker id; the workspace copy, if any, names it as its external id.
        var tracker = scope.Project.TaskSource != Autopilot.Core.Workspace.ProjectRegistry.LocalSource;
        var number = tracker
            ? service.List(includeClosed: true).FirstOrDefault(t => string.Equals(t.ExternalId, run.WorkItemId, StringComparison.Ordinal))?.Number
            : int.TryParse(run.WorkItemId, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && service.Get(n) is not null ? n : null;
        if (number is { } taskNumber)
        {
            TaskEventLog.For(scope.Workspace, scope.Project.Key).Record(TaskEventNames.Released, taskNumber, run.PullRequest,
                e => e with { Branch = run.Branch, MergedPullRequest = run.PullRequest });
        }

        return scope.Runs.Get(run.Id)?.HumanDecidedAt ?? DateTimeOffset.UtcNow;
    }
}
