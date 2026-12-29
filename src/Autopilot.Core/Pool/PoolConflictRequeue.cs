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
    ITaskPullRequestSource pullRequests, string baseBranch, AutopilotConfig? naming = null, PublishedBranchUpdater? updater = null,
    Func<string, string>? runFolder = null, PushedHeadStore? pushed = null)
{
    /// <summary>The tasks put back in the pool by this look.</summary>
    /// <param name="mainHead">The commit the base branch is at now; null (not known) puts nothing back.</param>
    public async Task<IReadOnlyList<string>> RunAsync(string runId, string? mainHead, DateTimeOffset now, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(mainHead) && runFolder is null)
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
            if (pushed?.IsRemovedByPerson(task.Id) == true)
            {
                // A person took the task out of the pool: only a person adds it again (`pool add`).
                continue;
            }

            var branches = NamingTemplates.TaskBranchNames(naming ?? new AutopilotConfig(), task.Id).Append(lastRuns[task.Id].Branch!).ToHashSet(StringComparer.Ordinal);
            var open = listing.PullRequests.Where(pr => pr.IsOpen && (pr.IsFor(task.Number) || (!pr.FromFork && pr.Head is { Length: > 0 } head && branches.Contains(head)))).ToList();
            if (open.Count == 0)
            {
                continue;
            }

            var conflicting = !string.IsNullOrEmpty(mainHead) && open.All(pr => pr.IsConflicting)
                && !string.Equals(store.LastHead(task.Id), mainHead, StringComparison.OrdinalIgnoreCase);
            var red = RedPullRequest(task.Id, open);
            if (!conflicting && red is null)
            {
                continue;
            }

            var queued = false;
            var updated = false;
            if (conflicting)
            {
                var url = open[0].Url;
                if (!PoolOnly(task.Id, open))
                {
                    store.Record(task.Id, mainHead!, url, now);
                    // ADR 0269: the head is not one the pool pushed (or nothing is recorded), so a person's commits may be on it.
                    // No rebuild, no update, nothing written to GitHub; the Inbox gets the signal once per main head.
                    var person = new TaskSignal(task.Id, TaskSignalKinds.PrConflict, TaskSignalKinds.VerdictOf(TaskSignalKinds.PrConflict), mainHead,
                        [$"the pull request {url} conflicts with {baseBranch} and was not updated because the branch has commits the pool did not push",
                            "the task is not rebuilt; update the branch by hand or take the pull request over"], [], now);
                    events.Append(runId, PoolRunEvent.TaskSignal, now, task.Id, person.ToDetail());
                    continue;
                }

                if (updater is not null && open.Count == 1 && !open[0].FromFork && open[0].Head is { Length: > 0 } prBranch)
                {
                    // ADR 0241: the task's own branch is brought up to date; a failure falls back to the rebuild below.
                    var update = await updater.UpdateAsync(task.Id, prBranch, ct).ConfigureAwait(false);
                    if (update.ClaimMissing)
                    {
                        // ADR 0261: nothing is pushed and nothing rebuilt without the claim; the next look tries again.
                        store.Record(task.Id, string.Empty, url, now);
                        continue;
                    }

                    updated = update.Updated;
                    var warned = update.Warnings.Count == 0 ? string.Empty
                        : $" Gate warnings: {string.Join("; ", update.Warnings)}";
                    if (!updated)
                    {
                        tasks.Comment(task.Number, $"The pull request {url} could not be updated in place: {update.Detail}{warned}", "autopilot");
                    }
                    else if (warned.Length > 0)
                    {
                        tasks.Comment(task.Number, $"The pull request {url} was updated in place ({update.Detail}).{warned}", "autopilot");
                    }
                }

                if (!updated)
                {
                    pool.Add(task.Id);
                    var signal = new TaskSignal(task.Id, TaskSignalKinds.PrConflict, TaskSignalKinds.VerdictOf(TaskSignalKinds.PrConflict), mainHead,
                        [$"the pull request {url} conflicts with {baseBranch} at {(mainHead ?? string.Empty)[..Math.Min(12, mainHead?.Length ?? 0)]}", "the task is back in the pool for a rebuild on the current main"], [], now);
                    events.Append(runId, PoolRunEvent.TaskSignal, now, task.Id, signal.ToDetail());
                    queued = true;
                }

                // Only now, after the update ended (pushed, failed or fell back to a rebuild): a pool stopped meanwhile
                // leaves the head unrecorded, so the next look on the same base head tries the update again.
                store.Record(task.Id, mainHead!, url, now);
            }

            if (red is not null)
            {
                // ADR 0251: merging the base is no fix for a red pull request, so the failures still send the task back.
                // A rebuild on a new branch (the conflict could not be merged in place) gets the note as a comment only.
                await SendBackForCiAsync(runId, task, red, now, queued, ct).ConfigureAwait(false);
                queued = true;
            }

            if (queued)
            {
                back.Add(task.Id);
            }
        }

        return back;
    }

    /// <summary>True when the one open pull request's head is a commit the pool pushed. Anything else (no record, several pull requests, a fork) is a person's.</summary>
    private bool PoolOnly(string taskId, IReadOnlyList<TaskPullRequest> open) =>
        pushed is not null && open.Count == 1 && !open[0].FromFork && open[0].Head is { Length: > 0 } branch && pushed.WasPushed(taskId, branch, open[0].HeadSha);

    /// <summary>The open pull request of the task whose head has a red check not sent back yet, or null.</summary>
    private TaskPullRequest? RedPullRequest(string taskId, IReadOnlyList<TaskPullRequest> open)
    {
        if (runFolder is null || open.Count != 1 || open[0].FromFork || open[0].Head is not { Length: > 0 } || open[0].HeadSha is not { Length: > 0 } sha
            || open[0].FailedChecks.Count == 0)
        {
            return null;
        }

        return string.Equals(CiRework.LastHead(runFolder(taskId)), sha, StringComparison.OrdinalIgnoreCase) ? null : open[0];
    }

    private async Task SendBackForCiAsync(string runId, LocalTask task, TaskPullRequest pr, DateTimeOffset now, bool queuedForRebuild, CancellationToken ct)
    {
        var failed = pr.FailedChecks;
        var logs = new List<string>();
        foreach (var check in failed.Take(3))
        {
            if (await pullRequests.FailureLogAsync(check, ct).ConfigureAwait(false) is { } log)
            {
                logs.Add(log);
            }
        }

        var note = CiRework.Note(pr.Url, failed, logs);
        var folder = runFolder!(task.Id);
        // The head is remembered even for a rebuild, so this commit is not sent back again.
        CiRework.Write(folder, pr.HeadSha!, new CiReworkRequest(pr.Head!, $"Fix the failed CI of the pull request in this branch. Do not open another pull request.\n- {note.ReplaceLineEndings("\n- ")}"));
        if (queuedForRebuild)
        {
            CiRework.Clear(folder);
        }

        tasks.Comment(task.Number, note, "autopilot");
        pool.Add(task.Id);
        var signal = new TaskSignal(task.Id, TaskSignalKinds.CiFailure, TaskSignalKinds.VerdictOf(TaskSignalKinds.CiFailure), pr.HeadSha,
            [$"the pull request {pr.Url} has failed checks: {string.Join(", ", pr.FailedChecks.Select(c => c.Name))}", "the task is back in the pool for a run in the same branch"], [], now);
        events.Append(runId, PoolRunEvent.TaskSignal, now, task.Id, signal.ToDetail());
    }
}
