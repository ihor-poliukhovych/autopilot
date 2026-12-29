using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pool;

/// <summary>
/// Right before a run for a task sent back for red CI starts, reads the pull request again (ADR 0251). A head that moved since
/// is a person's fix: with its checks green or still running the run is not needed and the task stops waiting in the queue;
/// with failed checks the note is written again for the new head. An unreadable pull request changes nothing.
/// </summary>
public sealed class PoolCiReworkCheck(
    LocalTaskService tasks, PoolService pool, ITaskPullRequestSource pullRequests, string baseBranch, Func<string, string> runFolder)
{
    /// <summary>True when the run is not needed: the request is cleared and the task is out of the queue. Never throws for a read failure.</summary>
    public async Task<bool> SkipAsync(string taskId, CancellationToken ct)
    {
        var folder = runFolder(taskId);
        if (CiRework.Read(folder) is not { } request || CiRework.LastHead(folder) is not { Length: > 0 } last
            || tasks.List().FirstOrDefault(t => t.Id == taskId) is not { } task)
        {
            return false;
        }

        var listing = await pullRequests.ListAsync(baseBranch, ct).ConfigureAwait(false);
        if (listing.Failure is not null)
        {
            return false;
        }

        var open = listing.PullRequests.Where(pr => pr.IsOpen && !pr.FromFork
            && (pr.IsFor(task.Number) || string.Equals(pr.Head, request.Branch, StringComparison.Ordinal))).ToList();
        if (open.Count != 1 || open[0].HeadSha is not { Length: > 0 } head)
        {
            return false;
        }

        var pr = open[0];
        var sameHead = string.Equals(head, last, StringComparison.OrdinalIgnoreCase);
        string why;
        if (sameHead)
        {
            // Task 1304: the head is the one that was sent back. Without stored check runs (an older request) nothing is known, so nothing changes.
            if (CiRework.LastChecks(folder) is not { } sent)
            {
                return false;
            }

            var names = sent.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            var stillFailed = pr.FailedChecks.Where(c => names.Contains(c.Name)).ToList();
            if (stillFailed.Count > 0)
            {
                var known = sent.Select(CiRework.CheckKey).ToHashSet(StringComparer.Ordinal);
                if (stillFailed.Any(c => !known.Contains(CiRework.CheckKey(c))))
                {
                    // A restart failed again: the note is for the new check run.
                    var (_, again) = await CiRework.BuildAsync(pullRequests, pr with { Head = pr.Head ?? request.Branch }, ct).ConfigureAwait(false);
                    CiRework.Write(folder, head, again, pr.FailedChecks);
                }

                return false;
            }

            why = $"the checks that sent it back ({string.Join(", ", sent.Select(c => c.Name).Distinct())}) are green or running again on {Short(head)}";
        }
        else if (pr.FailedChecks.Count > 0)
        {
            // The new head is red too: the note is for it, and the run starts with that note.
            var (_, fresh) = await CiRework.BuildAsync(pullRequests, pr with { Head = pr.Head ?? request.Branch }, ct).ConfigureAwait(false);
            CiRework.Write(folder, head, fresh, pr.FailedChecks);
            return false;
        }
        else
        {
            why = $"the head of the pull request moved from {Short(last)} to {Short(head)}, so the failed checks are out of date";
        }

        CiRework.Clear(folder);
        pool.Remove(taskId);
        tasks.AppendHistory(task.Number, LocalTaskService.HistoryKind.Pool, $"CI rework skipped: {why}. The task waits for the pull request.");
        return true;
    }

    private static string Short(string sha) => sha.Length > 12 ? sha[..12] : sha;
}
