using System.Globalization;
using System.Text;
using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Process;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Pool;

public sealed record IntegrationMerge(string WorkItemId, string TaskBranch, string Commit, DateTimeOffset MergedAt);

/// <summary>The outcome of the person-triggered final merge; <see cref="Message"/> says why it was refused.</summary>
public sealed record FinalMergeResult(bool Merged, string Message);

/// <summary>The task ids carried into a new integration branch and the ones put back in the pool (with why).</summary>
public sealed record IntegrationCarryReport(IReadOnlyList<string> Carried, IReadOnlyList<(string WorkItemId, string Reason)> PutBack)
{
    public static IntegrationCarryReport Empty { get; } = new([], []);
}

/// <summary>
/// The integration branch is checked out in a folder that is not the pool's (a person opened it in a worktree of their
/// own), so git will not let the pool move it (ADR 0051). It says nothing about the task: the pool keeps the gated
/// head and only merges again once the folder is on another branch.
/// </summary>
public sealed class IntegrationBranchBusyException(string branch, string folder) : GitException(Text(branch, folder))
{
    public string Branch { get; } = branch;

    public string Folder { get; } = folder;

    public static string Text(string branch, string folder) =>
        $"The integration branch {branch} is checked out in {folder}. Switch that folder to another branch, then try again.";
}

/// <summary>
/// With <c>gate.scope</c> "ci" the pull request of the task is not green (red, still running, or no checks): the pool does not merge it
/// (ADR 0236). It says nothing against the task; the gated head is kept and the merge is tried again later, like a busy branch.
/// </summary>
public sealed class MergeClaimUnconfirmedException(string workItemId)
    : Exception($"The claim on task {workItemId} in the task source cannot be confirmed after the merge was checked, so it is not merged yet.");

/// <summary>ADR 0236: the pull request's CI is not green, so the merge waits.</summary>
public sealed class CiNotGreenException(string taskBranch, PullRequests.CiStatus status)
    : GitException($"Task branch {taskBranch} is not merged: {status.Detail}. With gate.scope \"ci\" the full test suite runs in CI on the pull request, and the pool merges only when it is green.")
{
    public PullRequests.CiStatus Status { get; } = status;
}

public sealed record IntegrationInfo(bool Enabled, string? Branch, string BaseBranch, IReadOnlyList<IntegrationMerge> Merges, string? FinalPrUrl, bool Draft = true);

/// <summary>The stored integration branch is <paramref name="Behind"/> commits behind its base branch.</summary>
public sealed record IntegrationStaleness(string Branch, string BaseBranch, int Behind, bool LeftOver, string CommandSuffix = "")
{
    /// <summary>The warning a pool run, a triage and doctor show: the distance, the reason when known, and the two ways out.</summary>
    public string Message =>
        $"The integration branch {Branch} is {Behind} commit(s) behind {BaseBranch}."
        + (LeftOver ? $" Every task merged into it has already reached {BaseBranch}, so it is left over from an earlier cycle." : string.Empty)
        + $" Run \"pool integration catch-up{CommandSuffix}\" to merge {BaseBranch} into it, or \"pool integration new{CommandSuffix}\" to start a new branch.";
}

/// <summary>
/// How the local integration branch and its remote copy compare (ADR 0124). <see cref="RemoteBranchExists"/> is false
/// when the branch was never pushed; <see cref="LocalOnlyTasks"/> are the tasks whose merge commit the remote copy lacks.
/// </summary>
public sealed record IntegrationRemoteState(string Remote, string Branch, bool RemoteBranchExists, int Ahead, int Behind, IReadOnlyList<string> LocalOnlyTasks)
{
    public bool InSync => RemoteBranchExists && Ahead == 0 && Behind == 0;

    /// <summary>Both sides have commits the other lacks: a plain push is refused and the pool pushes nothing.</summary>
    public bool Diverged => Ahead > 0 && Behind > 0;

    private string Tasks => LocalOnlyTasks.Count == 0 ? string.Empty
        : $" {LocalOnlyTasks.Count} task(s) merged here are not on {Remote}: {string.Join(", ", LocalOnlyTasks)}.";

    /// <summary>The sentence a pool run, doctor and the Pool page show; empty when the two are equal.</summary>
    public string Message =>
        InSync ? string.Empty
        : !RemoteBranchExists ? $"The integration branch {Branch} is not on {Remote} yet." + Tasks
        : Diverged ? $"The integration branch {Branch} has diverged from {Remote}/{Branch}: {Ahead} commit(s) only here, {Behind} commit(s) only there." + Tasks + " The pool does not push it; merge the remote commits into it by hand."
        : Behind > 0 ? $"{Remote}/{Branch} has {Behind} commit(s) that the local integration branch lacks. The pool does not push or overwrite it; merge them in by hand."
        : $"The integration branch {Branch} is {Ahead} commit(s) ahead of {Remote}/{Branch}." + Tasks + " The next pool merge pushes it.";
}

/// <summary>The stored integration branch of one release (ADR 0102).</summary>
public sealed record StoredReleaseBranch(string Release, string Branch, string BaseBranch);

