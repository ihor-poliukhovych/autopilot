using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Intake;
using Autopilot.Core.Pool;
using Autopilot.Core.Runs;
using Autopilot.Core.Sync;

namespace Autopilot.Core.Tasks;

/// <summary>
/// An open task whose work is already in the base branch: the task, its branch and the commit that reached the base.
/// <paramref name="PullRequestUrl"/> is set when the evidence is a merged pull request (ADR 0121) instead of the branch tip.
/// </summary>
public sealed record ReleasedTask(int Number, string Title, string Branch, string Sha, string? PullRequestUrl = null);

/// <summary>The result of closing one task with a merge lookup: whether it changed, the merged pull request recorded (or null), why the lookup was skipped (or null).</summary>
public sealed record CloseWithMergeResult(bool Changed, string? MergedPullRequest, string? LookupSkipped);

/// <summary>What the <c>released</c> event keeps of the finished work for the final comment (ADR 0138): what was done, how to check it, the changed files.</summary>
public sealed record ReleasedDetails(string? Summary, IReadOnlyList<string>? Testing, IReadOnlyList<string>? Files);

/// <summary>
/// Finds the open tasks whose work already reached the base branch (main) and closes them (task 623). A task is done
/// when its work is in main, not when the pool merges it into the pool branch: the test is that the tip of the task's
/// branch is an ancestor of <c>&lt;remote&gt;/&lt;base&gt;</c>, the gate passed, and the task is not parked, queued or running.
/// A draft that still waits for a person is never in the base, so it is never closed.
/// </summary>
public sealed class MergedTaskCloser(
    LocalTaskService tasks, RunStore runs, PoolStateStore state, PoolService pool, GitClient git, string baseBranch,
    Func<IReadOnlySet<string>>? running = null, GitHubIssueCloseOnMerge? issueCloser = null,
    Func<GithubIntakeConfig>? intake = null, Func<string?>? prLink = null, ITaskPullRequestSource? pullRequests = null,
    Func<ReleasedTask, CancellationToken, Task<ReleasedDetails?>>? details = null, string remote = "origin")
{
    /// <summary>Why the last pull request lookup fell back to the ancestor rule, or null (it worked or was not asked for).</summary>
    public string? PullRequestNote { get; private set; }

    /// <summary>The open tasks that are already in the base branch, in task order. Nothing is changed.</summary>
    /// <param name="lookupPullRequests">
    /// Ask the pull request source too (one list call for the whole project, and only when some task is still open
    /// after the ancestor rule). The released check passes true only when it fetched, so the lookup is as rare as the fetch.
    /// </param>
    public async Task<IReadOnlyList<ReleasedTask>> FindAsync(CancellationToken ct = default, bool lookupPullRequests = true)
    {
        PullRequestNote = null;
        var baseRef = await BaseRefAsync(ct).ConfigureAwait(false);

        var lastRuns = runs.LastRuns();
        var skip = new HashSet<string>(state.Parked().Select(p => p.WorkItemId), StringComparer.Ordinal);
        skip.UnionWith(pool.List().Select(e => e.WorkItemId));
        skip.UnionWith(state.Slots().Where(slot => slot.State == "running").Select(slot => slot.WorkItemId));
        skip.UnionWith(running?.Invoke() ?? new HashSet<string>());

        var found = new List<ReleasedTask>();
        var rest = new List<LocalTask>();
        foreach (var task in tasks.List().OrderBy(t => t.Number))
        {
            if (skip.Contains(task.Id))
            {
                continue;
            }

            if (baseRef is not null && lastRuns.TryGetValue(task.Id, out var run)
                && string.Equals(run.GateVerdict, "passed", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(run.Branch)
                && await git.TryGetCommitAsync(run.Branch, ct).ConfigureAwait(false) is { } tip
                && await git.IsAncestorAsync(tip, baseRef, ct).ConfigureAwait(false))
            {
                found.Add(new ReleasedTask(task.Number, task.Title, run.Branch, tip));
                continue;
            }

            rest.Add(task);
        }

        if (pullRequests is null || !lookupPullRequests || rest.Count == 0)
        {
            return found;
        }

        // ADR 0121: a merged pull request titled "#<number> " into the base counts too, unless one with such a title is still open.
        var listing = await pullRequests.ListAsync(baseBranch, ct).ConfigureAwait(false);
        if (listing.Failure is not null)
        {
            PullRequestNote = $"Pull request lookup skipped, using the git rule only: {listing.Failure}.";
            return found;
        }

        foreach (var task in rest)
        {
            var mine = listing.PullRequests.Where(pr => pr.IsFor(task.Number)).ToList();
            if (mine.Any(pr => pr.IsOpen) || mine.FirstOrDefault(pr => pr.IsMerged) is not { } merged)
            {
                continue;
            }

            var branch = lastRuns.TryGetValue(task.Id, out var last) ? last.Branch ?? string.Empty : string.Empty;
            found.Add(new ReleasedTask(task.Number, task.Title, branch, merged.MergeCommit ?? string.Empty, merged.Url));
        }

        return found.OrderBy(t => t.Number).ToList();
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
            var by = task.PullRequestUrl is null ? string.Empty : $" by the merged pull request {task.PullRequestUrl}";
            var commit = task.Sha.Length == 0 ? string.Empty : $" as {Short(task.Sha)}";
            tasks.AppendHistory(task.Number, "released", $"Released in {baseBranch}{commit}{by}.", task.Branch.Length == 0 ? null : task.Branch);

            // ADR 0110: "released" is written before "closed(released)"; a second call for the same commit records nothing new.
            var pullRequest = FinalPullRequest();
            var key = task.Sha.Length > 0 ? task.Sha : task.PullRequestUrl ?? string.Empty;
            var detail = await DetailsAsync(task, ct).ConfigureAwait(false);
            tasks.Events.Record(TaskEventNames.Released, task.Number, key,
                e => e with
                {
                    Summary = detail?.Summary,
                    Testing = detail?.Testing is { Count: > 0 } testing ? testing : null,
                    Files = detail?.Files is { Count: > 0 } files ? files : null,
                    Commit = task.Sha.Length == 0 ? null : task.Sha,
                    BaseBranch = baseBranch,
                    Branch = task.Branch.Length == 0 ? null : task.Branch,
                    PullRequest = pullRequest,
                    MergedPullRequest = task.PullRequestUrl,
                });
            if (tasks.Close(task.Number, "pool", TaskEventNames.CloseReasons.Released))
            {
                closed++;
                await CloseIssueAsync(task.Number, task.PullRequestUrl, ct).ConfigureAwait(false);
            }
        }

        return closed;
    }

    /// <summary>
    /// Closes one task and records its merge when it can be proven (#439): the merged pull request given in
    /// <paramref name="pullRequestUrl"/> (no lookup), else a merged pull request titled "#&lt;number&gt; " found by the same rule as
    /// <see cref="FindAsync"/>. The merge is written the way <see cref="CloseAsync"/> writes it (the <c>released</c> history line and
    /// event, then the close). With no proof, or when the lookup fails, the task still closes, with no merge recorded.
    /// </summary>
    public async Task<CloseWithMergeResult> CloseWithMergeAsync(int number, string? pullRequestUrl, string? author, CancellationToken ct = default)
    {
        var task = tasks.Get(number);
        if (task is null || task.Closed)
        {
            return new CloseWithMergeResult(tasks.Close(number, author), null, null);
        }

        ReleasedTask? proof = null;
        string? skipped = null;
        var branch = runs.LastRuns().TryGetValue(task.Id, out var last) ? last.Branch ?? string.Empty : string.Empty;
        if (pullRequestUrl is not null)
        {
            proof = new ReleasedTask(number, task.Title, branch, string.Empty, pullRequestUrl);
        }
        else if (pullRequests is null)
        {
            skipped = "no GitHub remote";
        }
        else
        {
            var listing = await pullRequests.ListAsync(baseBranch, ct).ConfigureAwait(false);
            if (listing.Failure is not null)
            {
                skipped = listing.Failure;
            }
            else
            {
                var mine = listing.PullRequests.Where(pr => pr.IsFor(number)).ToList();
                if (!mine.Any(pr => pr.IsOpen) && mine.FirstOrDefault(pr => pr.IsMerged) is { } merged)
                {
                    proof = new ReleasedTask(number, task.Title, branch, merged.MergeCommit ?? string.Empty, merged.Url);
                }
            }
        }

        if (proof is null)
        {
            return new CloseWithMergeResult(tasks.Close(number, author), null, skipped);
        }

        var closed = await CloseAsync([proof], ct).ConfigureAwait(false) > 0;
        return new CloseWithMergeResult(closed, proof.PullRequestUrl, null);
    }

    /// <summary>Finds and closes in one step (the pool calls it after a fetch).</summary>
    public async Task<int> CloseReleasedAsync(CancellationToken ct = default) =>
        await CloseAsync(await FindAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    /// <summary>The details for the final comment; null when none are wanted or reading them failed. Never stops the task from closing.</summary>
    private async Task<ReleasedDetails?> DetailsAsync(ReleasedTask task, CancellationToken ct)
    {
        if (details is null)
        {
            return null;
        }

        try
        {
            return await details(task, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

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

    private async Task CloseIssueAsync(int number, string? mergedPullRequest, CancellationToken ct)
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

            await issueCloser.RunAsync(config, task, mergedPullRequest ?? prLink?.Invoke() ?? string.Empty, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The task is closed already; the GitHub write-back is best effort.
        }
    }

    private async Task<string?> BaseRefAsync(CancellationToken ct)
    {
        var tracking = $"{remote}/{baseBranch}";
        return await git.TryGetCommitAsync(tracking, ct).ConfigureAwait(false) is not null ? tracking
            : await git.TryGetCommitAsync(baseBranch, ct).ConfigureAwait(false) is not null ? baseBranch : null;
    }

    private static string Short(string sha) => sha.Length > 9 ? sha[..9] : sha;
}
