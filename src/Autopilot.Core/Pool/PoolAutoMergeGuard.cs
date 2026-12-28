using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.PullRequests;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pool;

/// <summary>
/// Keeps auto-merge bound to the commit it was decided for (ADR 0289). It looks at the pull requests of the own repository
/// that belong to a task whose auto-merge decision is on: a published address of the task or a branch of the task, never a
/// fork. When one has auto-merge on and its head is not the judged commit, or the decision names no judged commit, it
/// switches auto-merge off with <c>gh pr merge --disable-auto</c> and tells a person why (a task signal and a comment).
/// The decision is stored as off only when no such pull request is left with auto-merge on. A failed switch-off is
/// stored with the decision, said once per head commit, and tried again at the next look. A decision that changed since
/// this look read it (a publish) is neither acted on nor overwritten. A push that GitHub merges before the look is not
/// caught (see the ADR).
/// </summary>
public sealed class PoolAutoMergeGuard(
    LocalTaskService tasks, RunStore runs, PoolRunEventStore events, AutoMergeStore store, ITaskPullRequestSource pullRequests,
    string baseBranch, Func<string, CancellationToken, Task<string?>> disableAutoMerge, AutopilotConfig? naming = null)
{
    /// <summary>
    /// Looks before and after <paramref name="work"/>: the work may take long or fail, and it may push a new head to a
    /// published branch. A failed look never stops the work.
    /// </summary>
    public async Task RunAroundAsync(string runId, Func<DateTimeOffset> now, Func<CancellationToken, Task> work, CancellationToken ct)
    {
        await TryRunAsync(runId, now(), ct).ConfigureAwait(false);
        try
        {
            await work(ct).ConfigureAwait(false);
        }
        finally
        {
            await TryRunAsync(runId, now(), ct).ConfigureAwait(false);
        }
    }

    private async Task TryRunAsync(string runId, DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            await RunAsync(runId, now, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The next look tries again.
        }
    }

    /// <summary>The tasks whose auto-merge this look switched off.</summary>
    public async Task<IReadOnlyList<string>> RunAsync(string runId, DateTimeOffset now, CancellationToken ct = default)
    {
        // Read before the listing: a decision that differs later is newer than what the listing shows.
        var decisions = store.All().Where(d => d.Value.On).ToList();
        if (decisions.Count == 0)
        {
            return [];
        }

        var listing = await pullRequests.ListAsync(baseBranch, ct).ConfigureAwait(false);
        if (listing.Failure is not null)
        {
            return [];
        }

        var off = new List<string>();
        foreach (var (id, decision) in decisions)
        {
            var task = tasks.List().FirstOrDefault(t => t.Id == id);
            if (task is null || task.Closed)
            {
                continue;
            }

            var mine = PullRequestsOf(id, listing.PullRequests);
            var watched = mine.Where(pr => pr.IsOpen && pr.AutoMergeOn).ToList();
            if (watched.Count == 0)
            {
                // Only a failed switch-off needs an end of its own: a person or the next publish resolved it.
                if (decision.SwitchOffFailed && mine.Count > 0)
                {
                    store.Replace(id, decision, new AutoMergeDecision(false, $"auto-merge is no longer on for {string.Join(", ", mine.Select(pr => pr.Url))}", decision.JudgedCommit));
                }

                continue;
            }

            var switched = new List<string>();
            var failed = new List<string>();
            var kept = 0;
            foreach (var pr in watched)
            {
                var judged = decision.JudgedCommit;
                if (!string.IsNullOrEmpty(judged)
                    && (string.IsNullOrEmpty(pr.HeadSha) || string.Equals(pr.HeadSha, judged, StringComparison.OrdinalIgnoreCase)))
                {
                    kept++;
                    continue;
                }

                // Read again right before acting: a publish since the listing has decided again.
                if (store.Get(id) != decision)
                {
                    break;
                }

                var why = string.IsNullOrEmpty(judged)
                    ? "the stored decision has no judged commit, so nobody knows which commit it was made for"
                    : $"its head is {Short(pr.HeadSha)}, not the judged commit {Short(judged)}";
                var failure = await DisableAsync(pr.Url, ct).ConfigureAwait(false);
                if (failure is null)
                {
                    var reason = $"auto-merge of {pr.Url} was switched off: {why}; a person or the next publish decides again";
                    switched.Add(reason);
                    Tell(runId, now, task, TaskSignalKinds.AutoMergeHeadMoved, pr.HeadSha, reason);
                }
                else
                {
                    var reason = $"auto-merge of {pr.Url} is still ON although {why}: switching it off failed ({failure}); the pool tries again at the next look";
                    failed.Add(reason);
                    if (!Told(id, pr.HeadSha, pr.Url))
                    {
                        Tell(runId, now, task, TaskSignalKinds.AutoMergeStillOn, pr.HeadSha, reason);
                    }
                }
            }

            if (failed.Count > 0)
            {
                store.Replace(id, decision, new AutoMergeDecision(true, string.Join("; ", failed), decision.JudgedCommit, SwitchOffFailed: true));
            }
            else if (switched.Count > 0 && kept == 0 && switched.Count == watched.Count)
            {
                if (store.Replace(id, decision, new AutoMergeDecision(false, string.Join("; ", switched), decision.JudgedCommit)))
                {
                    off.Add(id);
                }
            }
            else if (decision.SwitchOffFailed && kept + switched.Count == watched.Count)
            {
                store.Replace(id, decision, new AutoMergeDecision(true, $"auto-merge on for commit {Short(decision.JudgedCommit)}", decision.JudgedCommit));
            }
        }

        return off;
    }

    /// <summary>The pull requests of the own repository that are the task's: published by one of its runs, or from one of its branches.</summary>
    private List<TaskPullRequest> PullRequestsOf(string id, IReadOnlyList<TaskPullRequest> all)
    {
        var history = runs.List(id);
        var addresses = history.Select(r => r.PullRequest).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var branches = NamingTemplates.TaskBranchNames(naming ?? new AutopilotConfig(), id)
            .Concat(history.Select(r => r.Branch).OfType<string>()).ToHashSet(StringComparer.Ordinal);
        return [.. all.Where(pr => !pr.FromFork && (addresses.Contains(pr.Url) || (pr.Head is { Length: > 0 } head && branches.Contains(head))))];
    }

    private async Task<string?> DisableAsync(string url, CancellationToken ct)
    {
        try
        {
            return await disableAutoMerge(url, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex.Message.Trim();
        }
    }

    /// <summary>True when the failed switch-off of this pull request at this head was already said.</summary>
    private bool Told(string id, string? head, string url) =>
        TaskSignal.Since(events, DateTimeOffset.MinValue).Any(s => s.TaskId == id && s.Kind == TaskSignalKinds.AutoMergeStillOn
            && s.Head == head && s.Facts.Any(f => f.Contains($"{url} ", StringComparison.Ordinal)));

    private void Tell(string runId, DateTimeOffset now, LocalTask task, string kind, string? head, string reason)
    {
        events.Append(runId, PoolRunEvent.TaskSignal, now, task.Id, new TaskSignal(task.Id, kind, TaskSignalKinds.VerdictOf(kind), head, [reason], [], now).ToDetail());
        tasks.Comment(task.Number, reason, "autopilot");
    }

    private static string Short(string? sha) => sha is { Length: > 12 } ? sha[..12] : sha is { Length: > 0 } ? sha : "unknown";
}