/// <summary>
/// The integration branch: task branches start from it and are merged into it after build and tests pass, so
/// the next task builds on the last one while a person has merged nothing. It never touches the base branch.
/// A person reviews the one final PR from the integration branch to the base branch and triggers its merge; the
/// merge is bound to the head commit recorded at review (<see cref="RecordReviewAsync"/>, <see cref="MergeFinalPrAsync"/>).
/// </summary>
public sealed class IntegrationService(
    Workspace.Workspace workspace,
    string projectKey,
    GitClient git,
    AutopilotConfig config,
    string worktreeRoot,
    Func<string, CancellationToken, Task<(bool Ok, string Message)>>? verify = null,
    string? release = null,
    string? releaseBranch = null)
{
    public const string WorktreeName = "@integration";

    /// <summary>The start of the message of a merge whose build or tests failed; the task id follows (the regression check reads it to tell the kind of regression).</summary>
    public const string VerifyFailedPrefix = "Build or tests failed after merging task";

    private readonly SemaphoreSlim _mergeGate = new(1, 1);

    private static readonly string[] NeverMergedInto = ["main", "master"];

    private readonly Func<string, CancellationToken, Task<(bool Ok, string Message)>> _verify = verify ?? ((path, ct) => BuildAndTestAsync(config, path, ct, Local.ProjectPaths.SetupCacheFolder(git.RepositoryPath)));

    public bool Enabled => config.Pool.Integration.Enabled;

    /// <summary>Where the CI checks of a task's pull request are read, used only when <c>gate.scope</c> is "ci" (ADR 0236). Null counts as no checks.</summary>
    public PullRequests.ICiChecksSource? CiChecks { get; init; }

    /// <summary>Builds the client of the HTTP task source for the claim check before a merge. Null: the real network. A test gives a fake.</summary>
    public Func<HttpIntakeConfig, Intake.HttpTaskSourceClient>? SourceClients { get; init; }

    /// <summary>
    /// ADR 0102: true when this service keeps the integration branch of one release, cut from that release's
    /// branch. Its row lives in <c>pool_integration_release</c>; the project-level row of <c>pool_integration</c> is never touched.
    /// </summary>
    public bool IsReleaseScoped => !string.IsNullOrWhiteSpace(release) && !string.IsNullOrWhiteSpace(releaseBranch);

    /// <summary>The release this service is scoped to, or null for the project-level ("no release") branch.</summary>
    public string? Release => IsReleaseScoped ? release!.Trim() : null;

    public string BaseBranch => IsReleaseScoped
        ? releaseBranch!.Trim()
        : string.IsNullOrWhiteSpace(config.Pool.Integration.BaseBranch) ? config.BaseBranch : config.Pool.Integration.BaseBranch!;

    private const string ReleaseTable = "pool_integration_release";

    /// <summary>Every release of the project that has an integration branch, by name.</summary>
    public static IReadOnlyList<StoredReleaseBranch> StoredReleases(Workspace.Workspace workspace, string projectKey)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => new StoredReleaseBranch(r.GetString(0), r.GetString(1), r.GetString(2)),
            $"SELECT release, branch, base_branch FROM {ReleaseTable} WHERE project_key = $k ORDER BY release", ("$k", projectKey));
    }

    /// <summary>Task ids merged into the project's integration branch or a release's one: their change travels in the final pull request.</summary>
    public static IReadOnlySet<string> IntegratedTaskIds(Workspace.Workspace workspace, string projectKey, GitClient git, AutopilotConfig config, string worktreeRoot)
    {
        var ids = new HashSet<string>(new IntegrationService(workspace, projectKey, git, config, worktreeRoot).Info().Merges.Select(m => m.WorkItemId), StringComparer.Ordinal);
        foreach (var stored in StoredReleases(workspace, projectKey))
        {
            if (ForRelease(workspace, projectKey, git, config, worktreeRoot, stored.Release) is { } service)
            {
                ids.UnionWith(service.Info().Merges.Select(m => m.WorkItemId));
            }
        }

        return ids;
    }

    /// <summary>
    /// The service a person works with (<c>pool integration --release</c> and the Pool page): the project-level branch for
    /// no name or "none", else the release's own. A release that left the settings is still found by its stored branch.
    /// Null for a name that is neither.
    /// </summary>
    public static IntegrationService? ForRelease(Workspace.Workspace workspace, string projectKey, GitClient git, AutopilotConfig config, string worktreeRoot, string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || string.Equals(name.Trim(), ReleaseCatalog.None, StringComparison.OrdinalIgnoreCase))
        {
            return new IntegrationService(workspace, projectKey, git, config, worktreeRoot);
        }

        var stored = StoredReleases(workspace, projectKey).FirstOrDefault(r => string.Equals(r.Release, name.Trim(), StringComparison.OrdinalIgnoreCase));
        var defined = new ReleaseCatalog(config.Releases).Find(name);
        var releaseName = stored?.Release ?? defined?.Name;
        var from = defined?.Branch ?? stored?.BaseBranch;
        return releaseName is null || from is null ? null : new IntegrationService(workspace, projectKey, git, config, worktreeRoot, null, releaseName, from);
    }

    /// <summary>True for a name <see cref="ReleaseBranchName"/> made: such a branch holds release work.</summary>
    private static bool IsReleaseBranchName(string branch) =>
        System.Text.RegularExpressions.Regex.IsMatch(branch, "^" + IntegrationConfig.BranchPrefix + @"\d{8}-release-");

    /// <summary>What a person adds to a <c>pool integration</c> command to reach this branch.</summary>
    private string CommandSuffix => IsReleaseScoped ? $" --release \"{Release}\"" : string.Empty;

    /// <summary>The name of a release's integration branch: <c>integration/&lt;date&gt;-release-&lt;name&gt;</c>.</summary>
    public static string ReleaseBranchName(string releaseName, DateTimeOffset now)
    {
        var safe = new string([.. releaseName.Trim().Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '-')]);
        // The other rules of git check-ref-format: no "..", no "." at the end, no ".lock" ending.
        while (safe.Contains("..", StringComparison.Ordinal))
        {
            safe = safe.Replace("..", "-", StringComparison.Ordinal);
        }

        safe = safe.Trim('.', '-');
        while (safe.EndsWith(".lock", StringComparison.Ordinal))
        {
            safe = safe[..^".lock".Length].Trim('.', '-');
        }

        if (safe.Length == 0)
        {
            safe = "release";
        }

        return IntegrationConfig.BranchPrefix + now.ToLocalTime().ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "-release-" + safe;
    }

    /// <summary>The branch name for a new integration branch: the configured one, with <c>{date}</c> filled in, or <c>integration/{date}</c>.</summary>
    public string NewBranchName(DateTimeOffset now) => BranchNameFor(config.Pool.Integration, now);

    /// <summary>The name a pool run of one task group gets: the usual name with <c>-group-&lt;id&gt;</c> added, so two groups never share a branch.</summary>
    public static string GroupBranchName(IntegrationConfig integration, int groupId, DateTimeOffset now) =>
        BranchNameFor(integration, now) + "-group-" + groupId.ToString(CultureInfo.InvariantCulture);

    private static string BranchNameFor(IntegrationConfig integration, DateTimeOffset now)
    {
        var template = string.IsNullOrWhiteSpace(integration.Branch) ? IntegrationConfig.BranchPrefix + "{date}" : integration.Branch!.Trim();
        return template.Replace("{date}", now.ToLocalTime().ToString("yyyyMMdd", CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    /// <summary>
    /// The preflight of ADR 0051: null when the pool can move the integration branch, else the sentence that names the
    /// branch and the folder that has it checked out. Null too when integration is off or there is no branch yet.
    /// </summary>
    public async Task<string?> CheckedOutElsewhereAsync(CancellationToken ct)
    {
        if (!Enabled || CurrentBranch() is not { } branch)
        {
            return null;
        }

        return await BusyFolderAsync(branch, ct).ConfigureAwait(false) is { } folder ? IntegrationBranchBusyException.Text(branch, folder) : null;
    }

    private Task<string?> BusyFolderAsync(string branch, CancellationToken ct) => BusyFolderAsync(git, branch, worktreeRoot, ct);

    /// <summary>
    /// The first folder that has the branch checked out and is not one of the pool's own merge checkouts under
    /// <paramref name="worktreeRoot"/> (those are detached anyway), or null. Read only; doctor uses it too.
    /// </summary>
    public static async Task<string?> BusyFolderAsync(GitClient git, string branch, string worktreeRoot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(git);
        string[] own = [Path.Combine(worktreeRoot, WorktreeName), Path.Combine(worktreeRoot, WorktreeName + "-check")];
        return (await git.WorktreesOfBranchAsync(branch, ct).ConfigureAwait(false))
            .FirstOrDefault(folder => !own.Any(o => Paths.SamePathComparer.Same(o, folder)));
    }

    /// <summary>The stored branch of this project, or null before the first pool run.</summary>
    public string? CurrentBranch()
    {
        if (!IsReleaseScoped)
        {
            return StoredBranch(workspace, projectKey);
        }

        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetString(0), $"SELECT branch FROM {ReleaseTable} WHERE project_key = $k AND release = $r", ("$k", projectKey), ("$r", Release)).FirstOrDefault();
    }

    /// <summary>The stored integration branch of a project, or null before the first pool run. Needs no git or config.</summary>
    public static string? StoredBranch(Workspace.Workspace workspace, string projectKey)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetString(0), "SELECT branch FROM pool_integration WHERE project_key = $k", ("$k", projectKey)).FirstOrDefault();
    }

    /// <summary>
    /// Makes sure the integration branch exists, creating it from the base branch the first time, and returns its name.
    /// Returns null when integration is switched off. A stored branch always wins; <paramref name="newBranchName"/> (a group run) only names a branch created now.
    /// </summary>
    public async Task<string?> EnsureBranchAsync(DateTimeOffset now, CancellationToken ct, string? newBranchName = null)
    {
        if (!Enabled)
        {
            return null;
        }

        var branch = CurrentBranch();
        if (branch is null)
        {
            // No stored branch (first run, or after "pool integration new"): a name that is already taken is an earlier
            // branch this run must not continue, so it gets the first free "-2", "-3", ... so an unfinished earlier branch is never reused.
            branch = await FreeNameAsync(IsReleaseScoped ? ReleaseBranchName(Release!, now) : string.IsNullOrWhiteSpace(newBranchName) ? NewBranchName(now) : newBranchName.Trim(), ct).ConfigureAwait(false);
        }

        Guard(branch);
        LastCarry = IntegrationCarryReport.Empty;
        var created = false;
        var exists = await git.BranchExistsAsync(branch, ct).ConfigureAwait(false);
        if (exists && await BusyFolderAsync(branch, ct).ConfigureAwait(false) is { } busy)
        {
            // ADR 0051: said at the start, not after an hour of implement, review and gate, when the merge would find it.
            throw new IntegrationBranchBusyException(branch, busy);
        }

        if (!exists)
        {
            // <remote>/<base> when the local base branch is only behind it, so the branch never starts from old code.
            var baseRef = (await git.ResolveBaseAsync(BaseBranch, config.Remote, ct).ConfigureAwait(false))?.Branch
                ?? throw new GitException($"The base branch \"{BaseBranch}\" does not exist, so the integration branch cannot be created from it.");
            await git.CreateBranchAsync(branch, baseRef.Commit, ct).ConfigureAwait(false);
            await PushNewBranchAsync(branch, ct).ConfigureAwait(false);
            created = true;
        }

        using (var connection = workspace.Open())
        {
            if (created)
            {
                // A new branch may take the name of an earlier one (same day, same release): what was merged into that one is
                // not in this one. The rows are kept under a name no branch can have (':' is not allowed in a ref).
                Db.Execute(connection, "UPDATE pool_integration_merges SET branch = $closed || branch WHERE project_key = $k AND branch = $b",
                    ("$closed", $"closed:{Db.Stamp(now)}:"), ("$k", projectKey), ("$b", branch));
            }

            if (IsReleaseScoped)
            {
                Db.Execute(connection, $"INSERT OR IGNORE INTO {ReleaseTable} (project_key, release, branch, base_branch, created_at) VALUES ($k, $r, $b, $base, $t)",
                    ("$k", projectKey), ("$r", Release), ("$b", branch), ("$base", BaseBranch), ("$t", Db.Stamp(now)));
            }
            else
            {
                Db.Execute(connection, "INSERT OR IGNORE INTO pool_integration (project_key, branch, base_branch, created_at) VALUES ($k, $b, $base, $t)",
                    ("$k", projectKey), ("$b", branch), ("$base", BaseBranch), ("$t", Db.Stamp(now)));
            }

            // A release branch starts from its release branch: what an earlier project-level branch holds is not carried into it.
            if (created && !IsReleaseScoped)
            {
                // Set in the same step as the branch row: a carry that stops partway is finished by the next run.
                Db.Execute(connection, "INSERT OR IGNORE INTO pool_integration_carry_pending (project_key, branch) VALUES ($k, $b)", ("$k", projectKey), ("$b", branch));
            }
        }

        if (!IsReleaseScoped && (created || CarryPending(branch)))
        {
            var baseCommit = (await git.ResolveBaseAsync(BaseBranch, config.Remote, ct).ConfigureAwait(false))?.Branch?.Commit
                ?? throw new GitException($"The base branch \"{BaseBranch}\" does not exist, so the tasks of an earlier integration branch cannot be carried.");
            LastCarry = await CarryUnreachedAsync(branch, baseCommit, now, ct).ConfigureAwait(false);
            using var connection = workspace.Open();
            Db.Execute(connection, "DELETE FROM pool_integration_carry_pending WHERE project_key = $k AND branch = $b", ("$k", projectKey), ("$b", branch));
        }

        return branch;
    }

    /// <summary>The name itself when no local branch and no remote-tracking branch has it, else the first free <c>name-2</c>, <c>name-3</c>, ...</summary>
    private async Task<string> FreeNameAsync(string name, CancellationToken ct)
    {
        for (var n = 1; ; n++)
        {
            var candidate = n == 1 ? name : $"{name}-{n.ToString(CultureInfo.InvariantCulture)}";
            if (!await git.BranchExistsAsync(candidate, ct).ConfigureAwait(false)
                && await git.TryGetCommitAsync($"refs/remotes/{config.Remote}/{candidate}", ct).ConfigureAwait(false) is null)
            {
                return candidate;
            }
        }
    }

    /// <summary>The tasks recorded as merged into the stored project-level branch, with their merge commits. Needs no git or config.</summary>
    public static IReadOnlyList<IntegrationMerge> StoredMerges(Workspace.Workspace workspace, string projectKey)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => new IntegrationMerge(r.GetString(0), r.GetString(1), r.GetString(2), Db.ParseStamp(r.GetString(3))),
            "SELECT m.work_item_id, m.task_branch, m.commit_sha, m.merged_at FROM pool_integration_merges m JOIN pool_integration i ON i.project_key = m.project_key AND i.branch = m.branch WHERE m.project_key = $k ORDER BY m.id", ("$k", projectKey));
    }

    /// <summary>The commits recorded when tasks were merged into the stored project-level branch. Needs no git or config.</summary>
    public static IReadOnlyList<string> StoredMergeCommits(Workspace.Workspace workspace, string projectKey)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetString(0),
            "SELECT m.commit_sha FROM pool_integration_merges m JOIN pool_integration i ON i.project_key = m.project_key AND i.branch = m.branch WHERE m.project_key = $k", ("$k", projectKey));
    }

    /// <summary>
    /// How far the stored integration branch is behind its base branch. Null when integration is off, there is no
    /// branch, the branch or the base is gone, or the branch holds everything the base has. Read only; nothing is merged.
    /// </summary>
    public async Task<IntegrationStaleness?> StalenessAsync(CancellationToken ct)
    {
        if (!Enabled || CurrentBranch() is not { } branch)
        {
            return null;
        }

        var merged = Info().Merges.Select(m => m.Commit).ToList();
        return await StalenessAsync(git, config.Remote, branch, BaseBranch, merged, CommandSuffix, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The same check for a caller that has only the stored branch (doctor). <paramref name="mergedCommits"/> are the commits the
    /// pool recorded when it merged tasks into the branch: when every one of them is already in the base branch, the branch is
    /// left over from an earlier cycle.
    /// </summary>
    public static async Task<IntegrationStaleness?> StalenessAsync(GitClient git, string remote, string branch, string baseBranch, IReadOnlyList<string> mergedCommits, string commandSuffix, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(git);
        if (!await git.BranchExistsAsync(branch, ct).ConfigureAwait(false)
            || (await git.ResolveBaseAsync(baseBranch, remote, ct).ConfigureAwait(false))?.Branch?.Commit is not { } baseCommit)
        {
            return null;
        }

        var behind = await git.CountCommitsAsync("refs/heads/" + branch, baseCommit, ct).ConfigureAwait(false);
        if (behind == 0)
        {
            return null;
        }

        var leftOver = mergedCommits.Count > 0;
        foreach (var commit in mergedCommits)
        {
            if (!await git.IsAncestorAsync(commit, baseCommit, ct).ConfigureAwait(false))
            {
                leftOver = false;
                break;
            }
        }

        return new IntegrationStaleness(branch, baseBranch, behind, leftOver, commandSuffix);
    }

    /// <summary>
    /// Merges the base branch into the integration branch, on a detached checkout with the usual build and test check, and moves
    /// the branch only when the check passed. A conflict or a failed check leaves the branch as it was.
    /// </summary>
    public async Task<IntegrationResult> CatchUpAsync(CancellationToken ct)
    {
        var branch = CurrentBranch() ?? throw new GitException("There is no integration branch yet.");
        Guard(branch);
        if (!await git.BranchExistsAsync(branch, ct).ConfigureAwait(false))
        {
            throw new GitException($"The integration branch \"{branch}\" does not exist in git.");
        }

        var baseCommit = (await git.ResolveBaseAsync(BaseBranch, config.Remote, ct).ConfigureAwait(false))?.Branch?.Commit
            ?? throw new GitException($"The base branch \"{BaseBranch}\" does not exist, so it cannot be merged into {branch}.");
        await _mergeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var worktree = Path.Combine(worktreeRoot, WorktreeName);
            await RemoveAsync(worktree).ConfigureAwait(false);
            if (await BusyFolderAsync(branch, ct).ConfigureAwait(false) is { } checkout)
            {
                throw new IntegrationBranchBusyException(branch, checkout);
            }

            var before = await git.GetCommitAsync(branch, ct).ConfigureAwait(false);
            if (await git.IsAncestorAsync(baseCommit, before, ct).ConfigureAwait(false))
            {
                return new IntegrationResult(true, $"{branch} already contains {BaseBranch}; nothing to merge.");
            }

            var behind = await git.CountCommitsAsync(before, baseCommit, ct).ConfigureAwait(false);
            await git.AddDetachedWorktreeAsync(worktree, before, ct).ConfigureAwait(false);
            try
            {
                var (head, conflicts) = await git.MergeNoFastForwardWithConflictsAsync(worktree, baseCommit, $"chore: merge {BaseBranch} into {branch}", ct).ConfigureAwait(false);
                if (head is null)
                {
                    var named = conflicts.Count > 0 ? $" Conflicting files: {string.Join(", ", conflicts)}." : string.Empty;
                    return new IntegrationResult(false, $"{BaseBranch} conflicts with what is already in {branch}.{named} {branch} is unchanged. A person has to resolve it.") { ConflictFiles = conflicts };
                }

                var (ok, message) = await _verify(worktree, ct).ConfigureAwait(false);
                if (!ok)
                {
                    (bool Ok, string Message) retry;
                    try
                    {
                        retry = await VerifyFreshAsync(head, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException)
                    {
                        retry = (false, $"The retry on a fresh checkout could not run: {ex.Message}");
                    }

                    if (!retry.Ok)
                    {
                        var errors = FirstErrorLines(message);
                        return new IntegrationResult(false, $"Build or tests failed after merging {BaseBranch} into {branch}; the merge was undone. {Facts.GateTimeout.Reason(message) ?? (errors.Length > 0 ? errors : message)}");
                    }
                }

                await git.MoveBranchAsync(branch, head, before, ct).ConfigureAwait(false);
                return new IntegrationResult(true, $"Merged {BaseBranch} ({behind} commit(s)) into {branch} as {CommitId.Short(head, 12)}.");
            }
            finally
            {
                await RemoveAsync(worktree).ConfigureAwait(false);
            }
        }
        finally
        {
            _mergeGate.Release();
        }
    }

    // A row in pool_integration_carry_pending means: the carry of this branch has not finished.
    private bool CarryPending(string branch)
    {
        using var connection = workspace.Open();
        return Db.Query(connection, r => r.GetInt32(0), "SELECT 1 FROM pool_integration_carry_pending WHERE project_key = $k AND branch = $b", ("$k", projectKey), ("$b", branch)).Count > 0;
    }

    /// <summary>What the last <see cref="EnsureBranchAsync"/> carried into a new branch and what it put back in the pool (ADR 0048).</summary>
    public IntegrationCarryReport LastCarry { get; private set; } = IntegrationCarryReport.Empty;

    /// <summary>
    /// Task branches merged into an earlier integration branch of this project that never reached the base branch are merged into
    /// the new one, oldest first, through <see cref="MergeAsync"/>. A task whose carry conflicts, fails the check or whose branch
    /// is gone goes back to the pool with a note: it is never forgotten silently.
    /// </summary>
    private async Task<IntegrationCarryReport> CarryUnreachedAsync(string newBranch, string baseCommit, DateTimeOffset now, CancellationToken ct)
    {
        List<(string Id, string TaskBranch, string Commit)> rows;
        using (var connection = workspace.Open())
        {
            // ADR 0102: what was merged into a release's branch targets that release and never moves to the project's branch.
            rows = [.. Db.Query(connection, r => (Id: r.GetString(0), TaskBranch: r.GetString(1), Commit: r.GetString(2), Into: r.GetString(3)),
                    "SELECT work_item_id, task_branch, commit_sha, branch FROM pool_integration_merges WHERE project_key = $k AND branch <> $b AND branch NOT LIKE 'closed:%' ORDER BY id",
                    ("$k", projectKey), ("$b", newBranch))
                .Where(r => !IsReleaseBranchName(r.Into))
                .Select(r => (r.Id, r.TaskBranch, r.Commit))];
        }

        var carried = new List<string>();
        var putBack = new List<(string Id, string Reason)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var state = new PoolStateStore(workspace, projectKey);
        var pool = new PoolService(workspace, projectKey);
        foreach (var (id, taskBranch, _) in rows)
        {
            if (!seen.Add(taskBranch))
            {
                continue;
            }

            // The latest record of this task branch decides: an earlier one may be an older head.
            var commit = rows.Last(r => r.TaskBranch == taskBranch).Commit;
            if (await git.IsAncestorAsync(commit, baseCommit, ct).ConfigureAwait(false))
            {
                continue; // it reached the base branch
            }

            string? reason = null;
            if (!await git.BranchExistsAsync(taskBranch, ct).ConfigureAwait(false))
            {
                reason = $"the task branch {taskBranch} no longer exists in git";
            }
            else if (await git.IsAncestorAsync($"refs/heads/{taskBranch}", $"refs/heads/{newBranch}", ct).ConfigureAwait(false))
            {
                continue; // the new branch already holds it
            }
            else
            {
                IntegrationResult result;
                try
                {
                    result = await MergeAsync(id, taskBranch, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is GitException or MergeClaimUnconfirmedException)
                {
                    result = new IntegrationResult(false, ex.Message);
                }

                if (result.Merged)
                {
                    carried.Add(id);
                    continue;
                }

                reason = result.Message;
            }

            var note = $"Carrying task {id} (merged earlier into an integration branch that never reached {BaseBranch}) into {newBranch} failed: {reason}. The task is back in the pool.";
            state.AddNote(id, note, now);
            try
            {
                pool.Add(id);
            }
            catch (WorkspaceException)
            {
                // An id the pool cannot hold: the note and the report still show it.
            }

            putBack.Add((id, reason));
        }

        return new IntegrationCarryReport(carried, putBack);
    }

    /// <summary>The remote the integration branch goes to: the configured one when it exists, else origin, else the first; null with no remote.</summary>
    public static async Task<string?> ResolveRemoteAsync(GitClient git, string configured, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(git);
        var remotes = await git.ListRemotesAsync(ct).ConfigureAwait(false);
        return remotes.Contains(configured, StringComparer.Ordinal) ? configured
            : remotes.Contains("origin", StringComparer.Ordinal) ? "origin"
            : remotes.FirstOrDefault();
    }

    /// <summary>
    /// Compares the local branch with the remote copy as last fetched (nothing is fetched or changed). Null when there is no
    /// remote or no local branch. <paramref name="merges"/> name the tasks the remote copy lacks.
    /// </summary>
    public static async Task<IntegrationRemoteState?> RemoteStateAsync(GitClient git, string configuredRemote, string branch, IReadOnlyList<IntegrationMerge> merges, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(git);
        if (!await git.BranchExistsAsync(branch, ct).ConfigureAwait(false) || await ResolveRemoteAsync(git, configuredRemote, ct).ConfigureAwait(false) is not { } remote)
        {
            return null;
        }

        var local = "refs/heads/" + branch;
        var remoteRef = $"refs/remotes/{remote}/{branch}";
        var tasks = new List<string>();
        if (await git.TryGetCommitAsync(remoteRef, ct).ConfigureAwait(false) is not { } remoteCommit)
        {
            tasks.AddRange(merges.Select(m => m.WorkItemId).Distinct(StringComparer.Ordinal));
            return new IntegrationRemoteState(remote, branch, false, 0, 0, tasks);
        }

        foreach (var merge in merges)
        {
            if (await git.TryGetCommitAsync(merge.Commit, ct).ConfigureAwait(false) is not null
                && !await git.IsAncestorAsync(merge.Commit, remoteCommit, ct).ConfigureAwait(false)
                && !tasks.Contains(merge.WorkItemId, StringComparer.Ordinal))
            {
                tasks.Add(merge.WorkItemId);
            }
        }

        var ahead = await git.CountCommitsAsync(remoteRef, local, ct).ConfigureAwait(false);
        var behind = await git.CountCommitsAsync(local, remoteRef, ct).ConfigureAwait(false);
        return new IntegrationRemoteState(remote, branch, true, ahead, behind, tasks);
    }

    /// <summary>The same comparison for the stored branch of this service. Null when integration is off or there is nothing to compare.</summary>
    public async Task<IntegrationRemoteState?> RemoteStateAsync(CancellationToken ct, bool fetch = false)
    {
        if (!Enabled || CurrentBranch() is not { } branch)
        {
            return null;
        }

        if (fetch)
        {
            // A failed fetch leaves the refs as they were; the comparison then says what was last known.
            await FetchRemoteAsync(branch, ct).ConfigureAwait(false);
        }

        return await RemoteStateAsync(git, config.Remote, branch, Info().Merges, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Before a merge (ADR 0124): fetches the remote copy of the integration branch. Returns the state, plus a note when the
    /// fetch failed. A branch the remote does not have yet is no failure.
    /// </summary>
    private async Task<(IntegrationRemoteState? State, string? Note)> FetchRemoteAsync(string branch, CancellationToken ct)
    {
        if (await ResolveRemoteAsync(git, config.Remote, ct).ConfigureAwait(false) is not { } remote)
        {
            return (null, null);
        }

        var fetch = await git.FetchBranchAsync(remote, branch, ct).ConfigureAwait(false);
        var note = fetch.Succeeded || fetch.Message.Contains("couldn't find remote ref", StringComparison.OrdinalIgnoreCase)
            ? null
            : $"Could not fetch {remote}/{branch} ({fetch.Message}), so it is not known whether the remote copy moved.";
        return (await RemoteStateAsync(git, config.Remote, branch, [], ct).ConfigureAwait(false), note);
    }

    /// <summary>
    /// After a merge (ADR 0124): a plain push, never forced. Skipped when the remote copy has commits the local branch lacks.
    /// Returns the sentence to add to the merge message and whether it is a problem; null when there is no remote.
    /// </summary>
    private async Task<(string Text, bool Problem)?> PushAfterMergeAsync(string branch, IntegrationRemoteState? before, string? fetchNote, CancellationToken ct)
    {
        if (await ResolveRemoteAsync(git, config.Remote, ct).ConfigureAwait(false) is not { } remote)
        {
            return null;
        }

        if (before is { Behind: > 0 })
        {
            return ($"Not pushed: {remote}/{branch} has {before.Behind} commit(s) that {branch} lacks, and the pool never overwrites them. Merge them into {branch} by hand; the next merge then pushes.", true);
        }

        var push = await GitClient.RunAsync(git.RepositoryPath, ["push", "--no-verify", "--set-upstream", remote, $"refs/heads/{branch}:refs/heads/{branch}"], ct).ConfigureAwait(false);
        if (push.Succeeded)
        {
            return ($"Pushed to {remote}/{branch}.", false);
        }

        var line = push.StandardError.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? $"exit code {push.ExitCode}";
        return ($"Push to {remote}/{branch} failed: {line}. The branch is not on the remote; the next merge tries again." + (fetchNote is null ? string.Empty : " " + fetchNote), true);
    }

    /// <summary>
    /// Pushes a new integration branch and sets its upstream, so the first task pull request can target it (a tracker
    /// answers that the target branch does not exist otherwise). Best effort: with no remote, or when the push
    /// fails, the pool goes on; the final PR step pushes again and reports a failure.
    /// </summary>
    private async Task PushNewBranchAsync(string branch, CancellationToken ct)
    {
        var remote = await ResolveRemoteAsync(git, config.Remote, ct).ConfigureAwait(false);
        if (remote is not null)
        {
            await GitClient.RunAsync(git.RepositoryPath, ["push", "--no-verify", "--set-upstream", remote, $"refs/heads/{branch}:refs/heads/{branch}"], ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Merges a task branch into the integration branch with a merge commit, then builds and tests the result.
    /// When the merge conflicts or the build or tests fail, the integration branch is put back as it was.
    /// </summary>
    public async Task<IntegrationResult> MergeAsync(string workItemId, string taskBranch, CancellationToken ct, string? checkLogPath = null, Action? merging = null, Action? verifying = null)
    {
        // ADR 0291: after "pool integration new" a running pool has no stored branch; the merge creates it, as a new run does.
        var switchNotes = await SwitchToNewBranchAsync(ct).ConfigureAwait(false);
        var branch = CurrentBranch() ?? throw new GitException("There is no integration branch yet.");
        Guard(branch);
        if (string.Equals(taskBranch, branch, StringComparison.Ordinal))
        {
            return new IntegrationResult(false, "The task branch is the integration branch itself.");
        }

        // ADR 0236: with gate.scope "ci" the gate ran a narrow test set; the full suite is the pull request's CI, which must be green first.
        // With any other scope nothing is read.
        if (string.Equals(config.Gate.Scope, GateScopes.Ci, StringComparison.Ordinal))
        {
            var status = CiChecks is null
                ? new PullRequests.CiStatus(PullRequests.CiState.Missing, "no CI checks source is configured")
                : await CiChecks.ReadAsync(taskBranch, ct).ConfigureAwait(false);
            if (!status.IsGreen)
            {
                throw new CiNotGreenException(taskBranch, status);
            }
        }

        // ADR 0261: the merge is pushed, so a task of the HTTP task source needs its claim first.
        if (!await ConfirmClaimAsync(workItemId, wait: true, ct).ConfigureAwait(false))
        {
            return new IntegrationResult(false, "The claim on this task in the task source is lost, so it is not merged.");
        }

        // All merges share one worktree and one branch: with two agents, the second waits for the first.
        await _mergeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            merging?.Invoke();
            var merged = await MergeLockedAsync(workItemId, taskBranch, branch, checkLogPath, verifying, ct).ConfigureAwait(false);
            return switchNotes is null ? merged : merged with { SwitchNotes = switchNotes };
        }
        finally
        {
            _mergeGate.Release();
        }
    }

    private readonly SemaphoreSlim _switchGate = new(1, 1);

    /// <summary>
    /// When integration is on and no branch is stored (the person ran "pool integration new" during this run), creates the new branch
    /// from the base branch with the carry, exactly as <see cref="EnsureBranchAsync"/> does at the start of a run. Returns the lines to
    /// log, or null when nothing was switched.
    /// </summary>
    private async Task<IReadOnlyList<string>?> SwitchToNewBranchAsync(CancellationToken ct)
    {
        if (!Enabled || CurrentBranch() is not null)
        {
            return null;
        }

        await _switchGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (CurrentBranch() is not null)
            {
                return null;
            }

            var branch = await EnsureBranchAsync(TimeProvider.System.GetUtcNow(), ct).ConfigureAwait(false);
            if (branch is null)
            {
                return null;
            }

            var notes = new List<string> { $"The pool switched to the new integration branch {branch}, created from {BaseBranch}." };
            if (LastCarry.Carried.Count > 0)
            {
                notes.Add($"Carried into {branch}: task {string.Join(", task ", LastCarry.Carried)} (merged earlier into an integration branch that never reached the base branch).");
            }

            notes.AddRange(LastCarry.PutBack.Select(p => $"Put back in the pool: task {p.WorkItemId}. The carry into {branch} failed: {p.Reason}"));
            return notes;
        }
        finally
        {
            _switchGate.Release();
        }
    }

    private Task<bool> ConfirmClaimAsync(string workItemId, bool wait, CancellationToken ct) =>
        new Intake.SourceClaimGuard(new Tasks.LocalTaskService(workspace, projectKey), SourceClients).ConfirmAsync(workItemId, null, wait, ct);

    private async Task<IntegrationResult> MergeLockedAsync(string workItemId, string taskBranch, string branch, string? checkLogPath, Action? verifying, CancellationToken ct)
    {
        var worktree = Path.Combine(worktreeRoot, WorktreeName);
        await RemoveAsync(worktree).ConfigureAwait(false);
        if (await BusyFolderAsync(branch, ct).ConfigureAwait(false) is { } checkout)
        {
            throw new IntegrationBranchBusyException(branch, checkout);
        }

        // ADR 0124: look at the remote copy first, so a commit someone pushed there is noticed and never overwritten.
        var (remoteBefore, fetchNote) = await FetchRemoteAsync(branch, ct).ConfigureAwait(false);

        // The merge is made and checked on a detached checkout, and the branch moves only after the check passed:
        // a pool that is stopped or killed in between leaves the integration branch as it was.
        var before = await git.GetCommitAsync(branch, ct).ConfigureAwait(false);
        await git.AddDetachedWorktreeAsync(worktree, before, ct).ConfigureAwait(false);
        try
        {
            var (head, conflicts) = await git.MergeNoFastForwardWithConflictsAsync(worktree, taskBranch, $"chore: merge task {workItemId}", ct).ConfigureAwait(false);
            if (head is null)
            {
                var named = conflicts.Count > 0 ? $" Conflicting files: {string.Join(", ", conflicts)}." : string.Empty;
                return new IntegrationResult(false, $"Task {workItemId} conflicts with what is already in {branch}.{named} A person has to resolve it.") { ConflictFiles = conflicts };
            }

            // The branch may have got an ADR with the number of one the task adds, after the task's own gate: the task's
            // record gets the next free number here, in a commit on top of the merge (ADR 0053).
            try
            {
                if ((await Pipeline.AdrNumberRepair.RunAsync(git, worktree, config.Adr.Path, taskBranch, before, ct).ConfigureAwait(false)).Count > 0)
                {
                    var renumbered = await GitClient.RunAsync(worktree, ["rev-parse", "HEAD"], ct).ConfigureAwait(false);
                    head = renumbered.Succeeded ? renumbered.StandardOutput.Trim() : head;
                }
            }
            catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException)
            {
                // Not repaired: the merge commit is checked as it is, and the project's own tests show the clash.
            }

            var (ok, message) = (true, string.Empty);
            if (!await ShouldSkipVerifyAsync(worktree, head, taskBranch, ct).ConfigureAwait(false))
            {
                // Only the full pipeline lists the check as a step (Recheck).
                if (string.Equals(config.Pipeline, Pipeline.PipelineRegistry.Full, StringComparison.OrdinalIgnoreCase))
                {
                    verifying?.Invoke();
                }

                (ok, message) = await _verify(worktree, ct).ConfigureAwait(false);
            }
            if (!ok)
            {
                // A transient environment error must not undo good work: check once more on a fresh checkout of the merged result.
                (bool Ok, string Message) retry;
                try
                {
                    retry = await VerifyFreshAsync(head, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException)
                {
                    // The fresh checkout could not be set up: the merge still must not reach the branch.
                    retry = (false, $"The retry on a fresh checkout could not run: {ex.Message}");
                }

                if (!retry.Ok)
                {
                    SaveCheckLog(checkLogPath, message, retry.Message);
                    var errors = FirstErrorLines(message);
                    return new IntegrationResult(false, $"{VerifyFailedPrefix} {workItemId} into {branch}; the merge was undone. {Facts.GateTimeout.Reason(message) ?? (errors.Length > 0 ? errors : message)}");
                }
            }

            // ADR 0261: again right before the branch moves and is pushed, because the check of the merge can take longer than a lease.
            // The merge lock is held here, so nothing waits: a claim that cannot be confirmed leaves this merge for the next round.
            if (!await ConfirmClaimAsync(workItemId, wait: false, ct).ConfigureAwait(false))
            {
                if (!Tasks.LocalTaskService.TryParseNumber(workItemId, out var number) || new Tasks.LocalTaskService(workspace, projectKey).Get(number) is not { Closed: true })
                {
                    throw new MergeClaimUnconfirmedException(workItemId);
                }

                return new IntegrationResult(false, "The claim on this task in the task source was lost while the merge was checked, so it is not merged.");
            }

            // Moves only from the commit the merge was made on: a branch that moved meanwhile is not overwritten.
            await git.MoveBranchAsync(branch, head, before, ct).ConfigureAwait(false);
            RecordMerge(branch, workItemId, taskBranch, head);
            var pushed = await PushAfterMergeAsync(branch, remoteBefore, fetchNote, ct).ConfigureAwait(false);
            return new IntegrationResult(true, $"Merged into {branch} as {CommitId.Short(head, 12)}." + (pushed is { } p ? " " + p.Text : fetchNote is null ? string.Empty : " " + fetchNote))
            {
                RemoteWarning = pushed is { Problem: true } problem ? problem.Text : fetchNote,
            };
        }
        finally
        {
            await RemoveAsync(worktree).ConfigureAwait(false);
        }
    }

    /// <summary>Records a merge the branch already holds but a stopped pool did not record. Does nothing when it is recorded.</summary>
    public async Task RecordEarlierMergeAsync(string workItemId, string taskBranch, CancellationToken ct)
    {
        var branch = CurrentBranch() ?? throw new GitException("There is no integration branch yet.");
        if (!Info().Merges.Any(m => m.WorkItemId == workItemId && m.TaskBranch == taskBranch))
        {
            RecordMerge(branch, workItemId, taskBranch, await git.GetCommitAsync(branch, ct).ConfigureAwait(false));
        }
    }

    /// <summary>
    /// The active integration branch when it already holds the work of the task, else null (also when integration is off
    /// or there is no branch). Two proofs count: a recorded merge of the task into this branch whose commit is still on
    /// it, or the pool's merge commit among the commits the branch has beyond its base branch (a merge a stopped pool did
    /// not record; it is recorded now). A merge into an earlier integration branch alone does not count (ADR 0048).
    /// </summary>
    public async Task<string?> BranchHoldingTaskAsync(string workItemId, string taskBranch, CancellationToken ct)
    {
        if (!Enabled || CurrentBranch() is not { } branch || !await git.BranchExistsAsync(branch, ct).ConfigureAwait(false))
        {
            return null;
        }

        var head = "refs/heads/" + branch;
        foreach (var merge in Info().Merges.Where(m => m.WorkItemId == workItemId))
        {
            if (await git.IsAncestorAsync(merge.Commit, head, ct).ConfigureAwait(false))
            {
                return branch;
            }
        }

        // Only beyond the base: what an earlier branch brought into the base branch is history, not this branch's work.
        if ((await git.ResolveBaseAsync(BaseBranch, config.Remote, ct).ConfigureAwait(false))?.Branch?.Commit is not { } baseCommit
            || !await git.HasCommitMessageAsync($"{baseCommit}..{head}", $"^chore: merge task {System.Text.RegularExpressions.Regex.Escape(workItemId)}$", ct).ConfigureAwait(false))
        {
            return null;
        }

        await RecordEarlierMergeAsync(workItemId, taskBranch, ct).ConfigureAwait(false);
        return branch;
    }

    private void RecordMerge(string branch, string workItemId, string taskBranch, string head)
    {
        using var connection = workspace.Open();
        Db.Execute(connection, "INSERT INTO pool_integration_merges (project_key, branch, work_item_id, task_branch, commit_sha, merged_at) VALUES ($k, $b, $i, $t, $c, $at)",
            ("$k", projectKey), ("$b", branch), ("$i", workItemId), ("$t", taskBranch), ("$c", head), ("$at", Db.Stamp(TimeProvider.System.GetUtcNow())));
    }

    /// <summary>
    /// True when the merge result has exactly the tree of the task branch: the integration branch had not moved since
    /// the task started, so the task's own gate (a full build and test, see <c>gate.scope</c>) already checked it.
    /// </summary>
    private async Task<bool> ShouldSkipVerifyAsync(string worktree, string head, string taskBranch, CancellationToken ct)
    {
        if (!string.Equals(config.Pool.Integration.Verify, IntegrationVerifyModes.Changed, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(config.Gate.Scope, GateScopes.Full, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var merged = (await GitClient.RunAsync(worktree, ["rev-parse", $"{head}^{{tree}}"], ct).ConfigureAwait(false)).StandardOutput.Trim();
            var task = (await GitClient.RunAsync(worktree, ["rev-parse", $"refs/heads/{taskBranch}^{{tree}}"], ct).ConfigureAwait(false)).StandardOutput.Trim();
            return merged.Length > 0 && merged == task;
        }
        catch (GitException)
        {
            return false;
        }
    }

    private async Task<(bool Ok, string Message)> VerifyFreshAsync(string commit, CancellationToken ct)
    {
        var fresh = Path.Combine(worktreeRoot, WorktreeName + "-check");
        await RemoveAsync(fresh).ConfigureAwait(false);
        await git.AddDetachedWorktreeAsync(fresh, commit, ct).ConfigureAwait(false);
        try
        {
            return await _verify(fresh, ct).ConfigureAwait(false);
        }
        finally
        {
            await RemoveAsync(fresh).ConfigureAwait(false);
        }
    }

    private static void SaveCheckLog(string? path, string first, string retry)
    {
        if (path is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path, $"=== Check after the merge ===\n{first}\n\n=== Retry on a fresh checkout ===\n{retry}\n");
        }
        catch (IOException)
        {
            // The check log is a help for the reader; a log that cannot be written must not fail the merge check.
        }
        catch (UnauthorizedAccessException)
        {
            // Same as above: the log is optional.
        }
    }

    /// <summary>The first lines of the output that mention an error, joined for a short reason.</summary>
    internal static string FirstErrorLines(string output) =>
        string.Join(" | ", output.ReplaceLineEndings("\n").Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase) && !l.Contains("Error(s)", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal)
            .Take(5));

    public IntegrationInfo Info()
    {
        using var connection = workspace.Open();
        var row = IsReleaseScoped
            ? Db.Query(connection, r => (Branch: r.GetString(0), Url: Db.StringOrNull(r, 1)),
                $"SELECT branch, final_pr_url FROM {ReleaseTable} WHERE project_key = $k AND release = $r", ("$k", projectKey), ("$r", Release)).FirstOrDefault()
            : Db.Query(connection, r => (Branch: r.GetString(0), Url: Db.StringOrNull(r, 1)),
                "SELECT branch, final_pr_url FROM pool_integration WHERE project_key = $k", ("$k", projectKey)).FirstOrDefault();
        if (row.Branch is null)
        {
            return new IntegrationInfo(Enabled, null, BaseBranch, [], null, config.Publisher.Draft);
        }

        var merges = Db.Query(connection, r => new IntegrationMerge(r.GetString(0), r.GetString(1), r.GetString(2), Db.ParseStamp(r.GetString(3))),
            "SELECT work_item_id, task_branch, commit_sha, merged_at FROM pool_integration_merges WHERE project_key = $k AND branch = $b ORDER BY id",
            ("$k", projectKey), ("$b", row.Branch));
        return new IntegrationInfo(Enabled, row.Branch, BaseBranch, merges, row.Url, config.Publisher.Draft);
    }

    /// <summary>Forgets the stored branch so the next pool run starts a new one. The git branch stays.</summary>
    public bool StartNew()
    {
        using var connection = workspace.Open();
        if (IsReleaseScoped)
        {
            return Db.Execute(connection, $"DELETE FROM {ReleaseTable} WHERE project_key = $k AND release = $r", ("$k", projectKey), ("$r", Release)) > 0;
        }

        Db.Execute(connection, "DELETE FROM pool_integration_carry_pending WHERE project_key = $k", ("$k", projectKey));
        return Db.Execute(connection, "DELETE FROM pool_integration WHERE project_key = $k", ("$k", projectKey)) > 0;
    }

    public void RecordFinalPr(string url)
    {
        using var connection = workspace.Open();
        if (IsReleaseScoped)
        {
            Db.Execute(connection, $"UPDATE {ReleaseTable} SET final_pr_url = $u WHERE project_key = $k AND release = $r", ("$u", url), ("$k", projectKey), ("$r", Release));
            return;
        }

        Db.Execute(connection, "UPDATE pool_integration SET final_pr_url = $u WHERE project_key = $k", ("$u", url), ("$k", projectKey));
    }

    /// <summary>The title and text of the final PR: what the pool merged, task by task.</summary>
    public (string Title, string Body) FinalPrText(IReadOnlyList<string>? changedPaths = null)
    {
        var info = Info();
        var title = FinalPrIdPrefix(info) + (info.Merges.Count == 1
            ? $"feat(pool): merge task {info.Merges[0].WorkItemId} from {info.Branch}"
            : $"feat(pool): merge {info.Merges.Count} tasks from {info.Branch}");
        var body = new StringBuilder()
            .AppendLine("## What and why")
            .AppendLine()
            .AppendLine($"The pool merged these task branches into `{info.Branch}`, each after build and tests passed:")
            .AppendLine();
        foreach (var merge in info.Merges)
        {
            body.AppendLine($"- task {merge.WorkItemId} (`{merge.TaskBranch}`)");
        }

        body.AppendLine().AppendLine("## How it was checked").AppendLine()
            .AppendLine("Build and tests ran on the integration branch after every merge. Review the whole diff before merging.");
        if (changedPaths is not null)
        {
            // Advice only: the tier comes from the changed paths; it blocks and approves nothing.
            var tier = ApprovalTierClassifier.Classify(changedPaths, config);
            body.AppendLine().AppendLine("## Approval tier (advice only)").AppendLine()
                .AppendLine(GateReportApproval.From(tier, openFindings: false).Line);
        }

        return (title, body.ToString());
    }

    /// <summary>
    /// In the <c>id-conventional</c> commit style, the id that starts the final PR title: the group's id when the branch
    /// was made for one task group (<c>...-group-767</c>), else the task's id when only one was merged; otherwise empty.
    /// </summary>
    private string FinalPrIdPrefix(IntegrationInfo info)
    {
        const string GroupMark = "-group-";
        var branch = info.Branch ?? string.Empty;
        var mark = branch.LastIndexOf(GroupMark, StringComparison.Ordinal);
        if (mark >= 0)
        {
            var group = branch[(mark + GroupMark.Length)..];
            if (group.Length > 0 && group.All(char.IsAsciiDigit))
            {
                return CommitMessages.IdPrefix(config.CommitStyle, group);
            }
        }

        return info.Merges.Count == 1 ? CommitMessages.IdPrefix(config.CommitStyle, info.Merges[0].WorkItemId) : string.Empty;
    }

    /// <summary>The files the final PR changes against the base branch, or null when git cannot say (the tier is then left out).</summary>
    private async Task<IReadOnlyList<string>?> ChangedPathsAsync(IntegrationInfo info, CancellationToken ct)
    {
        var baseRef = (await git.ResolveBaseAsync(info.BaseBranch, config.Remote, ct).ConfigureAwait(false))?.Branch;
        if (baseRef is null)
        {
            return null;
        }

        var diff = await GitClient.RunAsync(git.RepositoryPath, ["diff", "--name-only", "--no-renames", $"{baseRef.Commit}...refs/heads/{info.Branch}"], ct).ConfigureAwait(false);
        return diff.Succeeded
            ? [.. diff.StandardOutput.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]
            : null;
    }

    /// <summary>
    /// Pushes the integration branch and opens the final PR as a draft with <c>gh</c>. It never marks the PR ready
    /// and never merges it; only a person merges, through <see cref="MergeFinalPrAsync"/>.
    /// </summary>
    public async Task<string> OpenFinalPrAsync(Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>>? run, CancellationToken ct)
    {
        GuardFinalPrTarget();
        var info = Info();
        if (info.Branch is null || info.Merges.Count == 0)
        {
            throw new GitException("The integration branch has nothing merged yet, so there is no final PR to open.");
        }

        Guard(info.Branch);
        run ??= (file, args, token) => ProcessRunner.RunAsync(file, args, git.RepositoryPath, TimeSpan.FromMinutes(2), file == "git" ? GitHooks.OffEnvironment() : null, token);
        var push = await run("git", ["push", "--set-upstream", config.Remote, info.Branch], ct).ConfigureAwait(false);
        if (!push.Succeeded)
        {
            throw new GitException($"git push failed: {push.StandardError.Trim()}");
        }

        var (title, body) = FinalPrText(await ChangedPathsAsync(info, ct).ConfigureAwait(false));
        string[] draft = config.Publisher.Draft ? ["--draft"] : [];
        var create = await run("gh", ["pr", "create", .. draft, "--base", info.BaseBranch, "--head", info.Branch, "--title", title, "--body", body], ct).ConfigureAwait(false);
        if (!create.Succeeded)
        {
            throw new GitException($"gh pr create failed: {create.StandardError.Trim()}");
        }

        var url = create.StandardOutput.Trim().Split('\n').LastOrDefault(l => l.StartsWith("http", StringComparison.OrdinalIgnoreCase))?.Trim() ?? create.StandardOutput.Trim();
        RecordFinalPr(url);
        return url;
    }

    /// <summary>The head commit recorded when the person last reviewed the final PR, or null when nobody has.</summary>
    public string? ReviewedHead()
    {
        using var connection = workspace.Open();
        if (IsReleaseScoped)
        {
            return Db.Query(connection, r => Db.StringOrNull(r, 0), $"SELECT reviewed_head_sha FROM {ReleaseTable} WHERE project_key = $k AND release = $r", ("$k", projectKey), ("$r", Release)).FirstOrDefault();
        }

        return Db.Query(connection, r => Db.StringOrNull(r, 0), "SELECT reviewed_head_sha FROM pool_integration WHERE project_key = $k", ("$k", projectKey)).FirstOrDefault();
    }

    /// <summary>
    /// Reads the current head commit of the integration branch (and of the final PR, when one is open), stores it as
    /// the reviewed commit and returns it, so the person sees exactly the commit the later merge is bound to.
    /// </summary>
    public async Task<string> RecordReviewAsync(Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>>? run, CancellationToken ct)
    {
        var info = Info();
        if (info.Branch is null)
        {
            throw new GitException("There is no integration branch yet, so there is nothing to review.");
        }

        Guard(info.Branch);
        var (local, pr) = await CurrentHeadsAsync(info, Runner(run), ct).ConfigureAwait(false);
        if (pr is not null && !string.Equals(pr, local, StringComparison.OrdinalIgnoreCase))
        {
            throw new GitException($"The final PR head ({pr}) is not the local integration branch head ({local}). Push the integration branch, then review again.");
        }

        using var connection = workspace.Open();
        if (IsReleaseScoped)
        {
            Db.Execute(connection, $"UPDATE {ReleaseTable} SET reviewed_head_sha = $s WHERE project_key = $k AND release = $r", ("$s", local), ("$k", projectKey), ("$r", Release));
            return local;
        }

        Db.Execute(connection, "UPDATE pool_integration SET reviewed_head_sha = $s WHERE project_key = $k", ("$s", local), ("$k", projectKey));
        return local;
    }

    /// <summary>
    /// The person-triggered merge of the final PR, bound to the commit the person reviewed. It refuses when no review
    /// is recorded or when the branch (or the PR) has moved since, and otherwise marks a draft PR ready (<c>gh pr ready</c>) and runs <c>gh pr merge</c> with
    /// <c>--match-head-commit</c>, so GitHub also refuses if the head moves after this check.
    /// </summary>
    public async Task<FinalMergeResult> MergeFinalPrAsync(Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>>? run, CancellationToken ct)
    {
        GuardFinalPrTarget();
        var info = Info();
        if (info.Branch is null)
        {
            return new FinalMergeResult(false,"There is no integration branch yet, so there is nothing to merge.");
        }

        Guard(info.Branch);
        var reviewed = ReviewedHead();
        if (string.IsNullOrWhiteSpace(reviewed))
        {
            return new FinalMergeResult(false, $"No reviewed commit is recorded. Run \"pool integration review{CommandSuffix}\", look at the final PR at that commit, then merge.");
        }

        if (info.FinalPrUrl is null)
        {
            return new FinalMergeResult(false, $"There is no final PR yet. Open it with \"pool integration pr{CommandSuffix}\", review it, then merge.");
        }

        var runner = Runner(run);
        var (local, pr) = await CurrentHeadsAsync(info, runner, ct).ConfigureAwait(false);
        var moved = new[] { local, pr }.FirstOrDefault(h => h is not null && !string.Equals(h, reviewed, StringComparison.OrdinalIgnoreCase));
        if (moved is not null)
        {
            return new FinalMergeResult(false,
                $"The integration branch changed since you reviewed it: you looked at {CommitId.Short(reviewed, 12)}, it is now at {CommitId.Short(moved, 12)}. "
                + $"Nothing was merged. Review the new commits again (\"pool integration review{CommandSuffix}\"), then merge.");
        }

        // The final PR may be a draft (publisher.draft) and GitHub refuses to merge a draft, so mark it ready first. This runs only
        // after the head check above, so a moved head is refused before anything changes on the PR.
        var draft = await runner("gh", ["pr", "view", info.FinalPrUrl, "--json", "isDraft", "--jq", ".isDraft"], ct).ConfigureAwait(false);
        if (draft.Succeeded && string.Equals(draft.StandardOutput.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            var ready = await runner("gh", ["pr", "ready", info.FinalPrUrl], ct).ConfigureAwait(false);
            if (!ready.Succeeded)
            {
                return new FinalMergeResult(false, $"The final PR is still a draft and gh could not mark it ready: {ready.StandardError.Trim()} Nothing was merged. Run \"gh pr ready {info.FinalPrUrl}\" yourself, then merge again.");
            }
        }

        var merge = await runner("gh", ["pr", "merge", info.FinalPrUrl, "--merge", "--match-head-commit", reviewed], ct).ConfigureAwait(false);
        if (!merge.Succeeded)
        {
            return new FinalMergeResult(false, $"gh pr merge refused or failed: {merge.StandardError.Trim()}");
        }

        return new FinalMergeResult(true, $"Merged the final PR {info.FinalPrUrl} at the reviewed commit {CommitId.Short(reviewed, 12)}.");
    }

    private async Task<(string Local, string? Pr)> CurrentHeadsAsync(IntegrationInfo info, Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> run, CancellationToken ct)
    {
        var local = (await git.ResolveBranchAsync(info.Branch!, ct).ConfigureAwait(false))?.Commit
            ?? throw new GitException($"The integration branch \"{info.Branch}\" does not exist in git.");
        if (info.FinalPrUrl is null)
        {
            return (local, null);
        }

        var view = await run("gh", ["pr", "view", info.FinalPrUrl, "--json", "headRefOid", "--jq", ".headRefOid"], ct).ConfigureAwait(false);
        var pr = view.StandardOutput.Trim();
        if (!view.Succeeded || pr.Length == 0)
        {
            throw new GitException($"Could not read the head commit of the final PR: {view.StandardError.Trim()}");
        }

        return (local, pr);
    }

    private Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> Runner(Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>>? run) =>
        run ?? ((file, args, token) => ProcessRunner.RunAsync(file, args, git.RepositoryPath, TimeSpan.FromMinutes(2), null, token));


    /// <summary>The pool refuses to merge into the base branch or into main or master, whatever the settings say.</summary>
    private void Guard(string branch)
    {
        if (!branch.StartsWith(IntegrationConfig.BranchPrefix, StringComparison.Ordinal) || IsProtected(branch))
        {
            throw new GitException($"\"{branch}\" cannot be the integration branch. It must look like integration/<name> and never be the base branch.");
        }
    }

    /// <summary>
    /// The final PR of a release goes into that release's own branch: never into the project's main branch, and never into
    /// the branch of another release.
    /// </summary>
    private void GuardFinalPrTarget()
    {
        if (!IsReleaseScoped)
        {
            return;
        }

        static string Plain(string branch)
        {
            var name = branch.Trim();
            return name.StartsWith("origin/", StringComparison.Ordinal) ? name["origin/".Length..] : name;
        }

        var target = Plain(BaseBranch);
        if (string.Equals(target, Plain(config.BaseBranch), StringComparison.Ordinal))
        {
            throw new GitException($"The branch of release \"{Release}\" is the main branch \"{config.BaseBranch}\", so no final PR is opened or merged. Give the release its own branch in the settings.");
        }

        var other = config.Releases.Items.FirstOrDefault(r =>
            !string.Equals(r.Name.Trim(), Release, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Plain(r.Branch), target, StringComparison.Ordinal));
        if (other is not null)
        {
            throw new GitException($"The branch \"{BaseBranch}\" of release \"{Release}\" is also the branch of release \"{other.Name}\", so no final PR is opened or merged. Give each release its own branch in the settings.");
        }
    }

    private bool IsProtected(string branch) =>
        string.Equals(branch, BaseBranch, StringComparison.OrdinalIgnoreCase)
        || string.Equals(branch, config.BaseBranch, StringComparison.OrdinalIgnoreCase)
        || NeverMergedInto.Contains(branch, StringComparer.OrdinalIgnoreCase);

    private async Task RemoveAsync(string worktree)
    {
        if (Directory.Exists(worktree))
        {
            await git.RemoveWorktreeAsync(worktree).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The final PR check and the post-merge check: always the configured build and test commands in
    /// full. <c>gate.scope</c> only applies to the gate of a single task, never here.
    /// </summary>
    public static async Task<(bool Ok, string Message)> BuildAndTestAsync(AutopilotConfig config, string path, CancellationToken ct, string? setupCacheFolder = null)
    {
        if (!string.IsNullOrWhiteSpace(config.Commands.Setup))
        {
            var setup = await Facts.SetupStep.RunAsync(config.Commands.Setup, path, setupCacheFolder, TimeSpan.FromMinutes(30), Facts.GateFactsCollector.CommandEnvironment, config.PassEnvironment, ct).ConfigureAwait(false);
            if (!setup.Ok)
            {
                return (false, $"{Facts.SetupStep.FailureMessage(config.Commands.Setup)}\n{setup.Result!.StandardOutput}\n{setup.Result.StandardError}".Trim());
            }
        }

        foreach (var (name, command) in new[] { ("build", config.Commands.Build), ("test", config.Commands.Test) })
        {
            var timeout = config.Gate.CommandTimeout();
            var result = await ShellRunner.RunAsync(command, path, timeout, Facts.GateFactsCollector.CommandEnvironment, ct, config.PassEnvironment).ConfigureAwait(false);
            if (result.TimedOut)
            {
                return (false, $"{Facts.GateTimeout.Message(timeout, $"the merged branch ({name})")}\n{result.StandardOutput}\n{result.StandardError}".Trim());
            }

            if (!result.Succeeded)
            {
                return (false, $"The {name} command failed (exit code {result.ExitCode}).\n{result.StandardOutput}\n{result.StandardError}".Trim());
            }
        }

        return (true, string.Empty);
    }
}
