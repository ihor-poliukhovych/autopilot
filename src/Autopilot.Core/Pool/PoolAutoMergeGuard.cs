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
            // The token of the work may be cancelled (the pool was stopped right after a push): the last look has its own, bounded one.
            using var last = new CancellationTokenSource(FinalLookTimeout);
            await TryRunAsync(runId, now(), last.Token, ignoreCancel: true).ConfigureAwait(false);
        }
    }

    /// <summary>How long the look after the work may take when the work was stopped.</summary>
    public static TimeSpan FinalLookTimeout { get; } = TimeSpan.FromSeconds(90);

    private async Task TryRunAsync(string runId, DateTimeOffset now, CancellationToken ct, bool ignoreCancel = false)
    {
        try
        {
            await RunAsync(runId, now, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || ignoreCancel)
        {
            // The next look tries again.
        }
    }

    /// <summary>
    /// Right before a push of a conflict update (ADR 0288, 0301): switches auto-merge off on the open pull requests of
    /// <paramref name="branch"/> and stores the decision of the task as off, so GitHub cannot merge the new head before it is judged. An
    /// agent-resolved conflict says so: the shipping-risk rating given before it does not describe the new code. Null when auto-merge
    /// is off; otherwise why it is not known to be off, and nothing may be pushed.
    /// </summary>
    public async Task<string?> SwitchOffBeforePushAsync(string runId, string taskId, string branch, bool agentRan, DateTimeOffset now, CancellationToken ct)
    {
        var listing = await pullRequests.ListAsync(baseBranch, ct).ConfigureAwait(false);
        if (listing.Failure is not null)
        {
            return $"it is not known whether auto-merge is on for the pull request of {branch}: {listing.Failure}";
        }

        var why = agentRan
            ? "an agent resolved a code conflict, so the shipping-risk rating given before it does not describe the new code; the change is judged again at its next publish"
            : "the branch gets a new head from the base; the change is judged again at its next publish";
        var switched = new List<string>();
        foreach (var pr in listing.PullRequests.Where(p => p.IsOpen && p.AutoMergeOn && !p.FromFork && p.Head == branch))
        {
            if (await DisableAsync(pr.Url, ct).ConfigureAwait(false) is { } failure)
            {
                return $"auto-merge of {pr.Url} could not be switched off: {failure}";
            }

            switched.Add(pr.Url);
        }

        var decision = store.Get(taskId);
        if (decision is { On: true } && !store.Replace(taskId, decision, new AutoMergeDecision(false, $"auto-merge switched off before the conflict update was pushed: {why}", decision.JudgedCommit)))
        {
            return "the stored auto-merge decision changed while it was switched off";
        }

        if (switched.Count > 0 || decision is { On: true })
        {
            var task = tasks.List().FirstOrDefault(t => t.Id == taskId);
            if (task is not null)
            {
                Tell(runId, now, task, TaskSignalKinds.AutoMergeHeadMoved, null,
                    $"auto-merge{(switched.Count > 0 ? " of " + string.Join(", ", switched) : string.Empty)} was switched off before the conflict update of {branch} was pushed: {why}");
            }
        }

        return null;
    }

    /// <summary>The tasks whose auto-merge this look switched off.</summary>
    public async Task<IReadOnlyList<string>> RunAsync(string runId, DateTimeOffset now, CancellationToken ct = default)
    {
        // Read before the listing: a decision that differs later is newer than what the listing shows.
        // Only open tasks are looked at: a closed or missing task causes no listing. The exception is a closed task whose
        // switch-off failed: the pool closes it when GitHub merges the pull request, and the guard must report that once.
        var openTasks = tasks.List(includeClosed: true).ToDictionary(t => t.Id, StringComparer.Ordinal);
        var decisions = store.All().Where(d => d.Value.On && openTasks.TryGetValue(d.Key, out var t) && (!t.Closed || d.Value.SwitchOffFailed)).ToList();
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
            var task = openTasks[id];
            var mine = PullRequestsOf(id, listing.PullRequests);
            var watched = mine.Where(pr => pr.IsOpen && pr.AutoMergeOn).ToList();
            if (watched.Count == 0)
            {
                var open = mine.Where(pr => pr.IsOpen).ToList();
                var ended = mine.Where(pr => !pr.IsOpen).ToList();
                if (open.Count > 0)
                {
                    // An open pull request without auto-merge: the decision "on" is out of date (the publisher or a person switched it
                    // off), and a later look must not switch off what a person turns on.
                    store.Replace(id, decision, new AutoMergeDecision(false, $"auto-merge is no longer on for {string.Join(", ", open.Select(pr => pr.Url))}", decision.JudgedCommit));
                }
                else if (decision.SwitchOffFailed && ended.Count > 0)
                {
                    // The switch-off failed and the pull request has ended: a commit may have been merged without a decision. Say so.
                    var last = ended[0];
                    var merged = string.Equals(last.State, "MERGED", StringComparison.OrdinalIgnoreCase);
                    var note = $"auto-merge of {last.Url} could not be switched off earlier ({decision.Reason}) and the pull request is now {(merged ? "merged" : "closed")} with no auto-merge left: "
                        + (merged ? $"commit {Short(last.HeadSha)} may have been merged without anyone deciding on it; a person checks it" : "nothing was merged under an unjudged decision, as far as the listing shows");
                    if (store.Replace(id, decision, new AutoMergeDecision(false, note, decision.JudgedCommit)))
                    {
                        Tell(runId, now, task, TaskSignalKinds.AutoMergeHeadMoved, last.HeadSha, note);
                    }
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
