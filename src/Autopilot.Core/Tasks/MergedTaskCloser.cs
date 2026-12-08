using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Intake;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Sync;

namespace Autopilot.Core.Tasks;

/// <summary>An open task whose work is already in the base branch: the task, its branch and the commit that reached the base.</summary>
public sealed record ReleasedTask(int Number, string Title, string Branch, string Sha);

/// <summary>
/// Finds the open tasks whose work already reached the base branch (main) and closes them (task 623). A task is done
/// when its work is in main, not when the pool merges it into the pool branch: the test is that the tip of the task's
/// branch is an ancestor of <c>origin/&lt;base&gt;</c>, the gate passed, and the task is not parked, queued or running.
/// A draft that still waits for a person is never in the base, so it is never closed.
/// </summary>
public sealed class MergedTaskCloser(
    LocalTaskService tasks, RunStore runs, PoolStateStore state, PoolService pool, GitClient git, string baseBranch,
    Func<IReadOnlySet<string>>? running = null, GitHubIssueCloseOnMerge? issueCloser = null,
    Func<GithubIntakeConfig>? intake = null, Func<string?>? prLink = null)
{
    /// <summary>The open tasks that are already in the base branch, in task order. Nothing is changed.</summary>
    public async Task<IReadOnlyList<ReleasedTask>> FindAsync(CancellationToken ct = default)
    {
        var baseRef = await BaseRefAsync(ct).ConfigureAwait(false);
        if (baseRef is null)
        {
            return [];
        }

        var lastRuns = runs.LastRuns();
        var skip = new HashSet<string>(state.Parked().Select(p => p.WorkItemId), StringComparer.Ordinal);
        skip.UnionWith(pool.List().Select(e => e.WorkItemId));
        skip.UnionWith(state.Slots().Where(slot => slot.State == "running").Select(slot => slot.WorkItemId));
        skip.UnionWith(running?.Invoke() ?? new HashSet<string>());

        var found = new List<ReleasedTask>();
        foreach (var task in tasks.List().OrderBy(t => t.Number))
        {
            if (skip.Contains(task.Id) || !lastRuns.TryGetValue(task.Id, out var run)
                || !string.Equals(run.GateVerdict, "passed", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(run.Branch))
            {
                continue;
            }

            var tip = await git.TryGetCommitAsync(run.Branch, ct).ConfigureAwait(false);
            if (tip is not null && await git.IsAncestorAsync(tip, baseRef, ct).ConfigureAwait(false))
            {
                found.Add(new ReleasedTask(task.Number, task.Title, run.Branch, tip));
            }
        }

        return found;
    }

    /// <summary>Closes the given tasks with the event "Released in main as &lt;sha&gt;". Returns how many it closed.</summary>
    public int Close(IEnumerable<ReleasedTask> released) => CloseAsync(released).GetAwaiter().GetResult();

    /// <summary>
    /// Closes the given tasks. With <c>intake.github.closeOnMerge</c> on, the GitHub issue of a closed task is then
    /// commented and closed (task 803); a failure there is logged by the service and never stops the task from closing.
    /// </summary>
    public async Task<int> CloseAsync(IEnumerable<ReleasedTask> released, CancellationToken ct = default)
    {
        var closed = 0;
        foreach (var task in released)
        {
            tasks.AppendHistory(task.Number, "released", $"Released in {baseBranch} as {Short(task.Sha)}.", task.Branch);

            // ADR 0110: "released" is written before "closed(released)"; a second call for the same commit records nothing new.
            var pullRequest = FinalPullRequest();
            tasks.Events.Record(TaskEventNames.Released, task.Number, task.Sha,
                e => e with { Commit = task.Sha, BaseBranch = baseBranch, Branch = task.Branch, PullRequest = pullRequest });
            if (tasks.Close(task.Number, "pool", TaskEventNames.CloseReasons.Released))
            {
                closed++;
                await CloseIssueAsync(task.Number, ct).ConfigureAwait(false);
            }
        }

        return closed;
    }

    /// <summary>Finds and closes in one step (the pool calls it after a fetch).</summary>
    public async Task<int> CloseReleasedAsync(CancellationToken ct = default) =>
        await CloseAsync(await FindAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    /// <summary>The final pull request into the base branch, when it is known and is a link.</summary>
    private string? FinalPullRequest()
    {
        try
        {
            return prLink?.Invoke() is { } link && Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? link : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task CloseIssueAsync(int number, CancellationToken ct)
    {
        if (issueCloser is null || intake is null)
        {
            return;
        }

        try
        {
            var config = intake();
            if (!config.CloseOnMerge || tasks.Get(number) is not { } task)
            {
                return;
            }

            await issueCloser.RunAsync(config, task, prLink?.Invoke() ?? string.Empty, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The task is closed already; the GitHub write-back is best effort.
        }
    }

    private async Task<string?> BaseRefAsync(CancellationToken ct)
    {
        var origin = $"origin/{baseBranch}";
        return await git.TryGetCommitAsync(origin, ct).ConfigureAwait(false) is not null ? origin
            : await git.TryGetCommitAsync(baseBranch, ct).ConfigureAwait(false) is not null ? baseBranch : null;
    }

    private static string Short(string sha) => sha.Length > 9 ? sha[..9] : sha;
}
