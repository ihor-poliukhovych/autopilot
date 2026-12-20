using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Pool;

/// <summary>The main head a published task was last put back for (ADR 0227), in the workspace database.</summary>
public sealed class ConflictRequeueStore(Workspace.Workspace workspace, string projectKey)
{
    /// <summary>The main head the task was last put back for, or null.</summary>
    public string? LastHead(string workItemId)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetString(0),
            "SELECT main_head FROM pool_conflict_requeues WHERE project_key = $k AND work_item_id = $i", ("$k", projectKey), ("$i", workItemId)).FirstOrDefault();
    }

    public void Record(string workItemId, string mainHead, string pullRequest, DateTimeOffset at)
    {
        using var connection = workspace.Open();
        Db.Execute(connection,
            "INSERT INTO pool_conflict_requeues (project_key, work_item_id, main_head, pull_request, at) VALUES ($k, $i, $h, $p, $t) "
            + "ON CONFLICT (project_key, work_item_id) DO UPDATE SET main_head = $h, pull_request = $p, at = $t",
            ("$k", projectKey), ("$i", workItemId), ("$h", mainHead), ("$p", pullRequest), ("$t", Db.Stamp(at)));
    }
}

/// <summary>
/// Puts a published task back in the pool when its open pull request conflicts with the base branch (ADR 0227). It reads
/// the pull requests with one <c>gh pr list</c> call and writes nothing to GitHub: the old pull request is neither closed
/// nor commented on. A task is put back once per base head; a pull request that merges cleanly, or whose state GitHub
/// does not know yet, is left alone.
/// </summary>
public sealed class PoolConflictRequeue(
    LocalTaskService tasks, RunStore runs, PoolStateStore state, PoolService pool, PoolRunEventStore events, ConflictRequeueStore store,
    ITaskPullRequestSource pullRequests, string baseBranch, AutopilotConfig? naming = null, PublishedBranchUpdater? updater = null)
{
    /// <summary>The tasks put back in the pool by this look.</summary>
    /// <param name="mainHead">The commit the base branch is at now; null (not known) puts nothing back.</param>
    public async Task<IReadOnlyList<string>> RunAsync(string runId, string? mainHead, DateTimeOffset now, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(mainHead))
        {
            return [];
        }

        var skip = new HashSet<string>(pool.List().Select(e => e.WorkItemId), StringComparer.Ordinal);
        skip.UnionWith(state.Parked().Select(p => p.WorkItemId));
        skip.UnionWith(state.Slots().Where(s => s.State == "running").Select(s => s.WorkItemId));
        var lastRuns = runs.LastRuns();
        var candidates = tasks.List().Where(t => !skip.Contains(t.Id) && lastRuns.TryGetValue(t.Id, out var r) && !string.IsNullOrEmpty(r.Branch)
            && string.Equals(r.GateVerdict, "passed", StringComparison.OrdinalIgnoreCase)).ToList();
        if (candidates.Count == 0)
        {
            return [];
        }

        var listing = await pullRequests.ListAsync(baseBranch, ct).ConfigureAwait(false);
        if (listing.Failure is not null)
        {
            return [];
        }

        var back = new List<string>();
        foreach (var task in candidates)
        {
            var branches = NamingTemplates.TaskBranchNames(naming ?? new AutopilotConfig(), task.Id).Append(lastRuns[task.Id].Branch!).ToHashSet(StringComparer.Ordinal);
            var open = listing.PullRequests.Where(pr => pr.IsOpen && (pr.IsFor(task.Number) || (!pr.FromFork && pr.Head is { Length: > 0 } head && branches.Contains(head)))).ToList();
            if (open.Count == 0 || open.Any(pr => !pr.IsConflicting) || string.Equals(store.LastHead(task.Id), mainHead, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var url = open[0].Url;
            store.Record(task.Id, mainHead, url, now);
            if (updater is not null && open.Count == 1 && !open[0].FromFork && open[0].Head is { Length: > 0 } prBranch)
            {
                // ADR 0241: the task's own branch is brought up to date; a failure falls back to the rebuild below.
                var update = await updater.UpdateAsync(task.Id, prBranch, ct).ConfigureAwait(false);
                if (update.Updated)
                {
                    continue;
                }
            }

            pool.Add(task.Id);
            var signal = new TaskSignal(task.Id, TaskSignalKinds.PrConflict, TaskSignalKinds.VerdictOf(TaskSignalKinds.PrConflict), mainHead,
                [$"the pull request {url} conflicts with {baseBranch} at {mainHead[..Math.Min(12, mainHead.Length)]}", "the task is back in the pool for a rebuild on the current main"], [], now);
            events.Append(runId, PoolRunEvent.TaskSignal, now, task.Id, signal.ToDetail());
            back.Add(task.Id);
        }

        return back;
    }
}
