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
/// Nothing waits for the tracker: the task list and the task's step panel use the cached answer and start a read in the background when
/// the cached one is old. Only the first read of an address is awaited by the step panel, for at most <see cref="Wait"/>; after that the
/// panel answers <see cref="Checking"/> until the background read ends. A tracker that cannot be read is asked again after <see cref="Fresh"/>.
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

    /// <summary>Not the tracker's word: the first read has not ended yet, so the status is not known so far.</summary>
    public const string Checking = "checking";

    /// <summary>How long an answer of the tracker is used before it is read again.</summary>
    public static readonly TimeSpan Fresh = TimeSpan.FromSeconds(60);

    /// <summary>How long the step panel waits for the first read of an address (#518).</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(1);

    /// <summary>How long after a run ended its pull request is taken as open while the tracker has not answered yet.</summary>
    private static readonly TimeSpan JustPublished = TimeSpan.FromMinutes(2);

    /// <summary>How long a background read may take; nothing waits for it.</summary>
    private static readonly TimeSpan ReadLimit = TimeSpan.FromMinutes(2);

    /// <summary><see cref="Known"/>: the answer before this read, served while it runs. <see cref="First"/>: the address was never read before.</summary>
    private sealed record Entry(DateTimeOffset At, Task<string?> Status, string? Known, bool First);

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

        var status = Read(scope, reader, config, item.LastRun!.PullRequest!).Status;
        return status.IsCompletedSuccessfully ? Apply(scope, item, status.Result) : item;
    }

    /// <summary>
    /// The status of the run's draft pull request as far as it is known, without holding the caller for more than <see cref="Wait"/>;
    /// an old answer is served while a new one is read. <see cref="Checking"/> before the first answer, null when it is unknown.
    /// </summary>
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

        var entry = Read(scope, reader, config, url);
        var left = entry.At + Wait - scope.Options.Clock.GetUtcNow();
        if (entry.First && !entry.Status.IsCompleted && left > TimeSpan.Zero)
        {
            await Task.WhenAny(entry.Status, Task.Delay(left, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }

        var status = entry.Status.IsCompleted ? entry.Status.Result : entry.Known ?? Checking;
        // A pull request the run published a moment ago is open: nothing has had the time to merge it, so it is not "checking".
        if (status == Checking && scope.Options.Clock.GetUtcNow() - run.FinishedAt < JustPublished && Waits(run))
        {
            status = Active;
        }

        if (status == Completed && Waits(run))
        {
            Record(scope, run);
        }

        return status;
    }

    private static Entry Read(ProjectScope scope, IDraftPullRequestReader reader, AutopilotConfig config, string url)
    {
        var key = scope.Project.Key + "\n" + url;
        var now = scope.Options.Clock.GetUtcNow();
        // Task.Run: a reader may block before its first await (opening the module, signing in), and that must not hold the request either.
        Task<string?> Start() => Task.Run(() => ReadAsync(reader, config, scope.Project.RepositoryFolder, url));
        return Cache.AddOrUpdate(key,
            _ => new Entry(now, Start(), null, First: true),
            (_, old) => old.Status.IsCompleted && now - old.At >= Fresh && old.Status.Result != Completed
                ? new Entry(now, Start(), old.Status.Result, First: false)
                : old);
    }

    private static async Task<string?> ReadAsync(IDraftPullRequestReader reader, AutopilotConfig config, string folder, string url)
    {
        try
        {
            using var timeout = new CancellationTokenSource(ReadLimit);
            // WaitAsync as well: a reader that does not watch the token must not keep the entry running for ever.
            return (await reader.StatusAsync(config, folder, url, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false))?.Trim().ToLowerInvariant();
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

        return scope.Runs.Get(run.Id)?.HumanDecidedAt ?? scope.Options.Clock.GetUtcNow();
    }
}
