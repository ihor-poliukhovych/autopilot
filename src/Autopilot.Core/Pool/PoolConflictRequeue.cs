using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pool;

/// <summary>
/// Puts a published task back in the pool when its open pull request conflicts with the base branch (ADR 0227). It reads
/// the pull requests with one <c>gh pr list</c> call and writes nothing to GitHub: the old pull request is neither closed
/// nor commented on. A task is put back once per base head; a pull request that merges cleanly, or whose state GitHub
/// does not know yet, is left alone. A look claims the task while it decides and works, and counts an update before it starts it
/// (ADR 0310), so a second look neither rebuilds a task under update nor repeats a failing update without end.
/// </summary>
public sealed class PoolConflictRequeue(
    LocalTaskService tasks, RunStore runs, PoolStateStore state, PoolService pool, PoolRunEventStore events, ConflictRequeueStore store,
    ITaskPullRequestSource pullRequests, string baseBranch, AutopilotConfig? naming = null, PublishedBranchUpdater? updater = null,
    Func<string, string>? runFolder = null, PushedHeadStore? pushed = null,
    Action<string>? log = null)
{
    /// <summary>How often an update may start without a result on one base head before the task is rebuilt.</summary>
    public const int MaxUpdateTries = 2;

    /// <summary>How long a look that cannot update leaves an unfinished update to a pool run before it queues the rebuild.</summary>
    public static readonly TimeSpan LeftForPool = TimeSpan.FromHours(2);

    /// <summary>After this many looks in a row at which one task's attempt file could not be read, a person gets one Inbox signal.</summary>
    public const int UnreadableLooksBeforeSignal = 3;

    private enum UpdateEnd
    {
        Updated,
        Rebuild,
        Later,
        Unreadable,
    }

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
            if (!open.Any(pr => pr.IsConflicting || pr.FailedChecks.Count > 0))
            {
                continue;
            }

            // Held until this task is done with. Another look that holds it is updating or rebuilding the task right now.
            using var claim = store.TryClaim(task.Id);
            if (claim is null || pool.List().Any(e => e.WorkItemId == task.Id))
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
            var unreadable = false;
            if (conflicting)
            {
                var url = open[0].Url;
                if (!PoolOnly(task.Id, open))
                {
                    store.Record(task.Id, mainHead!, url, now);
                    TryClearAttempt(task);
                    // ADR 0269: the head is not one the pool pushed (or nothing is recorded), so a person's commits may be on it.
                    // No rebuild, no update, nothing written to GitHub; the Inbox gets the signal once per main head.
                    var person = new TaskSignal(task.Id, TaskSignalKinds.PrConflict, TaskSignalKinds.VerdictOf(TaskSignalKinds.PrConflict), mainHead,
                        [$"the pull request {url} conflicts with {baseBranch} and was not updated because the branch has commits the pool did not push",
                            "the task is not rebuilt; update the branch by hand or take the pull request over"], [], now);
                    events.Append(runId, PoolRunEvent.TaskSignal, now, task.Id, person.ToDetail());
                    continue;
                }

                if (open.Count == 1 && !open[0].FromFork && open[0].Head is { Length: > 0 } prBranch)
                {
                    var end = await UpdateInPlaceAsync(task, url, prBranch, mainHead!, runId, now, ct).ConfigureAwait(false);
                    if (end == UpdateEnd.Later)
                    {
                        continue;
                    }

                    unreadable = end == UpdateEnd.Unreadable;
                    updated = end == UpdateEnd.Updated;
                }

                if (!updated && !unreadable)
                {
                    pool.Add(task.Id);
                    var signal = new TaskSignal(task.Id, TaskSignalKinds.PrConflict, TaskSignalKinds.VerdictOf(TaskSignalKinds.PrConflict), mainHead,
                        [$"the pull request {url} conflicts with {baseBranch} at {(mainHead ?? string.Empty)[..Math.Min(12, mainHead?.Length ?? 0)]}", "the task is back in the pool for a rebuild on the current main"], [], now);
                    events.Append(runId, PoolRunEvent.TaskSignal, now, task.Id, signal.ToDetail());
                    queued = true;
                }

                // Only now, after the update ended (pushed, failed or fell back to a rebuild): a pool stopped meanwhile
                // leaves the head unrecorded, so the next look on the same base head tries the update again.
                // An unreadable attempt file leaves the head unrecorded too: the next look tries the task again.
                if (!unreadable)
                {
                    store.Record(task.Id, mainHead!, url, now);
                    TryClearAttempt(task);
                }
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

    /// <summary>
    /// ADR 0241, 0310: brings the task's own branch up to date, when this look can. The update is stored before it starts, so
    /// one that never ends (a stopped or killed process, an error) is known to the next look.
    /// </summary>
    private async Task<UpdateEnd> UpdateInPlaceAsync(LocalTask task, string url, string branch, string mainHead, string runId, DateTimeOffset now, CancellationToken ct)
    {
        ConflictUpdateAttempt? stored;
        try
        {
            stored = store.Attempt(task.Number);
            store.ClearUnreadable(task.Number);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only this task waits for the next look; the other tasks of this look are still handled. A red CI is still sent back.
            log?.Invoke($"{task.Id}: conflict update: the attempt file of task {task.Number} could not be read, the task is left for the next look: {ex.Message}");
            if (store.NoteUnreadable(task.Number) == UnreadableLooksBeforeSignal)
            {
                var file = store.AttemptFile(task.Number);
                var signal = new TaskSignal(task.Id, TaskSignalKinds.PrConflict, TaskSignalKinds.VerdictOf(TaskSignalKinds.PrConflict), mainHead,
                    [$"the pull request {url} conflicts with {baseBranch} but the attempt file {file} could not be read at {UnreadableLooksBeforeSignal} looks in a row: {ex.Message}",
                        $"a person must fix or remove the file {file}; until then the conflict of this task is not handled"], [], now);
                events.Append(runId, PoolRunEvent.TaskSignal, now, task.Id, signal.ToDetail());
            }

            return UpdateEnd.Unreadable;
        }

        var last = stored is { } a && string.Equals(a.MainHead, mainHead, StringComparison.OrdinalIgnoreCase) ? a : null;
        if (last is { Tries: >= MaxUpdateTries })
        {
            tasks.Comment(task.Number, $"The pull request {url} could not be updated in place: the update was started {last.Tries} times and never got a result. The task is rebuilt.", "autopilot");
            return UpdateEnd.Rebuild;
        }

        if (updater is null)
        {
            return last is not null && now - last.At < LeftForPool ? UpdateEnd.Later : UpdateEnd.Rebuild;
        }

        var tries = last?.Tries ?? 0;
        var stopped = new ConflictUpdateAttempt(mainHead, tries, now);
        if (!TrySetAttempt(task, stopped with { Tries = tries + 1 }))
        {
            // Not counted, so not started: an update that cannot be counted could be repeated without a limit.
            return UpdateEnd.Later;
        }

        tries++;
        PublishedUpdateResult update;
        try
        {
            // A failed update falls back to the rebuild (ADR 0241).
            update = await updater.UpdateAsync(task.Id, branch, ct).ConfigureAwait(false);
            if (!update.Updated)
            {
                // A stopped agent run or gate can end as a failed result: that is a stop, not a failure.
                ct.ThrowIfCancellationRequested();
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            TrySetAttempt(task, stopped);
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (Exception ex)
        {
            // Also an OperationCanceledException of something else than the pool (an HTTP timeout): the pool's own token is not cancelled here.
            var next = tries < MaxUpdateTries ? "It is tried again." : "The task is rebuilt.";
            tasks.Comment(task.Number, $"The pull request {url} could not be updated in place: the update ended with an error (attempt {tries} of {MaxUpdateTries}): {ex.Message} {next}", "autopilot");
            return tries < MaxUpdateTries ? UpdateEnd.Later : UpdateEnd.Rebuild;
        }

        if (update.ClaimMissing)
        {
            // ADR 0261: nothing is pushed and nothing rebuilt without the claim; the next look tries again.
            TrySetAttempt(task, stopped);
            store.Record(task.Id, string.Empty, url, now);
            return UpdateEnd.Later;
        }

        var warned = update.Warnings.Count == 0 ? string.Empty : $" Gate warnings: {string.Join("; ", update.Warnings)}";
        if (!update.Updated)
        {
            tasks.Comment(task.Number, $"The pull request {url} could not be updated in place: {update.Detail}{warned}", "autopilot");
            return UpdateEnd.Rebuild;
        }

        if (update.HeadStoreFailure is { } storeFailure)
        {
            // The branch is pushed. Try once more to store its head as the pool's own, so the next look does not take the commits for a person's.
            var again = TryStoreHead(task.Id, branch, update.PushedHead);
            tasks.Comment(task.Number, $"The branch {branch} of the pull request {url} was pushed, but storing its head failed: {storeFailure}."
                + (again ? " The head was stored on a second try." : " The next look may take the commits for a person's.") + warned, "autopilot");
            return UpdateEnd.Updated;
        }

        if (warned.Length > 0)
        {
            tasks.Comment(task.Number, $"The pull request {url} was updated in place ({update.Detail}).{warned}", "autopilot");
        }

        return UpdateEnd.Updated;
    }

    /// <summary>Writes the attempt file; a write error holds only this task (false), it never ends the look.</summary>
    private bool TrySetAttempt(LocalTask task, ConflictUpdateAttempt attempt)
    {
        try
        {
            store.SetAttempt(task.Number, attempt);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"{task.Id}: conflict update: the attempt file of task {task.Number} could not be written: {ex.Message}");
            return false;
        }
    }

    private void TryClearAttempt(LocalTask task)
    {
        try
        {
            store.ClearAttempt(task.Number);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"{task.Id}: conflict update: the attempt file of task {task.Number} could not be removed: {ex.Message}");
        }
    }

    private bool TryStoreHead(string taskId, string branch, string? head)
    {
        if (pushed is null || string.IsNullOrWhiteSpace(head))
        {
            return false;
        }

        try
        {
            pushed.Record(taskId, branch, head, TimeProvider.System.GetUtcNow());
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Invoke($"{taskId}: conflict update: the pushed head {head} of {branch} could not be stored: {ex.Message}");
            return false;
        }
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

        var folder = runFolder(taskId);
        if (!string.Equals(CiRework.LastHead(folder), sha, StringComparison.OrdinalIgnoreCase))
        {
            return open[0];
        }

        // Task 1304: the same head is sent back again only when a check run that was not sent back has failed (a restart that failed again).
        if (CiRework.LastChecks(folder) is { } sent)
        {
            var known = sent.Select(CiRework.CheckKey).ToHashSet(StringComparer.Ordinal);
            return open[0].FailedChecks.Any(c => !known.Contains(CiRework.CheckKey(c))) ? open[0] : null;
        }

        return null;
    }

    private async Task SendBackForCiAsync(string runId, LocalTask task, TaskPullRequest pr, DateTimeOffset now, bool queuedForRebuild, CancellationToken ct)
    {
        var (note, request) = await CiRework.BuildAsync(pullRequests, pr, ct).ConfigureAwait(false);
        var folder = runFolder!(task.Id);
        // The head is remembered even for a rebuild, so this commit is not sent back again.
        CiRework.Write(folder, pr.HeadSha!, request, pr.FailedChecks);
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
