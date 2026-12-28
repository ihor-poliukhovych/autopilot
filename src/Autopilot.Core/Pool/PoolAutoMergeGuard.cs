using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.PullRequests;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pool;

/// <summary>
/// Keeps auto-merge bound to the commit it was decided for (ADR 0289). The pool looks at the open pull requests of published
/// tasks whose auto-merge decision is on. When the head of one is not the judged commit, it switches auto-merge off with
/// <c>gh pr merge --disable-auto</c>, stores the decision as off and tells a person why (a task signal and a comment). When
/// the switch-off fails, the decision stays on, the signal says so, and the next look tries again. A head that is still the
/// judged commit is left alone. A push that GitHub merges before this look is not caught (see the ADR).
/// </summary>
public sealed class PoolAutoMergeGuard(
    LocalTaskService tasks, RunStore runs, PoolRunEventStore events, AutoMergeStore store, ITaskPullRequestSource pullRequests,
    string baseBranch, Func<string, CancellationToken, Task<string?>> disableAutoMerge, AutopilotConfig? naming = null)
{
    /// <summary>The tasks whose auto-merge this look switched off.</summary>
    public async Task<IReadOnlyList<string>> RunAsync(string runId, DateTimeOffset now, CancellationToken ct = default)
    {
        var decisions = store.All().Where(d => d.Value.On && !string.IsNullOrEmpty(d.Value.JudgedCommit)).ToList();
        if (decisions.Count == 0)
        {
            return [];
        }

        var listing = await pullRequests.ListAsync(baseBranch, ct).ConfigureAwait(false);
        if (listing.Failure is not null)
        {
            return [];
        }

        var lastRuns = runs.LastRuns();
        var off = new List<string>();
        foreach (var (id, decision) in decisions)
        {
            var task = tasks.List().FirstOrDefault(t => t.Id == id);
            if (task is null || task.Closed)
            {
                continue;
            }

            var branches = NamingTemplates.TaskBranchNames(naming ?? new AutopilotConfig(), id).ToList();
            if (lastRuns.TryGetValue(id, out var run) && !string.IsNullOrEmpty(run.Branch))
            {
                branches.Add(run.Branch);
            }

            var open = listing.PullRequests.Where(pr => pr.IsOpen && pr.AutoMergeOn && (pr.IsFor(task.Number) || (!pr.FromFork && pr.Head is { Length: > 0 } head && branches.Contains(head, StringComparer.Ordinal)))).ToList();
            foreach (var pr in open)
            {
                if (string.IsNullOrEmpty(pr.HeadSha) || string.Equals(pr.HeadSha, decision.JudgedCommit, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var judged = Short(decision.JudgedCommit!);
                var current = Short(pr.HeadSha);
                var failure = await disableAutoMerge(pr.Url, ct).ConfigureAwait(false);
                string reason;
                if (failure is null)
                {
                    reason = $"auto-merge of {pr.Url} was switched off: its head is {current}, not the judged commit {judged}; a person or the next publish decides again";
                    store.Set(id, new AutoMergeDecision(false, reason, decision.JudgedCommit));
                    off.Add(id);
                }
                else
                {
                    reason = $"auto-merge of {pr.Url} is still ON although its head is {current}, not the judged commit {judged}: switching it off failed ({failure}); the pool tries again at the next look";
                }

                events.Append(runId, PoolRunEvent.TaskSignal, now, id, new TaskSignal(id, TaskSignalKinds.AutoMergeHeadMoved, TaskSignalKinds.VerdictOf(TaskSignalKinds.AutoMergeHeadMoved),
                    pr.HeadSha, [reason], [], now).ToDetail());
                if (failure is null)
                {
                    tasks.Comment(task.Number, reason, "autopilot");
                }
            }
        }

        return off;
    }

    private static string Short(string sha) => sha.Length > 12 ? sha[..12] : sha;
}
