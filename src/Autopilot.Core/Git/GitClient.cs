using System.Security.Cryptography;
using System.Text;
using Autopilot.Core.Gate;
using Autopilot.Core.Process;

namespace Autopilot.Core.Git;

/// <summary>The name and email the harness commits under.</summary>
public sealed record GitIdentity(string Name, string Email)
{
    public static GitIdentity Default { get; } = new("Autopilot", "autopilot@localhost");
}

/// <summary>Thin wrapper over the git command line for one repository.</summary>
public sealed class GitClient
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(5);

    private const string HeadsPrefix = "refs/heads/";
    private const string RemotesPrefix = "refs/remotes/";

    public GitClient(string repositoryPath, GitIdentity? identity = null)
    {
        RepositoryPath = Path.GetFullPath(repositoryPath);
        Identity = identity ?? GitIdentity.Default;
    }

    /// <summary>Any folder inside the repository; commands run from here.</summary>
    public string RepositoryPath { get; }

    public GitIdentity Identity { get; }

    /// <summary>When true, the commits this client makes lose agent trailers (see <see cref="AgentTrailers"/>). Default off.</summary>
    public bool StripAgentTrailers { get; init; }

    /// <summary>Returns the top-level folder of the repository that contains <paramref name="path"/>, or null.</summary>
    public static async Task<string?> FindRepositoryRootAsync(string path, CancellationToken ct = default)
    {
        if (!Directory.Exists(path))
        {
            return null;
        }

        var result = await RunGitAsync(path, ["rev-parse", "--show-toplevel"], ct).ConfigureAwait(false);
        return result.Succeeded ? Path.GetFullPath(result.StandardOutput.Trim()) : null;
    }

    /// <summary>
    /// Default folder for this repository's worktrees. It is outside the project on purpose: Claude Code
    /// reads CLAUDE.md files from parent folders, and the agent must not see the project's own ones.
    /// </summary>
    public static string DefaultWorktreeRoot(string repositoryRoot)
    {
        var full = Path.GetFullPath(repositoryRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var key = OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..8];
        var name = Path.GetFileName(full);
        if (string.IsNullOrEmpty(name))
        {
            name = "repo";
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "autopilot",
            "worktrees",
            $"{name}-{hash}");
    }

    public async Task<string> GetRepositoryRootAsync(CancellationToken ct = default) =>
        Path.GetFullPath((await RunCheckedAsync(RepositoryPath, ["rev-parse", "--show-toplevel"], ct).ConfigureAwait(false)).Trim());

    /// <summary>Full commit hash of a revision (branch, tag, HEAD, hash).</summary>
    public async Task<string> GetCommitAsync(string revision, CancellationToken ct = default) =>
        (await RunCheckedAsync(RepositoryPath, ["rev-parse", "--verify", "--quiet", revision + "^{commit}"], ct).ConfigureAwait(false)).Trim();

    /// <summary>Hash of the tree (the files) of a revision. Two commits with the same files have the same tree.</summary>
    public async Task<string> GetTreeAsync(string revision, CancellationToken ct = default) =>
        (await RunCheckedAsync(RepositoryPath, ["rev-parse", "--verify", "--quiet", revision + "^{tree}"], ct).ConfigureAwait(false)).Trim();

    public async Task<string?> TryGetCommitAsync(string revision, CancellationToken ct = default)
    {
        var result = await RunGitAsync(RepositoryPath, ["rev-parse", "--verify", "--quiet", revision + "^{commit}"], ct).ConfigureAwait(false);
        return result.Succeeded ? result.StandardOutput.Trim() : null;
    }

    public async Task<string?> GetCurrentBranchAsync(CancellationToken ct = default)
    {
        var result = await RunGitAsync(RepositoryPath, ["symbolic-ref", "--quiet", "--short", "HEAD"], ct).ConfigureAwait(false);
        return result.Succeeded ? result.StandardOutput.Trim() : null;
    }

    public async Task<bool> BranchExistsAsync(string branch, CancellationToken ct = default)
    {
        var result = await RunGitAsync(RepositoryPath, ["show-ref", "--verify", "--quiet", "refs/heads/" + branch], ct).ConfigureAwait(false);
        return result.Succeeded;
    }

    /// <summary>
    /// Finds a branch by name: the local branch <c>refs/heads/&lt;name&gt;</c> first, then a remote-tracking
    /// branch <c>refs/remotes/&lt;remote&gt;/&lt;name&gt;</c> (origin first, then the other remotes by name),
    /// then any other revision git understands (for example "origin/main" or a commit hash).
    /// Returns null when nothing matches.
    /// </summary>
    public async Task<ResolvedBranch?> ResolveBranchAsync(string branch, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(branch))
        {
            return null;
        }

        var name = branch.Trim();
        if (name.StartsWith(HeadsPrefix, StringComparison.Ordinal))
        {
            name = name[HeadsPrefix.Length..];
        }

        var local = await TryGetCommitAsync(HeadsPrefix + name, ct).ConfigureAwait(false);
        if (local is not null)
        {
            return new ResolvedBranch(name, HeadsPrefix + name, local);
        }

        var remotes = await ListRemotesAsync(ct).ConfigureAwait(false);
        foreach (var remote in remotes.OrderBy(r => r == "origin" ? 0 : 1).ThenBy(r => r, StringComparer.Ordinal))
        {
            var remoteRef = $"{RemotesPrefix}{remote}/{name}";
            var commit = await TryGetCommitAsync(remoteRef, ct).ConfigureAwait(false);
            if (commit is not null)
            {
                return new ResolvedBranch(name, remoteRef, commit);
            }
        }

        var other = await TryGetCommitAsync(name, ct).ConfigureAwait(false);
        if (other is null)
        {
            return null;
        }

        var symbolic = await RunGitAsync(RepositoryPath, ["rev-parse", "--verify", "--quiet", "--symbolic-full-name", name], ct).ConfigureAwait(false);
        var fullName = symbolic.Succeeded ? symbolic.StandardOutput.Trim() : string.Empty;
        return new ResolvedBranch(name, fullName.Length > 0 ? fullName : name, other);
    }

    /// <summary>
    /// The base branch that work starts from, as fresh as the refs already fetched allow (nothing is fetched):
    /// <c>origin/&lt;branch&gt;</c> when the local branch is behind it and has no commit of its own, else what
    /// <see cref="ResolveBranchAsync"/> finds. A local branch with commits of its own is kept, and the result says it is behind.
    /// </summary>
    public async Task<BaseResolution?> ResolveBaseAsync(string branch, string remote = "origin", CancellationToken ct = default)
    {
        var resolved = await ResolveBranchAsync(branch, ct).ConfigureAwait(false);
        if (resolved is null || resolved.RemoteOnly || !resolved.Ref.StartsWith(HeadsPrefix, StringComparison.Ordinal))
        {
            return resolved is null ? null : new BaseResolution(resolved, 0, 0, null, remote);
        }

        var originRef = $"{RemotesPrefix}{remote}/{resolved.Name}";
        var origin = await TryGetCommitAsync(originRef, ct).ConfigureAwait(false);
        if (origin is null || origin == resolved.Commit)
        {
            return new BaseResolution(resolved, 0, 0, null, remote);
        }

        var behind = await CountAsync($"{resolved.Commit}..{origin}", ct).ConfigureAwait(false);
        if (behind == 0)
        {
            return new BaseResolution(resolved, 0, 0, null, remote);
        }

        var ahead = await CountAsync($"{origin}..{resolved.Commit}", ct).ConfigureAwait(false);
        return ahead == 0
            ? new BaseResolution(new ResolvedBranch(resolved.Name, originRef, origin), behind, 0, resolved.Commit, remote)
            : new BaseResolution(resolved, behind, ahead, null, remote);
    }

    /// <summary>
    /// Runs <c>git fetch &lt;remote&gt; &lt;branch&gt;</c>, which also moves <c>&lt;remote&gt;/&lt;branch&gt;</c>. Never throws
    /// (except on cancellation): a failure comes back as an unsuccessful result with the first line of git's message.
    /// </summary>
    public async Task<FetchResult> FetchBranchAsync(string remote, string branch, CancellationToken ct = default)
    {
        try
        {
            var result = await RunGitAsync(RepositoryPath, ["fetch", remote, branch], ct).ConfigureAwait(false);
            if (result.Succeeded)
            {
                return new FetchResult(true, string.Empty);
            }

            var text = result.StandardError.Trim();
            var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? $"exit code {result.ExitCode}";
            return new FetchResult(false, line);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new FetchResult(false, ex.Message);
        }
    }

    private async Task<int> CountAsync(string range, CancellationToken ct)
    {
        var result = await RunGitAsync(RepositoryPath, ["rev-list", "--count", range], ct).ConfigureAwait(false);
        return result.Succeeded && int.TryParse(result.StandardOutput.Trim(), out var count) ? count : 0;
    }

    /// <summary>
    /// How many commits <c>origin/&lt;branch&gt;</c> has that the local branch lacks, from the refs already
    /// fetched (nothing is fetched). Null when there is no local branch or no origin ref; 0 when not behind. Never throws.
    /// </summary>
    public async Task<int?> GetCommitsBehindOriginAsync(string branch, string remote = "origin", CancellationToken ct = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(branch))
            {
                return null;
            }

            var name = branch.Trim();
            var local = await TryGetCommitAsync(HeadsPrefix + name, ct).ConfigureAwait(false);
            var remoteCommit = await TryGetCommitAsync($"{RemotesPrefix}{remote}/{name}", ct).ConfigureAwait(false);
            if (local is null || remoteCommit is null)
            {
                return null;
            }

            var result = await RunGitAsync(RepositoryPath, ["rev-list", "--count", $"{HeadsPrefix}{name}..{RemotesPrefix}{remote}/{name}"], ct).ConfigureAwait(false);
            return result.Succeeded && int.TryParse(result.StandardOutput.Trim(), out var count) ? count : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Names of the configured remotes (<c>git remote</c>).</summary>
    public async Task<IReadOnlyList<string>> ListRemotesAsync(CancellationToken ct = default)
    {
        var result = await RunGitAsync(RepositoryPath, ["remote"], ct).ConfigureAwait(false);
        return result.Succeeded
            ? result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
    }

    /// <summary>
    /// Files at <paramref name="path"/> in a commit: the file itself, or every file under a folder, as
    /// repository-relative paths with forward slashes, sorted. Empty when the path is not in the commit.
    /// </summary>
    public async Task<IReadOnlyList<string>> ListFilesAtAsync(string commit, string path, CancellationToken ct = default)
    {
        var normalized = path.Replace('\\', '/').Trim('/');
        var output = await RunCheckedAsync(RepositoryPath, ["-c", "core.quotepath=false", "ls-tree", "-r", "-z", "--full-tree", "--name-only", commit, "--", normalized], ct).ConfigureAwait(false);
        return output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Trim('\r', '\n'))
            .Where(f => f.Length > 0 && (f == normalized || f.StartsWith(normalized + "/", StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The text of one file in a commit (<c>git cat-file blob &lt;commit&gt;:&lt;path&gt;</c>).</summary>
    public Task<string> ReadFileAtAsync(string commit, string path, CancellationToken ct = default) =>
        RunCheckedAsync(RepositoryPath, ["cat-file", "blob", $"{commit}:{path.Replace('\\', '/')}"], ct);

    /// <summary>
    /// On Windows, runs <c>git config --local core.longpaths true</c> in the repository so later git commands in
    /// its worktrees (for example <c>git add --all</c>) do not fail with "Filename too long". Local config only,
    /// never global or system. Does nothing on other platforms. Returns true when the setting is on.
    /// The setting is written only when it is not on yet: all worktrees share .git/config, and parallel pool runs
    /// that wrote it every time raced for .git/config.lock (bug #578). When the write still loses that race, the
    /// setting is read again, as the other writer may have turned it on.
    /// </summary>
    public Task<bool> EnsureLongPathsAsync(CancellationToken ct = default) =>
        EnsureLongPathsAsync(OperatingSystem.IsWindows(), ct);

    /// <summary>Same as <see cref="EnsureLongPathsAsync(CancellationToken)"/> with the platform given (for tests).</summary>
    public async Task<bool> EnsureLongPathsAsync(bool isWindows, CancellationToken ct = default)
    {
        if (!isWindows)
        {
            return false;
        }

        if (await LongPathsOnAsync(ct).ConfigureAwait(false))
        {
            return true;
        }

        var write = await RunAsync(RepositoryPath, ["config", "--local", "core.longpaths", "true"], ct).ConfigureAwait(false);
        if (!write.Succeeded && !await LongPathsOnAsync(ct).ConfigureAwait(false))
        {
            throw new GitException($"git config --local core.longpaths true failed (exit code {write.ExitCode}): {write.StandardError.Trim()}");
        }

        return true;
    }

    private async Task<bool> LongPathsOnAsync(CancellationToken ct)
    {
        var result = await RunAsync(RepositoryPath, ["config", "--local", "--get", "core.longpaths"], ct).ConfigureAwait(false);
        return result.Succeeded && string.Equals(result.StandardOutput.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Runs <c>git worktree add -b &lt;branch&gt; &lt;path&gt; &lt;base&gt;</c>.</summary>
    public async Task AddWorktreeAsync(string path, string newBranch, string baseRevision, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await EnsureLongPathsAsync(ct).ConfigureAwait(false);
        await RunCheckedAsync(RepositoryPath, ["-c", "core.longpaths=true", "worktree", "add", "-b", newBranch, path, baseRevision], ct).ConfigureAwait(false);
        await ExcludeRunOutputAsync(path, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Run output that never belongs on a branch (D-069): test results, coverage and logs. A commit of a run drops
    /// them from the index too, for the folders an agent made for them under another name.
    /// </summary>
    public static readonly IReadOnlyList<string> RunOutputPatterns = ["TestResults/", "*.trx", "coverage*", "*.log", "node_modules/", ".venv/"];

    private static readonly string[] RunOutputPathspecs =
        [":(glob)**/TestResults/**", ":(glob)**/*.trx", ":(glob)**/coverage*", ":(glob)**/coverage*/**", ":(glob)**/*.log"];

    // Install folders made by commands.setup: never committed, even when .gitignore does not list them.
    private static readonly string[] InstallFolderPathspecs = [":(glob)**/node_modules/**", ":(glob)**/.venv/**"];

    /// <summary>Adds <see cref="RunOutputPatterns"/> to <c>info/exclude</c> of the repository the worktree belongs to, once.</summary>
    public async Task ExcludeRunOutputAsync(string worktreePath, CancellationToken ct = default)
    {
        var located = await RunGitAsync(worktreePath, ["rev-parse", "--git-path", "info/exclude"], ct).ConfigureAwait(false);
        if (!located.Succeeded || located.StandardOutput.Trim() is not { Length: > 0 } relative)
        {
            return;
        }

        var file = Path.GetFullPath(relative, Path.GetFullPath(worktreePath));
        // Every worktree of a repository shares this one file, and parallel slots set up their worktrees at the same
        // time: one writer at a time in this process, a few retries for another process (git, an indexer) holding it,
        // and never a failed run over it. The commit step leaves run output out by pathspec anyway.
        await ExcludeFileLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                    var have = File.Exists(file) ? File.ReadAllLines(file).Select(l => l.Trim()).ToHashSet(StringComparer.Ordinal) : [];
                    var missing = RunOutputPatterns.Where(p => !have.Contains(p)).ToList();
                    if (missing.Count > 0)
                    {
                        var prefix = File.Exists(file) && new FileInfo(file).Length > 0 ? Environment.NewLine : string.Empty;
                        File.AppendAllText(file, prefix + "# run output, never committed" + Environment.NewLine + string.Join(Environment.NewLine, missing) + Environment.NewLine);
                    }

                    return;
                }
                catch (IOException) when (attempt < ExcludeFileAttempts)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), ct).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    return;
                }
            }
        }
        finally
        {
            ExcludeFileLock.Release();
        }
    }

    private static readonly SemaphoreSlim ExcludeFileLock = new(1, 1);

    private const int ExcludeFileAttempts = 5;

    /// <summary>How many commits <paramref name="headRevision"/> has that <paramref name="baseRevision"/> lacks.</summary>
    public Task<int> CountCommitsAsync(string baseRevision, string headRevision, CancellationToken ct = default) =>
        CountAsync($"{baseRevision}..{headRevision}", ct);

    /// <summary>Runs <c>git worktree add &lt;path&gt; &lt;branch&gt;</c>: checks out a branch that already exists.</summary>
    public async Task AddWorktreeOnBranchAsync(string path, string branch, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await EnsureLongPathsAsync(ct).ConfigureAwait(false);
        await RunCheckedAsync(RepositoryPath, ["-c", "core.longpaths=true", "worktree", "add", path, branch], ct).ConfigureAwait(false);
    }

    /// <summary>Creates a local branch at a revision without checking it out.</summary>
    public Task CreateBranchAsync(string branch, string startPoint, CancellationToken ct = default) =>
        RunCheckedAsync(RepositoryPath, ["branch", branch, startPoint], ct);

    /// <summary>Moves a local branch to a commit, only while it still points at <paramref name="expected"/>. The branch must not be checked out.</summary>
    public Task MoveBranchAsync(string branch, string to, string expected, CancellationToken ct = default) =>
        RunCheckedAsync(RepositoryPath, ["update-ref", $"refs/heads/{branch}", to, expected], ct);

    /// <summary>Renames a local branch (used to keep a failed attempt before the next one).</summary>
    public Task RenameBranchAsync(string from, string to, CancellationToken ct = default) =>
        RunCheckedAsync(RepositoryPath, ["branch", "-m", from, to], ct);

    /// <summary>Force-deletes a local branch. The branch must not be checked out in a worktree.</summary>
    public Task DeleteBranchAsync(string branch, CancellationToken ct = default) =>
        RunCheckedAsync(RepositoryPath, ["branch", "-D", branch], ct);

    /// <summary>True when every commit of <paramref name="revision"/> is already in <paramref name="descendant"/>, so deleting the first loses nothing.</summary>
    public async Task<bool> IsAncestorAsync(string revision, string descendant, CancellationToken ct = default) =>
        (await RunGitAsync(RepositoryPath, ["merge-base", "--is-ancestor", revision, descendant], ct).ConfigureAwait(false)).Succeeded;

    /// <summary>True when a commit reachable from <paramref name="revision"/> has a message line that matches <paramref name="pattern"/> (a case-insensitive regular expression).</summary>
    public async Task<bool> HasCommitMessageAsync(string revision, string pattern, CancellationToken ct = default)
    {
        var result = await RunGitAsync(RepositoryPath, ["log", "-n", "1", "--format=%H", "-i", "-E", "--grep=" + pattern, revision], ct).ConfigureAwait(false);
        return result.Succeeded && result.StandardOutput.Trim().Length > 0;
    }

    /// <summary>The folders of the worktrees that have <paramref name="branch"/> checked out (normally none or one).</summary>
    public async Task<IReadOnlyList<string>> WorktreesOfBranchAsync(string branch, CancellationToken ct = default)
    {
        var result = await RunGitAsync(RepositoryPath, ["worktree", "list", "--porcelain"], ct).ConfigureAwait(false);
        var found = new List<string>();
        if (!result.Succeeded)
        {
            return found;
        }

        string? path = null;
        foreach (var line in result.StandardOutput.ReplaceLineEndings("\n").Split('\n'))
        {
            if (line.StartsWith("worktree ", StringComparison.Ordinal))
            {
                path = line["worktree ".Length..].Trim();
            }
            else if (line.StartsWith("branch ", StringComparison.Ordinal) && path is not null
                && string.Equals(line["branch ".Length..].Trim(), HeadsPrefix + branch, StringComparison.Ordinal)
                && !string.Equals(Path.GetFullPath(path).TrimEnd('\\', '/'), Path.GetFullPath(RepositoryPath).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
            {
                found.Add(path);
            }
        }

        return found;
    }

    /// <summary>Checks out an existing branch into a new worktree. The branch must not be checked out anywhere else.</summary>
    public async Task AddBranchWorktreeAsync(string path, string branch, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await EnsureLongPathsAsync(ct).ConfigureAwait(false);
        await RunCheckedAsync(RepositoryPath, ["-c", "core.longpaths=true", "worktree", "add", path, branch], ct).ConfigureAwait(false);
        await ExcludeRunOutputAsync(path, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Merges <paramref name="branch"/> into the branch checked out in <paramref name="worktreePath"/> with a merge commit.
    /// Returns the new head, or null (after aborting) when the merge conflicts.
    /// </summary>
    public async Task<string?> MergeNoFastForwardAsync(string worktreePath, string branch, string message, CancellationToken ct = default) =>
        (await MergeNoFastForwardWithConflictsAsync(worktreePath, branch, message, ct).ConfigureAwait(false)).Head;

    /// <summary>Like <see cref="MergeNoFastForwardAsync"/>, and when the merge conflicts also names the files that conflict (read before the merge is aborted).</summary>
    public async Task<(string? Head, IReadOnlyList<string> Conflicts)> MergeNoFastForwardWithConflictsAsync(string worktreePath, string branch, string message, CancellationToken ct = default)
    {
        var (head, conflicts) = await StartMergeAsync(worktreePath, branch, message, ct).ConfigureAwait(false);
        if (head is null)
        {
            await AbortMergeAsync(worktreePath, ct).ConfigureAwait(false);
        }

        return (head, conflicts);
    }

    /// <summary>
    /// Like <see cref="MergeNoFastForwardWithConflictsAsync"/>, but a conflicting merge stays in progress with the
    /// conflict markers in the files, so they can be resolved in place. Finish it with <see cref="CommitAllAsync"/>
    /// or undo it with <see cref="AbortMergeAsync"/>.
    /// </summary>
    public async Task<(string? Head, IReadOnlyList<string> Conflicts)> StartMergeAsync(string worktreePath, string branch, string message, CancellationToken ct = default)
    {
        var result = await RunGitAsync(worktreePath,
            ["-c", "user.name=" + Identity.Name, "-c", "user.email=" + Identity.Email, "-c", "commit.gpgsign=false", "merge", "--no-ff", "--no-edit", "-m", message, branch], ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            return (null, await UnmergedFilesAsync(worktreePath, ct).ConfigureAwait(false));
        }

        return ((await RunCheckedAsync(worktreePath, ["rev-parse", "HEAD"], ct).ConfigureAwait(false)).Trim(), []);
    }

    /// <summary>The files a merge in progress still has conflicts in.</summary>
    public async Task<IReadOnlyList<string>> UnmergedFilesAsync(string worktreePath, CancellationToken ct = default)
    {
        var unmerged = await RunGitAsync(worktreePath, ["diff", "--name-only", "--diff-filter=U"], ct).ConfigureAwait(false);
        return unmerged.Succeeded
            ? unmerged.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
    }

    public async Task AbortMergeAsync(string worktreePath, CancellationToken ct = default) =>
        await RunGitAsync(worktreePath, ["merge", "--abort"], ct).ConfigureAwait(false);

    /// <summary>Moves the checked-out branch of a worktree back to a commit, dropping what came after.</summary>
    public Task ResetHardAsync(string worktreePath, string commit, CancellationToken ct = default) =>
        RunCheckedAsync(worktreePath, ["reset", "--hard", commit], ct);

    /// <summary>Runs git in any folder and returns the result without throwing on a non-zero exit code.</summary>
    public static Task<ProcessResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken ct = default) =>
        RunGitAsync(workingDirectory, arguments, ct);

    /// <summary>Checks out a commit into a new worktree without creating a branch.</summary>
    public async Task AddDetachedWorktreeAsync(string path, string revision, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await EnsureLongPathsAsync(ct).ConfigureAwait(false);
        await RunCheckedAsync(RepositoryPath, ["-c", "core.longpaths=true", "worktree", "add", "--detach", path, revision], ct).ConfigureAwait(false);
    }

    /// <summary>Removes a worktree (even with local changes), deletes its folder and prunes git's records.</summary>
    public async Task RemoveWorktreeAsync(string path, CancellationToken ct = default)
    {
        var full = Path.GetFullPath(path);
        await RunGitAsync(RepositoryPath, ["worktree", "remove", "--force", "--force", full], ct).ConfigureAwait(false);
        if (Directory.Exists(full))
        {
            await DeleteDirectoryAsync(full).ConfigureAwait(false);
        }

        await RunGitAsync(RepositoryPath, ["worktree", "prune"], ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Stages everything in the worktree and commits it under <see cref="Identity"/>.
    /// Returns the new commit hash, or null when there was nothing to commit.
    /// </summary>
    public Task<string?> CommitAllAsync(string worktreePath, string message, CancellationToken ct = default, bool dropRunOutput = false) =>
        CommitAsync(worktreePath, message, [], allowEmpty: false, ct, dropRunOutput);

    /// <summary>Commits like <see cref="CommitAllAsync"/>, and also when nothing changed, so the message is recorded.</summary>
    public Task<string?> CommitAllOrEmptyAsync(string worktreePath, string message, CancellationToken ct = default, bool dropRunOutput = false) =>
        CommitAsync(worktreePath, message, ["--allow-empty"], allowEmpty: true, ct, dropRunOutput);

    /// <summary>
    /// Keeps what an agent had not committed when its run stopped: everything in the worktree becomes one commit on
    /// its branch. The repository's hooks are skipped, because unfinished work need not pass them and must not be
    /// lost over them. A merge in progress is aborted first, so no conflict markers are committed. Returns the new
    /// commit, or null when there was nothing to keep (also for a missing folder or a detached checkout).
    /// </summary>
    public async Task<string?> SaveUnfinishedWorkAsync(string worktreePath, string message, CancellationToken ct = default)
    {
        if (!Directory.Exists(worktreePath)
            || !(await RunGitAsync(worktreePath, ["symbolic-ref", "--quiet", "HEAD"], ct).ConfigureAwait(false)).Succeeded)
        {
            return null;
        }

        if ((await RunGitAsync(worktreePath, ["rev-parse", "--quiet", "--verify", "MERGE_HEAD"], ct).ConfigureAwait(false)).Succeeded)
        {
            await RunCheckedAsync(worktreePath, ["merge", "--abort"], ct).ConfigureAwait(false);
        }

        return await CommitAsync(worktreePath, message, ["--no-verify"], allowEmpty: false, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Deletes the index lock a killed git process left in a worktree. Only for a worktree whose run is known to be
    /// dead: a live git process needs its lock.
    /// </summary>
    public async Task RemoveStaleIndexLockAsync(string worktreePath, CancellationToken ct = default)
    {
        if (!Directory.Exists(worktreePath))
        {
            return;
        }

        var path = await RunGitAsync(worktreePath, ["rev-parse", "--git-path", "index.lock"], ct).ConfigureAwait(false);
        if (path.Succeeded && path.StandardOutput.Trim() is { Length: > 0 } relative)
        {
            var full = Path.GetFullPath(relative, Path.GetFullPath(worktreePath));
            if (File.Exists(full))
            {
                File.Delete(full);
            }
        }
    }

    private async Task<string?> CommitAsync(string worktreePath, string message, IReadOnlyList<string> extra, bool allowEmpty, CancellationToken ct, bool dropRunOutput = false)
    {
        if (StripAgentTrailers)
        {
            message = AgentTrailers.Strip(message);
        }

        await RunCheckedAsync(worktreePath, ["add", "--all"], ct).ConfigureAwait(false);
        await RunGitAsync(worktreePath, ["reset", "--quiet", "--", .. InstallFolderPathspecs], ct).ConfigureAwait(false);
        if (dropRunOutput)
        {
            await RunGitAsync(worktreePath, ["reset", "--quiet", "--", .. RunOutputPathspecs], ct).ConfigureAwait(false);
        }

        var status = await RunCheckedAsync(worktreePath, ["status", "--porcelain"], ct).ConfigureAwait(false);
        if (!allowEmpty && string.IsNullOrWhiteSpace(status))
        {
            return null;
        }

        await RunCheckedAsync(
            worktreePath,
            [
                "-c", "user.name=" + Identity.Name,
                "-c", "user.email=" + Identity.Email,
                "-c", "commit.gpgsign=false",
                "commit", "--quiet", "--no-edit", .. extra, "-m", message,
            ],
            ct,
            new Dictionary<string, string?>
            {
                ["GIT_AUTHOR_NAME"] = Identity.Name,
                ["GIT_AUTHOR_EMAIL"] = Identity.Email,
                ["GIT_COMMITTER_NAME"] = Identity.Name,
                ["GIT_COMMITTER_EMAIL"] = Identity.Email,
            }).ConfigureAwait(false);

        return (await RunCheckedAsync(worktreePath, ["rev-parse", "HEAD"], ct).ConfigureAwait(false)).Trim();
    }

    /// <summary>Unified diff between two revisions, with rename detection.</summary>
    public Task<string> GetDiffAsync(string baseRevision, string headRevision, CancellationToken ct = default) =>
        RunCheckedAsync(RepositoryPath, ["-c", "core.quotepath=false", "diff", "--no-color", "--no-ext-diff", "-M", baseRevision, headRevision], ct);

    /// <summary>Every changed file between two revisions with added and removed line counts.</summary>
    public async Task<IReadOnlyList<FileChange>> GetChangesAsync(string baseRevision, string headRevision, CancellationToken ct = default)
    {
        var numstat = await RunCheckedAsync(RepositoryPath, ["diff", "--no-color", "--no-ext-diff", "--numstat", "-M", "-z", baseRevision, headRevision], ct).ConfigureAwait(false);
        var nameStatus = await RunCheckedAsync(RepositoryPath, ["diff", "--no-color", "--no-ext-diff", "--name-status", "-M", "-z", baseRevision, headRevision], ct).ConfigureAwait(false);
        var raw = await RunCheckedAsync(RepositoryPath, ["diff", "--no-color", "--no-ext-diff", "--raw", "-M", "-z", baseRevision, headRevision], ct).ConfigureAwait(false);
        return ParseChanges(numstat, nameStatus, raw);
    }

    /// <summary>Paths whose old or new mode is a symlink (120000) or a submodule (160000), read from <c>--raw -z</c> output.</summary>
    private static (HashSet<string> Symlinks, HashSet<string> Submodules) ParseModes(string rawZ)
    {
        var symlinks = new HashSet<string>(StringComparer.Ordinal);
        var submodules = new HashSet<string>(StringComparer.Ordinal);
        var items = rawZ.Split('\0');
        for (var i = 0; i < items.Length; i++)
        {
            var meta = items[i].Trim('\n', '\r');
            if (!meta.StartsWith(':'))
            {
                continue;
            }

            var fields = meta.Split(' ');
            if (fields.Length < 5 || fields[4].Length == 0)
            {
                continue;
            }

            var count = fields[4][0] is 'R' or 'C' ? 2 : 1;
            if (i + count >= items.Length)
            {
                break;
            }

            var path = items[i + count];
            i += count;
            var oldMode = fields[0].TrimStart(':');
            var newMode = fields[1];
            if (oldMode == "120000" || newMode == "120000")
            {
                symlinks.Add(path);
            }

            if (oldMode == "160000" || newMode == "160000")
            {
                submodules.Add(path);
            }
        }

        return (symlinks, submodules);
    }

    /// <summary>Joins <c>--numstat -z</c> and <c>--name-status -z</c> output into file changes.</summary>
    public static IReadOnlyList<FileChange> ParseChanges(string numstatZ, string nameStatusZ, string? rawZ = null)
    {
        var (symlinkPaths, submodulePaths) = rawZ is null
            ? (new HashSet<string>(), new HashSet<string>())
            : ParseModes(rawZ);
        var lines = new Dictionary<string, (int Added, int Removed, bool Binary)>(StringComparer.Ordinal);
        var tokens = numstatZ.Split('\0');
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i].TrimStart('\n', '\r');
            if (token.Length == 0)
            {
                continue;
            }

            var parts = token.Split('\t', 3);
            if (parts.Length < 3)
            {
                continue;
            }

            var binary = parts[0] == "-" || parts[1] == "-"; // numstat shows "-" for binary files
            var added = int.TryParse(parts[0], out var a) ? a : 0;
            var removed = int.TryParse(parts[1], out var r) ? r : 0;
            string path;
            if (parts[2].Length == 0 && i + 2 < tokens.Length)
            {
                // Rename or copy: an empty path, then the old and the new path.
                path = tokens[i + 2];
                i += 2;
            }
            else
            {
                path = parts[2];
            }

            lines[path] = (added, removed, binary);
        }

        var changes = new List<FileChange>();
        var items = nameStatusZ.Split('\0');
        for (var i = 0; i < items.Length; i++)
        {
            var status = items[i].Trim('\n', '\r');
            if (status.Length == 0)
            {
                continue;
            }

            var letter = status[0];
            string path;
            string? oldPath = null;
            if (letter is 'R' or 'C')
            {
                if (i + 2 >= items.Length)
                {
                    break;
                }

                oldPath = items[i + 1];
                path = items[i + 2];
                i += 2;
            }
            else
            {
                if (i + 1 >= items.Length)
                {
                    break;
                }

                path = items[i + 1];
                i += 1;
            }

            var kind = letter switch
            {
                'A' => FileChangeKind.Added,
                'D' => FileChangeKind.Deleted,
                'R' => FileChangeKind.Renamed,
                'C' => FileChangeKind.Added,
                _ => FileChangeKind.Modified,
            };
            if (letter == 'C')
            {
                oldPath = null;
            }

            lines.TryGetValue(path, out var counts);
            changes.Add(new FileChange(path, kind, counts.Added, counts.Removed, oldPath, counts.Binary,
                symlinkPaths.Contains(path), submodulePaths.Contains(path)));
        }

        return changes;
    }

    private async Task<string> RunCheckedAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken ct,
        IReadOnlyDictionary<string, string?>? environment = null)
    {
        var result = await RunGitAsync(workingDirectory, arguments, ct, environment).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new GitException(
                $"git {string.Join(' ', arguments)} failed (exit code {result.ExitCode}): {result.StandardError.Trim()}");
        }

        return result.StandardOutput;
    }

    private static Task<ProcessResult> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken ct,
        IReadOnlyDictionary<string, string?>? environment = null)
    {
        var env = new Dictionary<string, string?>
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["LC_ALL"] = "C",
        };
        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                env[key] = value;
            }
        }

        return ProcessRunner.RunAsync("git", arguments, workingDirectory, GitTimeout, env, ct);
    }

    private static async Task DeleteDirectoryAsync(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(file, FileAttributes.Normal);
                }

                Directory.Delete(path, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 5)
            {
                await Task.Delay(200 * attempt).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>
/// A branch found by <see cref="GitClient.ResolveBranchAsync"/>: the name asked for, the full ref it
/// resolved to (<c>refs/heads/main</c> or <c>refs/remotes/origin/main</c>) and its commit.
/// </summary>
public sealed record ResolvedBranch(string Name, string Ref, string Commit)
{
    /// <summary>True when there is no local branch and a remote-tracking branch was used.</summary>
    public bool RemoteOnly => Ref.StartsWith("refs/remotes/", StringComparison.Ordinal);

    /// <summary>The ref without <c>refs/heads/</c> or <c>refs/remotes/</c>, for example "origin/main".</summary>
    public string ShortRef =>
        Ref.StartsWith("refs/remotes/", StringComparison.Ordinal) ? Ref["refs/remotes/".Length..]
        : Ref.StartsWith("refs/heads/", StringComparison.Ordinal) ? Ref["refs/heads/".Length..]
        : Ref;

    /// <summary>For a remote-only branch: what is used and the command that creates the local branch; otherwise null.</summary>
    public string? RemoteNote => RemoteOnly
        ? $"branch \"{Name}\" exists only as {ShortRef}; using {ShortRef} ({Commit[..Math.Min(12, Commit.Length)]}). To track it locally: git branch {Name} {ShortRef}"
        : null;
}

/// <summary>The result of <see cref="GitClient.FetchBranchAsync"/>: whether it worked and, when not, why.</summary>
public sealed record FetchResult(bool Succeeded, string Message);

/// <summary>
/// The base commit work starts from (<see cref="GitClient.ResolveBaseAsync"/>). <see cref="Behind"/> is how many commits
/// origin has that the local branch lacks; <see cref="LocalCommit"/> is set when origin was used instead of the stale local branch.
/// </summary>
public sealed record BaseResolution(ResolvedBranch Branch, int Behind, int Ahead, string? LocalCommit = null, string Remote = "origin")
{
    /// <summary>True when the local branch was behind and had no commit of its own, so origin/&lt;branch&gt; is used.</summary>
    public bool UsesOrigin => LocalCommit is not null;

    /// <summary>True when the local branch is used although origin has newer commits, because it has commits of its own.</summary>
    public bool StaleLocal => Behind > 0 && LocalCommit is null;

    /// <summary>What a person should know about the choice, or null when the local branch is up to date.</summary>
    public string? Note => UsesOrigin
        ? $"the local {Branch.Name} is {Behind} commits behind {Remote}/{Branch.Name} and has no commit of its own, so {Remote}/{Branch.Name} ({Short(Branch.Commit)}) is used"
        : StaleLocal
            ? $"the local {Branch.Name} ({Short(Branch.Commit)}) is {Behind} commits behind {Remote}/{Branch.Name} and has {Ahead} commit(s) of its own, so the local branch is used"
            : null;

    private static string Short(string commit) => commit[..Math.Min(12, commit.Length)];
}

/// <summary>A git command failed. The message includes git's own error text.</summary>
public sealed class GitException(string message) : Exception(message);
