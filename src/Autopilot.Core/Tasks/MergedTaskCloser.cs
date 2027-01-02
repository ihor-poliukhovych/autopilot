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
/// <param name="AlreadyClosed">The task was closed before its merge was found: only the merge is recorded.</param>
/// <param name="Into">The branch the work was found in when it is not the base branch (the task's release branch, ADR 0298); null means the base branch.</param>
public sealed record ReleasedTask(int Number, string Title, string Branch, string Sha, string? PullRequestUrl = null, bool AlreadyClosed = false, string? Into = null);

/// <summary>The result of closing one task with a merge lookup: whether it changed, the merged pull request recorded (or null), why the lookup was skipped (or null).</summary>
public sealed record CloseWithMergeResult(bool Changed, string? MergedPullRequest, string? LookupSkipped);

/// <summary>What the <c>released</c> event keeps of the finished work for the final comment (ADR 0138): what was done, how to check it, the changed files.</summary>
public sealed record ReleasedDetails(string? Summary, IReadOnlyList<string>? Testing, IReadOnlyList<string>? Files, IReadOnlyList<string>? Remaining = null, string? StopReason = null, bool ReviewNotRun = false);

/// <summary>
/// Finds the open tasks whose work already reached the base branch (main) and closes them. A task is done
/// when its work is in main, not when the pool merges it into the pool branch: the test is that the tip of the task's
/// branch is an ancestor of <c>&lt;remote&gt;/&lt;base&gt;</c>, the gate passed, and the task is not parked, queued or running.
/// A draft that still waits for a person is never in the base, so it is never closed.
/// </summary>
public sealed class MergedTaskCloser(
    LocalTaskService tasks, RunStore runs, PoolStateStore state, PoolService pool, GitClient git, string baseBranch,
    Func<IReadOnlySet<string>>? running = null, GitHubIssueCloseOnMerge? issueCloser = null,
    Func<GithubIntakeConfig>? intake = null, Func<string?>? prLink = null, ITaskPullRequestSource? pullRequests = null,
    Func<ReleasedTask, CancellationToken, Task<ReleasedDetails?>>? details = null, string remote = "origin",
    AutopilotConfig? naming = null, string? closedCheckedFile = null,
    Func<(string Ref, IReadOnlyList<IntegrationMerge> Merges)?>? integration = null,
    Func<LocalTask, string?>? releaseBranch = null)
{
    private readonly DecisionDeriver _decisions = new(runs, git, baseBranch, remote);

    /// <summary>Why the last pull request lookup fell back to the ancestor rule, or null (it worked or was not asked for).</summary>
    public string? PullRequestNote { get; private set; }

    /// <summary>
    /// The release-branch lookup every path that builds a closer for the released check passes, so each gives the same answer:
    /// the branch of the task's <c>release:</c> label, or null for a task without a release.
    /// </summary>
    public static Func<LocalTask, string?> ReleaseBranchLookup(AutopilotConfig config, string repositoryFolder)
    {
        var catalog = Config.ReleaseCatalog.For(config.Releases, repositoryFolder);
        return task => catalog.BranchOf(task.Labels, null);
    }

    /// <summary>The open tasks that are already in the base branch, in task order. Nothing is changed.</summary>
    /// <param name="lookupPullRequests">
    /// Ask the pull request source too (one list call for the whole project, and only when some task is still open
    /// after the ancestor rule). The released check passes true only when it fetched, so the lookup is as rare as the fetch.
    /// </param>
    /// <param name="includeClosed">
    /// Also look up, once each, the tasks that were closed with no merge recorded (only the released check does). They come
    /// back with <see cref="ReleasedTask.AlreadyClosed"/> set.
    /// </param>
    public async Task<IReadOnlyList<ReleasedTask>> FindAsync(CancellationToken ct = default, bool lookupPullRequests = true, bool includeClosed = false)
    {
        PullRequestNote = null;
        var baseRef = await BaseRefAsync(ct).ConfigureAwait(false);

        var lastRuns = runs.LastRuns();
        // A parked entry from before the task's last run is stale (that run ended as published or merged without removing it);
        // only an entry written during or after the last run holds the task back.
        var skip = new HashSet<string>(
            state.Parked().Where(p => !lastRuns.TryGetValue(p.WorkItemId, out var last) || p.ParkedAt >= last.StartedAt).Select(p => p.WorkItemId),
            StringComparer.Ordinal);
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

            if (lastRuns.TryGetValue(task.Id, out var run)
                && string.Equals(run.GateVerdict, "passed", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(run.Branch)
                && await git.TryGetCommitAsync(run.Branch, ct).ConfigureAwait(false) is { } tip)
            {
                // ADR 0298: a task built from a release branch is released once its work is in that branch, or in the base.
                var into = await ContainingBranchAsync(task, tip, baseRef, ct).ConfigureAwait(false);
                if (into is not null)
                {
                    found.Add(new ReleasedTask(task.Number, task.Title, run.Branch, tip, Into: into == baseBranch ? null : into));
                    continue;
                }
            }

            rest.Add(task);
        }

        if (pullRequests is null || !lookupPullRequests)
        {
            return found;
        }

        var closed = includeClosed ? ClosedToCheck() : [];
        if (rest.Count == 0 && closed.Count == 0)
        {
            return found;
        }

        // ADR 0121: a merged pull request of the task into the base counts too, unless one is still open.
        var listing = await pullRequests.ListAsync(baseBranch, false, ct).ConfigureAwait(false);
        if (listing.Failure is not null)
        {
            PullRequestNote = $"Pull request lookup skipped, using the git rule only: {listing.Failure}.";
            return found;
        }

        var matcher = Matcher();
        var notes = new List<string>();
        var checkedNow = new List<int>();
        foreach (var task in rest.Concat(closed))
        {
            var branch = lastRuns.TryGetValue(task.Id, out var last) ? last.Branch ?? string.Empty : string.Empty;
            var match = matcher.For(task, branch, listing.PullRequests, anySegment: task.Closed);
            if (match.Ambiguity is { } why)
            {
                notes.Add($"Pull request lookup: {why}.");
            }

            if (match.Merged is { } merged)
            {
                found.Add(new ReleasedTask(task.Number, task.Title, branch, merged.MergeCommit ?? string.Empty, merged.Url, task.Closed));
            }
            else if (task.Closed && !match.Open)
            {
                checkedNow.Add(task.Number);
            }
        }

        PullRequestNote = notes.Count == 0 ? null : string.Join(Environment.NewLine, notes);
        MarkChecked(checkedNow);
        return found.OrderBy(t => t.Number).ToList();
    }

    /// <summary>The release branch of the task, or null for a task without a release or one whose release branch is the base.</summary>
    private string? ReleaseBranchOf(LocalTask task) =>
        releaseBranch?.Invoke(task) is { Length: > 0 } b && !string.Equals(b, baseBranch, StringComparison.Ordinal) ? b : null;

    /// <summary>
    /// The branches of the releases that open tasks were built from: a task that is not closed, whose last run has a branch,
    /// and whose release has a branch other than the base. The released check fetches only these besides the base.
    /// </summary>
    public IReadOnlyList<string> OpenReleaseBranches()
    {
        if (releaseBranch is null)
        {
            return [];
        }

        var lastRuns = runs.LastRuns();
        return tasks.List().Where(t => lastRuns.TryGetValue(t.Id, out var run) && !string.IsNullOrEmpty(run.Branch))
            .Select(ReleaseBranchOf).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
    }

    // The release branch first (its remote copy, else the local one), then the base; the name of the branch that holds the tip, or null.
    private async Task<string?> ContainingBranchAsync(LocalTask task, string tip, string? baseRef, CancellationToken ct)
    {
        if (ReleaseBranchOf(task) is { } release)
        {
            var tracking = $"{remote}/{release}";
            var releaseRef = await git.TryGetCommitAsync(tracking, ct).ConfigureAwait(false) is not null ? tracking
                : await git.TryGetCommitAsync(release, ct).ConfigureAwait(false) is not null ? release : null;
            if (releaseRef is not null && await git.IsAncestorAsync(tip, releaseRef, ct).ConfigureAwait(false))
            {
                return release;
            }
        }

        return baseRef is not null && await git.IsAncestorAsync(tip, baseRef, ct).ConfigureAwait(false) ? baseBranch : null;
    }

    private TaskPullRequestMatcher Matcher() => new(naming ?? new AutopilotConfig(), tasks.List(includeClosed: true));

    /// <summary>
    /// The closed tasks whose merge is still unknown and was not looked for yet: no <c>released</c> event, not merged by the
    /// pool, not closed as split or duplicate, not queued or running, not a group.
    /// </summary>
    private List<LocalTask> ClosedToCheck()
    {
        if (closedCheckedFile is null)
        {
            return [];
        }

        var done = CheckedNumbers();
        var events = tasks.Events.Since(DateTimeOffset.MinValue);
        done.UnionWith(events.Where(e => e.TaskNumber is not null && (e.Event == TaskEventNames.Released
            || (e.Event == TaskEventNames.Closed && e.Reason is TaskEventNames.CloseReasons.Split or TaskEventNames.CloseReasons.Duplicate)))
            .Select(e => e.TaskNumber!.Value));
        var busy = new HashSet<string>(pool.List().Select(e => e.WorkItemId), StringComparer.Ordinal);
        busy.UnionWith(state.Slots().Where(slot => slot.State == "running").Select(slot => slot.WorkItemId));
        busy.UnionWith(running?.Invoke() ?? new HashSet<string>());
        var all = tasks.List(includeClosed: true);
        var groups = all.Where(t => t.ParentNumber is not null).Select(t => t.ParentNumber!.Value).ToHashSet();
        return all.Where(t => t.Closed && !done.Contains(t.Number) && !groups.Contains(t.Number) && !busy.Contains(t.Id)).ToList();
    }

    private HashSet<int> CheckedNumbers()
    {
        try
        {
            return File.Exists(closedCheckedFile)
                ? File.ReadAllLines(closedCheckedFile).Select(line => int.TryParse(line, out var n) ? n : 0).ToHashSet()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private void MarkChecked(IReadOnlyList<int> numbers)
    {
        if (closedCheckedFile is null || numbers.Count == 0)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(closedCheckedFile)!);
            File.AppendAllLines(closedCheckedFile, numbers.Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without the file the next check only looks these tasks up again.
        }
    }

    /// <summary>Closes the given tasks with the event "Released in main as &lt;sha&gt;". Returns how many it closed.</summary>
    public int Close(IEnumerable<ReleasedTask> released) => CloseAsync(released).GetAwaiter().GetResult();

    /// <summary>
    /// Closes the given tasks. With <c>intake.github.closeOnMerge</c> on, the GitHub issue of a closed task is then
    /// commented and closed; a failure there is logged by the service and never stops the task from closing.
    /// </summary>
    public async Task<int> CloseAsync(IEnumerable<ReleasedTask> released, CancellationToken ct = default)
    {
        var closed = 0;
        foreach (var task in released)
        {
            var by = task.PullRequestUrl is null ? string.Empty : $" by the merged pull request {task.PullRequestUrl}";
            var commit = task.Sha.Length == 0 ? string.Empty : $" as {CommitId.Short(task.Sha, 9)}";
            var into = task.Into ?? baseBranch;
            tasks.AppendHistory(task.Number, "released", $"Released in {into}{commit}{by}.", task.Branch.Length == 0 ? null : task.Branch);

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
                    Remaining = detail?.Remaining is { Count: > 0 } remaining ? remaining : null,
                    StopReason = detail?.StopReason,
                    ReviewNotRun = detail?.ReviewNotRun == true ? true : null,
                    Commit = task.Sha.Length == 0 ? null : task.Sha,
                    BaseBranch = into,
                    Branch = task.Branch.Length == 0 ? null : task.Branch,
                    PullRequest = pullRequest,
                    MergedPullRequest = task.PullRequestUrl,
                });
            await DeriveAsync(() => tasks.Get(task.Number) is { } found ? _decisions.RecordMergedAsync(found.Id, ct) : System.Threading.Tasks.Task.FromResult<DecisionSource?>(null)).ConfigureAwait(false);
            if (tasks.Close(task.Number, "pool", TaskEventNames.CloseReasons.Released))
            {
                closed++;
                await CloseIssueAsync(task.Number, task.PullRequestUrl, ct).ConfigureAwait(false);
            }
        }

        return closed;
    }

    /// <summary>
    /// Closes one task and records its merge when it can be proven: the merged pull request given in
    /// <paramref name="pullRequestUrl"/> (no lookup), else the task's merged pull request (<see cref="TaskPullRequestMatcher"/>). The merge is written the way <see cref="CloseAsync"/> writes it (the <c>released</c> history line and
    /// event, then the close). With no proof, or when the lookup fails, the task still closes, with no merge recorded.
    /// </summary>
    public async Task<CloseWithMergeResult> CloseWithMergeAsync(int number, string? pullRequestUrl, string? author, CancellationToken ct = default)
    {
        var task = tasks.Get(number);
        if (task is null || task.Closed)
        {
            return new CloseWithMergeResult(tasks.Close(number, author), null, null);
        }

        // A head already in the local base branch is merged, whatever its pull request says.
        await DeriveAsync(() => _decisions.RecordMergedIfOnLocalBaseAsync(task.Id, ct)).ConfigureAwait(false);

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
            var listing = await pullRequests.ListAsync(baseBranch, false, ct).ConfigureAwait(false);
            if (listing.Failure is not null)
            {
                skipped = listing.Failure;
            }
            else
            {
                var match = Matcher().For(task, branch, listing.PullRequests, anySegment: true);
                skipped = match.Ambiguity;
                if (match.Merged is { } merged)
                {
                    proof = new ReleasedTask(number, task.Title, branch, merged.MergeCommit ?? string.Empty, merged.Url);
                }
            }
        }

        if (proof is null)
        {
            // With no merge proof and a lookup that worked (or no pull request source to ask), the branch never reached the base:
            // the person closed the change instead of taking it. A failed lookup proves nothing, so it records nothing.
            if (skipped is null || pullRequests is null)
            {
                await DeriveAsync(async () => await _decisions.RecordClosedUnmergedAsync(task.Id, ct).ConfigureAwait(false) ? DecisionSource.ClosedUnmerged : null).ConfigureAwait(false);
            }

            return new CloseWithMergeResult(tasks.Close(number, author), null, skipped);
        }

        var closed = await CloseAsync([proof], ct).ConfigureAwait(false) > 0;
        return new CloseWithMergeResult(closed, proof.PullRequestUrl, null);
    }

    /// <summary>Finds and closes in one step (the pool calls it after a fetch).</summary>
    public async Task<int> CloseReleasedAsync(CancellationToken ct = default)
    {
        var closed = await CloseAsync(await FindAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        await ScanIntegrationAsync(ct).ConfigureAwait(false);
        return closed;
    }

    /// <summary>Records the tasks taken out of the integration branch or reverted in it as decisions. Best effort.</summary>
    public async Task ScanIntegrationAsync(CancellationToken ct = default)
    {
        if (integration?.Invoke() is not { } current)
        {
            return;
        }

        try
        {
            await _decisions.ScanIntegrationAsync(current.Ref, current.Merges, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The decision is a statistic: a git failure never stops tasks from closing.
        }
    }

    // A decision worked out from git is a statistic: it never stops the task from closing.
    private static async System.Threading.Tasks.Task DeriveAsync(Func<System.Threading.Tasks.Task<DecisionSource?>> derive)
    {
        try
        {
            await derive().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Nothing is recorded; the person can still run autopilot decide.
        }
    }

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

}
