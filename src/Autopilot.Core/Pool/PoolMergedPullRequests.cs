using System.Globalization;
using Autopilot.Core.Config;
using Autopilot.Core.PullRequests;
using Autopilot.Core.Runs;
using Autopilot.Core.Tasks;

namespace Autopilot.Core.Pool;

/// <summary>
/// Closes a queued task whose published pull request is already merged, and takes it out of the pool, so no slot starts it
/// again (task 1159). A task counts as published when its last run passed the gate and has a branch. A merge by GitHub
/// auto-merge is recorded as "Merged by auto-merge (#N)"; a merge by a person goes through the released path of
/// <see cref="MergedTaskCloser"/> with the merged pull request URL. An open pull request or a failed lookup leaves the task queued.
/// </summary>
public sealed class PoolMergedPullRequests(
    LocalTaskService tasks, RunStore runs, PoolService pool, PoolStateStore? state, AutoMergeStore autoMerge,
    ITaskPullRequestSource pullRequests, string baseBranch, Func<IEnumerable<ReleasedTask>, CancellationToken, Task<int>> close,
    AutopilotConfig? naming = null)
{
    /// <summary>Looks at the given queued tasks and closes those whose pull request is merged. Returns the ids it closed.</summary>
    /// <param name="autoMergeOnly">Look only at tasks whose auto-merge decision is on (the loop turn); false looks at every published task (before a start).</param>
    public Task<IReadOnlyList<string>> RunAsync(IReadOnlyCollection<string> ids, bool autoMergeOnly, CancellationToken ct = default) =>
        LookAsync(ids, autoMergeOnly, includeRunning: false, ct);

    /// <summary>
    /// Task 1160: looks at tasks that run now and closes those whose pull request is merged (history "Merged (#N) while it ran").
    /// The caller stops their runs. A task counts as published when an earlier run passed the gate with a branch; one never
    /// published is not looked up.
    /// </summary>
    public Task<IReadOnlyList<string>> RunRunningAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default) =>
        LookAsync(ids, autoMergeOnly: false, includeRunning: true, ct);

    private async Task<IReadOnlyList<string>> LookAsync(IReadOnlyCollection<string> ids, bool autoMergeOnly, bool includeRunning, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var running = includeRunning ? new HashSet<string>() : state?.Slots().Where(s => s.State == "running").Select(s => s.WorkItemId).ToHashSet(StringComparer.Ordinal) ?? [];
        var lastRuns = runs.LastRuns();
        var decisions = autoMerge.All();
        var candidates = new List<(LocalTask Task, string Branch, bool Auto)>();
        var open = tasks.List().ToDictionary(t => t.Id, StringComparer.Ordinal);
        foreach (var id in ids)
        {
            if (running.Contains(id) || !open.TryGetValue(id, out var task) || task.Closed
                || !lastRuns.TryGetValue(id, out var run) || string.IsNullOrEmpty(run.Branch)
                || !string.Equals(run.GateVerdict, "passed", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var auto = decisions.TryGetValue(id, out var decision) && decision.On;
            if (autoMergeOnly && !auto)
            {
                continue;
            }

            candidates.Add((task, run.Branch, auto));
        }

        if (candidates.Count == 0)
        {
            return [];
        }

        var listing = await pullRequests.ListAsync(baseBranch, ct).ConfigureAwait(false);
        if (listing.Failure is not null)
        {
            return [];
        }

        var matcher = new TaskPullRequestMatcher(naming ?? new AutopilotConfig(), tasks.List(includeClosed: true));
        var closed = new List<string>();
        foreach (var (task, branch, auto) in candidates)
        {
            if (matcher.For(task, branch, listing.PullRequests, anySegment: false).Merged is not { } merged)
            {
                continue;
            }

            if (includeRunning)
            {
                var url = merged.Url;
                var number = url.Contains('/') ? url[(url.LastIndexOf('/') + 1)..] : url;
                tasks.AppendHistory(task.Number, LocalTaskService.HistoryKind.Pool,
                    int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var m) ? $"Merged (#{m}) while it ran" : "Merged while it ran", url);
            }
            else if (auto)
            {
                var url = merged.Url;
                var number = url.Contains('/') ? url[(url.LastIndexOf('/') + 1)..] : url;
                var text = int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? $"Merged by auto-merge (#{n})" : "Merged by auto-merge";
                tasks.AppendHistory(task.Number, LocalTaskService.HistoryKind.Pool, text, url);
            }

            pool.Remove(task.Id);
            // No second Remove after the close: the task is closed here, and a put-back that lands once it is closed
            // (a person reopens and queues it) belongs to the next pass. Removing it here lost that put-back (#820).
            await close([new ReleasedTask(task.Number, task.Title, branch, merged.MergeCommit ?? string.Empty, merged.Url)], ct).ConfigureAwait(false);
            closed.Add(task.Id);
        }

        return closed;
    }
}
