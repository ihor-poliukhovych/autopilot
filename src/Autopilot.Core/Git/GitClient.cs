using System.Security.Cryptography;
using System.Text;
using Autopilot.Core.Gate;
using Autopilot.Core.Paths;
using Autopilot.Core.Process;
using LibGit2Sharp;

namespace Autopilot.Core.Git;

/// <summary>The name and email the harness commits under.</summary>
public sealed record GitIdentity(string Name, string Email)
{
    public static GitIdentity Default { get; } = new("Autopilot", "autopilot@localhost");

    /// <summary>True when the identity is the built-in placeholder, which nobody chose for the repository.</summary>
    public bool IsPlaceholder =>
        string.Equals(Name?.Trim(), Default.Name, StringComparison.Ordinal)
        && string.Equals(Email?.Trim(), Default.Email, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Git for one repository. Reads of refs, commits, trees and config run in-process (<see cref="LibGitReader"/>, D-101);
/// everything that changes the repository or the files runs the git command line.
/// </summary>
public sealed partial class GitClient
{
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(5);

    private const string HeadsPrefix = "refs/heads/";
    private const string RemotesPrefix = "refs/remotes/";

    public GitClient(string repositoryPath, GitIdentity? identity = null)
    {
        RepositoryPath = Path.GetFullPath(repositoryPath);
        Identity = identity ?? GitIdentity.Default;
    }

    /// <summary>
    /// The client of a project's pipeline: its identity, trailer stripping and hook rules come from the config in this one place
    /// (hooks off with <c>sandbox.runAs</c>, <see cref="GitHooks.OffFor"/>).
    /// </summary>
    public static GitClient ForConfig(string repositoryPath, Config.AutopilotConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new GitClient(repositoryPath, config.Identity is { } id ? new GitIdentity(id.Name, id.Email) : null)
        {
            StripAgentTrailers = config.StripAgentTrailers,
            HooksOff = GitHooks.OffFor(config),
            PassEnvironment = config.PassEnvironment,
        };
    }

    /// <summary>Any folder inside the repository; commands run from here.</summary>
    public string RepositoryPath { get; }

    public GitIdentity Identity { get; }

    /// <summary>When true, the commits this client makes lose agent trailers (see <see cref="AgentTrailers"/>). Default off.</summary>
    public bool StripAgentTrailers { get; init; }

    /// <summary>
    /// True with <c>sandbox.runAs</c> (decided in <see cref="GitHooks.OffFor"/>): <c>git commit</c> runs no repository hook either
    /// (ADR 0327). Every other call of this client runs without hooks in any case.
    /// </summary>
    public bool HooksOff { get; init; }

    /// <summary>Variables set only for reading the owner's global git settings (<c>HOME</c>, <c>XDG_CONFIG_HOME</c>); tests use it instead of changing the process.</summary>
    public IReadOnlyDictionary<string, string?>? GlobalConfigEnvironment { get; init; }

    /// <summary>The project's <c>passEnvironment</c>: variables a hook of a commit may see besides the allow-list.</summary>
    public IReadOnlyList<string> PassEnvironment { get; init; } = [];

    /// <summary>How removing or resetting a worktree folder copes with a lock held by a leftover build server. Tests replace it.</summary>
    public LockedFolderRetry FolderRetry { get; init; } = LockedFolderRetry.Default;

    /// <summary>Returns the top-level folder of the repository that contains <paramref name="path"/>, or null.</summary>
    public static async Task<string?> FindRepositoryRootAsync(string path, CancellationToken ct = default)
    {
        if (!Directory.Exists(path))
        {
            return null;
        }

        if (LibGitReader.TryRead(path, WorkingFolder, out var root))
        {
            return root;
        }

        var result = await RunGitAsync(path, ["rev-parse", "--show-toplevel"], ct).ConfigureAwait(false);
        return result.Succeeded ? Path.GetFullPath(result.StandardOutput.Trim()) : null;
    }

    // The top-level folder of a repository's working tree, or null for a bare repository (like git rev-parse --show-toplevel).
    private static string? WorkingFolder(Repository repository) =>
        repository.Info.WorkingDirectory is { } folder
            ? Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : null;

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

        return Path.Combine(WorktreesFolder(), $"{name}-{hash}");
    }

    /// <summary>
    /// The folder that holds the worktrees of every repository. DoNotVerify: on Linux the plain call returns an empty string
    /// when ~/.local/share does not exist yet, and the worktree root would become a relative path.
    /// </summary>
    public static string WorktreesFolder() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "autopilot",
        "worktrees");

    public async Task<string> GetRepositoryRootAsync(CancellationToken ct = default)
    {
        if (LibGitReader.TryRead(RepositoryPath, WorkingFolder, out var root) && root is not null)
        {
            return root;
        }

        return Path.GetFullPath((await RunCheckedAsync(RepositoryPath, ["rev-parse", "--show-toplevel"], ct).ConfigureAwait(false)).Trim());
    }

    /// <summary>Full commit hash of a revision (branch, tag, HEAD, hash).</summary>
    public async Task<string> GetCommitAsync(string revision, CancellationToken ct = default) =>
        await PeelAsync<Commit>(revision, "commit", ct).ConfigureAwait(false)
        ?? (await RunCheckedAsync(RepositoryPath, ["rev-parse", "--verify", "--quiet", revision + "^{commit}"], ct).ConfigureAwait(false)).Trim();

    /// <summary>Hash of the tree (the files) of a revision. Two commits with the same files have the same tree.</summary>
    public async Task<string> GetTreeAsync(string revision, CancellationToken ct = default) =>
        await PeelAsync<Tree>(revision, "tree", ct).ConfigureAwait(false)
        ?? (await RunCheckedAsync(RepositoryPath, ["rev-parse", "--verify", "--quiet", revision + "^{tree}"], ct).ConfigureAwait(false)).Trim();

    public Task<string?> TryGetCommitAsync(string revision, CancellationToken ct = default) =>
        PeelAsync<Commit>(revision, "commit", ct);

    // The hash of a revision peeled to a commit or a tree, or null when there is none.
    private async Task<string?> PeelAsync<T>(string revision, string type, CancellationToken ct)
        where T : GitObject
    {
        if (LibGitReader.TryRead(RepositoryPath, r => LibGitReader.Peel<T>(r, revision)?.Sha, out var sha))
        {
            return sha;
        }

        var result = await RunGitAsync(RepositoryPath, ["rev-parse", "--verify", "--quiet", $"{revision}^{{{type}}}"], ct).ConfigureAwait(false);
        return result.Succeeded ? result.StandardOutput.Trim() : null;
    }

    public async Task<string?> GetCurrentBranchAsync(CancellationToken ct = default)
    {
        if (LibGitReader.TryRead(RepositoryPath, r => r.Info.IsHeadDetached ? null : r.Head.FriendlyName, out var name))
        {
            return name;
        }

        var result = await RunGitAsync(RepositoryPath, ["symbolic-ref", "--quiet", "--short", "HEAD"], ct).ConfigureAwait(false);
        return result.Succeeded ? result.StandardOutput.Trim() : null;
    }

    public async Task<bool> BranchExistsAsync(string branch, CancellationToken ct = default)
    {
        if (LibGitReader.TryRead(RepositoryPath, r => r.Refs[HeadsPrefix + branch] is not null, out var exists))
        {
            return exists;
        }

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

        var behind = await CountAsync(resolved.Commit, origin, ct).ConfigureAwait(false);
        if (behind == 0)
        {
            return new BaseResolution(resolved, 0, 0, null, remote);
        }

        var ahead = await CountAsync(origin, resolved.Commit, ct).ConfigureAwait(false);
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
            if (IsRemoteName(remote)
                && LibGitReader.TryRead(RepositoryPath, r => r.Network.Remotes[remote] is null, out var missing) && missing)
            {
                // The first line git fetch prints for a remote that is not configured, without starting it.
                return new FetchResult(false, $"fatal: '{remote}' does not appear to be a git repository");
            }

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

    // A configured remote's name, not a URL or a path (git fetch takes both).
    private static bool IsRemoteName(string remote) =>
        remote.Length > 0 && remote.IndexOfAny(['/', '\\', ':', '.']) < 0;

    // How many commits head has that base lacks (git rev-list --count base..head); 0 when either is unknown.
    private async Task<int> CountAsync(string baseRevision, string headRevision, CancellationToken ct)
    {
        if (LibGitReader.TryRead(RepositoryPath, r => CountAhead(r, baseRevision, headRevision), out var counted))
        {
            return counted ?? 0;
        }

        var result = await RunGitAsync(RepositoryPath, ["rev-list", "--count", $"{baseRevision}..{headRevision}"], ct).ConfigureAwait(false);
        return result.Succeeded && int.TryParse(result.StandardOutput.Trim(), out var count) ? count : 0;
    }

    private static int? CountAhead(Repository repository, string baseRevision, string headRevision)
    {
        var baseCommit = LibGitReader.Peel<Commit>(repository, baseRevision);
        var headCommit = LibGitReader.Peel<Commit>(repository, headRevision);
        return baseCommit is null || headCommit is null
            ? null
            : repository.ObjectDatabase.CalculateHistoryDivergence(headCommit, baseCommit).AheadBy ?? 0;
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

            return await CountAsync(local, remoteCommit, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Names of the configured remotes (<c>git remote</c>).</summary>
    public async Task<IReadOnlyList<string>> ListRemotesAsync(CancellationToken ct = default)
    {
        if (LibGitReader.TryRead(RepositoryPath, r => (IReadOnlyList<string>)r.Network.Remotes.Select(remote => remote.Name).ToList(), out var names))
        {
            return names;
        }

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
        if (LibGitReader.TryRead(RepositoryPath, r => FilesAt(r, commit, normalized), out var files) && files is not null)
        {
            return files;
        }

        var output = await RunCheckedAsync(RepositoryPath, ["-c", "core.quotepath=false", "ls-tree", "-r", "-z", "--full-tree", "--name-only", commit, "--", normalized], ct).ConfigureAwait(false);
        return output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Trim('\r', '\n'))
            .Where(f => f.Length > 0 && (f == normalized || f.StartsWith(normalized + "/", StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Every file of a commit as repository-relative paths with forward slashes, sorted.</summary>
    public async Task<IReadOnlyList<string>> ListAllFilesAtAsync(string commit, CancellationToken ct = default)
    {
        var output = await RunCheckedAsync(RepositoryPath, ["-c", "core.quotepath=false", "ls-tree", "-r", "-z", "--full-tree", "--name-only", commit], ct).ConfigureAwait(false);
        return output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(f => f.Trim('\r', '\n'))
            .Where(f => f.Length > 0)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    // The files at a path in a commit, like the git ls-tree call above; null when the commit is unknown (git.exe then names the error).
    private static IReadOnlyList<string>? FilesAt(Repository repository, string commit, string normalized)
    {
        var tree = LibGitReader.Peel<Tree>(repository, commit);
        if (tree is null)
        {
            return null;
        }

        if (normalized.Length == 0 || tree[normalized] is not { } entry)
        {
            return [];
        }

        var found = new List<string>();
        if (entry.Target is Tree folder)
        {
            AddFiles(folder, normalized, found);
        }
        else
        {
            found.Add(normalized);
        }

        found.Sort(StringComparer.Ordinal);
        return found;
    }

    private static void AddFiles(Tree tree, string prefix, List<string> found)
    {
        foreach (var entry in tree)
        {
            var path = prefix + "/" + entry.Name;
            if (entry.Target is Tree folder)
            {
                AddFiles(folder, path, found);
            }
            else
            {
                found.Add(path);
            }
        }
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
    /// setting is read again, as the other writer may have turned it on. Once this client has seen the setting on, it
    /// does not read it again (D-100): a new client reads it.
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

        if (_longPathsOn || await LongPathsOnAsync(ct).ConfigureAwait(false))
        {
            _longPathsOn = true;
            return true;
        }

        var write = await RunAsync(RepositoryPath, ["config", "--local", "core.longpaths", "true"], ct).ConfigureAwait(false);
        if (!write.Succeeded && !await LongPathsOnAsync(ct).ConfigureAwait(false))
        {
            throw new GitException($"git config --local core.longpaths true failed (exit code {write.ExitCode}): {write.StandardError.Trim()}");
        }

        _longPathsOn = true;
        return true;
    }

    // Set once the setting is known to be on; a race only costs one more read.
    private volatile bool _longPathsOn;

    private async Task<bool> LongPathsOnAsync(CancellationToken ct)
    {
        if (LibGitReader.TryRead(RepositoryPath, r => r.Config.Get<string>("core.longpaths", ConfigurationLevel.Local)?.Value, out var value))
        {
            return string.Equals(value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
        }

        var result = await RunAsync(RepositoryPath, ["config", "--local", "--get", "core.longpaths"], ct).ConfigureAwait(false);
        return result.Succeeded && string.Equals(result.StandardOutput.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Creates the folder that will hold a new worktree and the shared worktrees folder, private to the owner outside
    /// Windows (ADR 0322). Every method that adds a worktree calls it.
    /// </summary>
    private static void CreateWorktreeParent(string path)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(parent);
        Workspace.PrivateFolder.Ensure(parent);
        Workspace.PrivateFolder.Ensure(WorktreesFolder());
    }

    /// <summary>Runs <c>git worktree add -b &lt;branch&gt; &lt;path&gt; &lt;base&gt;</c>.</summary>
    public async Task AddWorktreeAsync(string path, string newBranch, string baseRevision, CancellationToken ct = default)
    {
        CreateWorktreeParent(path);
        await EnsureLongPathsAsync(ct).ConfigureAwait(false);
        await AddWorktreeSerialisedAsync(path, ["-b", newBranch, path, baseRevision], newBranch, ct).ConfigureAwait(false);
        await ExcludeRunOutputAsync(path, ct).ConfigureAwait(false);
    }

    // Git writes shared metadata (.git/worktrees/<name>/commondir, config, locks) while it adds a worktree, and two adds
    // at the same time on one repository can fail on it (issue #1126). A remove or a prune takes part in the race too:
    // it deletes .git/worktrees when the last entry goes, also between two steps of an add, and a prune can take the
    // entry an add has not finished. So one add, remove or prune at a time in this process. When another process still
    // wins the race, the half-made worktree is removed and the add runs once more. The lock is not reentrant.
    private static readonly SemaphoreSlim WorktreeLock = new(1, 1);

    /// <summary>Test seam: answers a <c>worktree add</c> attempt (arguments, attempt number) instead of git. Null runs git.</summary>
    internal Func<IReadOnlyList<string>, int, ProcessResult?>? WorktreeAddIntercept { get; init; }

    private async Task AddWorktreeSerialisedAsync(string path, IReadOnlyList<string> addArguments, string? newBranch, CancellationToken ct)
    {
        IReadOnlyList<string> arguments = ["-c", "core.longpaths=true", "worktree", "add", .. addArguments];
        await WorktreeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // A folder that is already there belongs to the caller: a retry must not delete it.
            var folderExisted = Directory.Exists(path);
            var folderHadContent = folderExisted && Directory.EnumerateFileSystemEntries(path).Any();
            var branchExisted = newBranch is not null && await BranchExistsAsync(newBranch, ct).ConfigureAwait(false);
            for (var attempt = 1; ; attempt++)
            {
                var result = WorktreeAddIntercept?.Invoke(arguments, attempt)
                    ?? await RunGitAsync(RepositoryPath, arguments, ct).ConfigureAwait(false);
                if (result.Succeeded)
                {
                    return;
                }

                if (attempt == 1 && IsWorktreeAddRace(result.StandardError))
                {
                    await CleanHalfMadeWorktreeAsync(path, folderExisted, folderHadContent, newBranch is not null && !branchExisted ? newBranch : null, ct).ConfigureAwait(false);
                    continue;
                }

                throw new GitException(
                    $"git {string.Join(' ', arguments)} failed (exit code {result.ExitCode}): {result.StandardError.Trim()}");
            }
        }
        finally
        {
            WorktreeLock.Release();
        }
    }

    /// <summary>Runs <c>git worktree prune</c>: drops the records of worktrees whose folders are gone.</summary>
    public Task PruneWorktreesAsync(CancellationToken ct = default) => RunWorktreeCommandAsync(["worktree", "prune"], ct);

    // Holds the lock for one git command only, so that our own deletion of a large folder does not keep others waiting.
    private async Task RunWorktreeCommandAsync(IReadOnlyList<string> arguments, CancellationToken ct)
    {
        await WorktreeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await RunGitAsync(RepositoryPath, arguments, ct).ConfigureAwait(false);
        }
        finally
        {
            WorktreeLock.Release();
        }
    }

    private static bool IsWorktreeAddRace(string error) =>
        error.Contains("commondir", StringComparison.OrdinalIgnoreCase)
        // .git/worktrees was removed by another process just before git made the new entry in it.
        || (error.Contains("could not create directory of", StringComparison.OrdinalIgnoreCase)
            && error.Contains("worktrees/", StringComparison.OrdinalIgnoreCase))
        || (error.Contains(".lock", StringComparison.OrdinalIgnoreCase)
            && (error.Contains("Unable to create", StringComparison.OrdinalIgnoreCase) || error.Contains("could not lock", StringComparison.OrdinalIgnoreCase)));

    private async Task CleanHalfMadeWorktreeAsync(string path, bool folderExisted, bool folderHadContent, string? createdBranch, CancellationToken ct)
    {
        var full = Path.GetFullPath(path);
        var common = await RunGitAsync(RepositoryPath, ["rev-parse", "--git-common-dir"], ct).ConfigureAwait(false);
        if (common.Succeeded && common.StandardOutput.Trim() is { Length: > 0 } commonDir)
        {
            var entries = Path.Combine(Path.GetFullPath(commonDir, Path.GetFullPath(RepositoryPath)), "worktrees");
            if (Directory.Exists(entries))
            {
                var name = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                foreach (var entry in Directory.GetDirectories(entries))
                {
                    // The name tells nothing when the entry names its folder: another worktree can have the same leaf name.
                    var gitdir = Path.Combine(entry, "gitdir");
                    var target = File.Exists(gitdir) ? File.ReadAllText(gitdir).Trim() : string.Empty;
                    var ours = target.Length == 0
                        ? string.Equals(Path.GetFileName(entry), name, StringComparison.Ordinal)
                        // A folder with content was there before the add, so an entry that points to it is not from this add.
                        : !folderHadContent && SamePathComparer.Same(Path.GetFullPath(target, entry), Path.Combine(full, ".git"));
                    if (ours)
                    {
                        TryDelete(entry);
                    }
                }
            }
        }

        // A folder that was there and empty is emptied again for the retry, and stays.
        if (!folderHadContent)
        {
            TryDelete(full, keepFolder: folderExisted);
        }

        await RunGitAsync(RepositoryPath, ["worktree", "prune"], ct).ConfigureAwait(false);
        if (createdBranch is not null && await BranchExistsAsync(createdBranch, ct).ConfigureAwait(false))
        {
            await RunGitAsync(RepositoryPath, ["branch", "-D", createdBranch], ct).ConfigureAwait(false);
        }

        static void TryDelete(string folder, bool keepFolder = false)
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                    {
                        File.SetAttributes(file, FileAttributes.Normal);
                    }

                    Directory.Delete(folder, recursive: true);
                    if (keepFolder)
                    {
                        Directory.CreateDirectory(folder);
                    }
                }
            }
            catch (IOException)
            {
                // Best-effort cleanup: a folder that stays locked is cleared by the next run or by hand.
            }
            catch (UnauthorizedAccessException)
            {
                // Same as a locked folder: cleanup is best effort.
            }
        }
    }

    /// <summary>
    /// Run output that never belongs on a branch (D-069): test results, coverage and logs. A commit of a run drops
    /// them from the index too, for the folders an agent made for them under another name.
    /// </summary>
    public static readonly IReadOnlyList<string> RunOutputPatterns = ["TestResults/", "*.trx", "coverage*", "*.log", "node_modules/", ".venv/"];

    private static readonly string[] RunOutputPathspecs =
        [":(glob)**/TestResults/**", ":(glob)**/*.trx", ":(glob)**/coverage*", ":(glob)**/coverage*/**", ":(glob)**/*.log"];

    // Install folders made by commands.setup: never committed, even when .gitignore does not list them.
    internal static readonly string[] InstallFolderPathspecs = [":(glob)**/node_modules/**", ":(glob)**/.venv/**"];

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
        CountAsync(baseRevision, headRevision, ct);

    /// <summary>Runs <c>git worktree add &lt;path&gt; &lt;branch&gt;</c>: checks out a branch that already exists.</summary>
    public async Task AddWorktreeOnBranchAsync(string path, string branch, CancellationToken ct = default)
    {
        CreateWorktreeParent(path);
        await EnsureLongPathsAsync(ct).ConfigureAwait(false);
        await AddWorktreeSerialisedAsync(path, [path, branch], null, ct).ConfigureAwait(false);
    }

    /// <summary>Creates a local branch at a revision without checking it out.</summary>
    public Task CreateBranchAsync(string branch, string startPoint, CancellationToken ct = default) =>
        RunCheckedAsync(RepositoryPath, ["branch", branch, startPoint], ct);

    /// <summary>Moves a local branch to a commit, only while it still points at <paramref name="expected"/>. The branch must not be checked out.</summary>
    public Task MoveBranchAsync(string branch, string to, string expected, CancellationToken ct = default) =>
        RunCheckedAsync(RepositoryPath, ["update-ref", $"refs/heads/{branch}", to, expected], ct);

    /// <summary>
    /// Keeps a failed attempt's branch under another name before the next attempt: creates <paramref name="to"/> at the
    /// commit of <paramref name="from"/>, then deletes <paramref name="from"/>. Unlike <c>git branch -m</c> it does not
    /// need the branch to have a reflog. A failure is a <see cref="BranchKeepException"/> naming the branch and git's error.
    /// </summary>
    public async Task KeepBranchAsync(string from, string to, CancellationToken ct = default)
    {
        try
        {
            await RunCheckedAsync(RepositoryPath, ["branch", to, from], ct).ConfigureAwait(false);
            await RunCheckedAsync(RepositoryPath, ["branch", "-D", from], ct).ConfigureAwait(false);
        }
        catch (GitException ex)
        {
            throw new BranchKeepException(from, to, ex.Message);
        }
    }

    /// <summary>Force-deletes a local branch. The branch must not be checked out in a worktree.</summary>
    public Task DeleteBranchAsync(string branch, CancellationToken ct = default) =>
        RunCheckedAsync(RepositoryPath, ["branch", "-D", branch], ct);

    /// <summary>True when every commit of <paramref name="revision"/> is already in <paramref name="descendant"/>, so deleting the first loses nothing.</summary>
    public async Task<bool> IsAncestorAsync(string revision, string descendant, CancellationToken ct = default)
    {
        if (LibGitReader.TryRead(RepositoryPath, r => IsAncestor(r, revision, descendant), out var ancestor))
        {
            return ancestor;
        }

        return (await RunGitAsync(RepositoryPath, ["merge-base", "--is-ancestor", revision, descendant], ct).ConfigureAwait(false)).Succeeded;
    }

    private static bool IsAncestor(Repository repository, string revision, string descendant)
    {
        var older = LibGitReader.Peel<Commit>(repository, revision);
        var newer = LibGitReader.Peel<Commit>(repository, descendant);
        return older is not null && newer is not null
            && (older.Sha == newer.Sha || repository.ObjectDatabase.FindMergeBase(older, newer)?.Sha == older.Sha);
    }

    /// <summary>The best common ancestor of two revisions, or null when they share none.</summary>
    public async Task<string?> MergeBaseAsync(string first, string second, CancellationToken ct = default)
    {
        var result = await RunGitAsync(RepositoryPath, ["merge-base", first, second], ct).ConfigureAwait(false);
        return result.Succeeded && result.StandardOutput.Trim() is { Length: > 0 } commit ? commit : null;
    }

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
        CreateWorktreeParent(path);
        await EnsureLongPathsAsync(ct).ConfigureAwait(false);
        await AddWorktreeSerialisedAsync(path, [path, branch], null, ct).ConfigureAwait(false);
        await ExcludeRunOutputAsync(path, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Merges <paramref name="branch"/> into the branch checked out in <paramref name="worktreePath"/> with a merge commit.
    /// Returns the new head, or null (after aborting)
    /// when the merge conflicts; then it also names the files that conflict (read before the merge is aborted).
    /// </summary>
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

        return (await HeadCommitAsync(worktreePath, ct).ConfigureAwait(false), []);
    }

    /// <summary>The files a merge in progress still has conflicts in.</summary>
    public async Task<IReadOnlyList<string>> UnmergedFilesAsync(string worktreePath, CancellationToken ct = default)
    {
        var unmerged = await RunGitAsync(worktreePath, ["diff", "--name-only", "--diff-filter=U"], ct).ConfigureAwait(false);
        return unmerged.Succeeded
            ? unmerged.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
    }

    /// <summary>
    /// Undoes a merge in progress and does not throw when git refuses. The index is refreshed first (a stale stat cache
    /// gives "not uptodate"), and <c>git reset --merge</c> is tried when <c>git merge --abort</c> fails.
    /// </summary>
    public async Task AbortMergeAsync(string worktreePath, CancellationToken ct = default) =>
        await TryAbortMergeAsync(worktreePath, ct).ConfigureAwait(false);

    /// <summary>For tests: answers a command of the merge abort instead of git; null lets git run.</summary>
    internal Func<IReadOnlyList<string>, ProcessResult?>? MergeAbortIntercept { get; init; }

    // False when a merge is still in progress.
    private async Task<bool> TryAbortMergeAsync(string worktreePath, CancellationToken ct)
    {
        Task<ProcessResult> Git(params string[] arguments) =>
            MergeAbortIntercept?.Invoke(arguments) is { } answered ? Task.FromResult(answered) : RunGitAsync(worktreePath, arguments, ct);

        await Git("update-index", "-q", "--refresh").ConfigureAwait(false);

        // Without a merge in progress a reset --merge would only drop what is staged.
        return (await Git("merge", "--abort").ConfigureAwait(false)).Succeeded
            || !await MergeInProgressAsync(worktreePath, ct).ConfigureAwait(false)
            || (await Git("reset", "--merge").ConfigureAwait(false)).Succeeded;
    }

    // The last resort when git refuses to undo a merge: forget that there is one, so what is in the worktree can be
    // committed as it is. A conflicted file that still has conflict markers goes back to the branch's own version.
    private async Task ForgetMergeAsync(string worktreePath, CancellationToken ct)
    {
        var unmerged = await RunCheckedAsync(worktreePath, ["diff", "--name-only", "--diff-filter=U", "-z"], ct).ConfigureAwait(false);
        foreach (var file in unmerged.Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal))
        {
            var full = Path.Combine(worktreePath, file);
            if (File.Exists(full) && File.ReadLines(full).Any(line => line.StartsWith("<<<<<<< ", StringComparison.Ordinal))
                && !(await RunGitAsync(worktreePath, ["--literal-pathspecs", "checkout", "HEAD", "--", file], ct).ConfigureAwait(false)).Succeeded)
            {
                // The branch does not have the file.
                File.Delete(full);
            }
        }

        foreach (var name in (string[])["MERGE_HEAD", "MERGE_MSG", "MERGE_MODE"])
        {
            var path = (await RunCheckedAsync(worktreePath, ["rev-parse", "--git-path", name], ct).ConfigureAwait(false)).Trim();
            File.Delete(Path.GetFullPath(path, Path.GetFullPath(worktreePath)));
        }
    }

    /// <summary>Moves the checked-out branch of a worktree back to a commit, dropping what came after.</summary>
    public Task ResetHardAsync(string worktreePath, string commit, CancellationToken ct = default) =>
        FolderRetry.RunAsync(worktreePath, RepositoryPath, async () =>
        {
            var result = await RunGitAsync(worktreePath, ["reset", "--hard", commit], ct).ConfigureAwait(false);
            if (result.Succeeded)
            {
                return;
            }

            var message = $"git reset --hard {commit} failed (exit code {result.ExitCode}): {result.StandardError.Trim()}";
            throw LockedFolderRetry.LooksLocked(result.StandardError) ? new IOException(message) : new GitException(message);
        }, ct);

    /// <summary>
    /// Puts a worktree and its branch back to a commit, whatever HEAD points at now, and deletes the files git does not track, untracked repositories included. Ignored files and
    /// the install folders of <c>commands.setup</c> stay; what is ignored is decided by the ignore files of that commit.
    /// </summary>
    public async Task DiscardChangesAsync(string worktreePath, string branch, string commit, CancellationToken ct = default)
    {
        // An agent can leave HEAD detached or on another branch: the reset then moves something else.
        await RunCheckedAsync(worktreePath, ["symbolic-ref", "HEAD", "refs/heads/" + branch], ct).ConfigureAwait(false);
        await ResetHardAsync(worktreePath, commit, ct).ConfigureAwait(false);
        // An untracked .gitignore still hides files while it is deleted, so clean runs again until it finds nothing. Every pass
        // deletes something; the limit only ends a loop with a process that keeps writing files.
        for (var pass = 0; pass < MaxCleanPasses; pass++)
        {
            var removed = string.Empty;
            await FolderRetry.RunAsync(worktreePath, RepositoryPath, async () =>
            {
                var result = await RunGitAsync(worktreePath, ["clean", "--force", "--force", "-d", "--exclude=node_modules", "--exclude=.venv"], ct).ConfigureAwait(false);
                removed = result.StandardOutput;
                if (!result.Succeeded)
                {
                    var message = $"git clean failed (exit code {result.ExitCode}): {result.StandardError.Trim()}";
                    throw LockedFolderRetry.LooksLocked(result.StandardError) ? new IOException(message) : new GitException(message);
                }
            }, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(removed))
            {
                return;
            }
        }

        throw new GitException($"git clean still found files to delete after {MaxCleanPasses} passes.");
    }

    private const int MaxCleanPasses = 5000;

    /// <summary>True while a merge that conflicted waits for its commit.</summary>
    public static async Task<bool> MergeInProgressAsync(string worktreePath, CancellationToken ct = default) =>
        (await RunGitAsync(worktreePath, ["rev-parse", "--quiet", "--verify", "MERGE_HEAD"], ct).ConfigureAwait(false)).Succeeded;

    /// <summary>The paths that differ from the last commit, ignored files left out. A folder git does not track is one path that ends with '/'.</summary>
    public async Task<IReadOnlyList<string>> UncommittedPathsAsync(string worktreePath, CancellationToken ct = default) =>
        [.. (await RunCheckedAsync(worktreePath, ["status", "--porcelain", "-z", "--no-branch", "--no-renames", "--untracked-files=normal"], ct).ConfigureAwait(false))
            .TrimEnd('\r', '\n').Split('\0', StringSplitOptions.RemoveEmptyEntries).Where(e => e.Length > 3).Select(e => e[3..])];

    /// <summary>Runs git in any folder and returns the result without throwing on a non-zero exit code.</summary>
    public static Task<ProcessResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken ct = default) =>
        RunGitAsync(workingDirectory, arguments, ct);

    /// <summary>Checks out a commit into a new worktree without creating a branch.</summary>
    public async Task AddDetachedWorktreeAsync(string path, string revision, CancellationToken ct = default)
    {
        CreateWorktreeParent(path);
        await EnsureLongPathsAsync(ct).ConfigureAwait(false);
        await AddWorktreeSerialisedAsync(path, ["--detach", path, revision], null, ct).ConfigureAwait(false);
    }

    /// <summary>Removes a worktree (even with local changes), deletes its folder and prunes git's records.</summary>
    public async Task RemoveWorktreeAsync(string path, CancellationToken ct = default)
    {
        var full = Path.GetFullPath(path);
        // Build servers are shut down only when a folder is really locked (in FolderRetry): the shutdown is
        // machine-wide and would also stop the builds of other pool slots.
        await RunWorktreeCommandAsync(["worktree", "remove", "--force", "--force", full], ct).ConfigureAwait(false);
        if (Directory.Exists(full))
        {
            await FolderRetry.RunAsync(full, RepositoryPath, () =>
            {
                WorktreeFiles.DeleteDirectory(full);
                return Task.CompletedTask;
            }, ct).ConfigureAwait(false);
        }

        await PruneWorktreesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Stages everything in the worktree and commits it under <see cref="Identity"/>.
    /// Returns the new commit hash, or null when there was nothing to commit.
    /// </summary>
    /// <param name="worktreePath">The worktree.</param>
    /// <param name="message">The commit message.</param>
    /// <param name="ct">Stops the call.</param>
    /// <param name="dropRunOutput">Leaves out files that a build or a test run writes.</param>
    /// <param name="leaveOut">Paths from <see cref="UncommittedPathsAsync"/> that stay uncommitted.</param>
    public Task<string?> CommitAllAsync(string worktreePath, string message, CancellationToken ct = default, bool dropRunOutput = false, IReadOnlyList<string>? leaveOut = null) =>
        CommitAsync(worktreePath, message, [], allowEmpty: false, ct, dropRunOutput, leaveOut);

    /// <summary>Commits like <see cref="CommitAllAsync"/>, and also when nothing changed, so the message is recorded.</summary>
    public Task<string?> CommitAllOrEmptyAsync(string worktreePath, string message, CancellationToken ct = default, bool dropRunOutput = false) =>
        CommitAsync(worktreePath, message, ["--allow-empty"], allowEmpty: true, ct, dropRunOutput);

    /// <summary>
    /// Keeps what an agent had not committed when its run stopped: everything in the worktree becomes one commit on
    /// its branch. The repository's hooks are skipped, because unfinished work need not pass them and must not be
    /// lost over them. A merge in progress is aborted first, so no conflict markers are committed; when git refuses,
    /// the merge is forgotten and the worktree is committed as it is. Returns the new commit, or null when there was
    /// nothing to keep (also for a missing folder or a detached checkout) or when it could not be committed, which is
    /// said through <paramref name="warn"/>. It does not throw a <see cref="GitException"/>.
    /// </summary>
    public async Task<string?> SaveUnfinishedWorkAsync(string worktreePath, string message, CancellationToken ct = default, Action<string>? warn = null) =>
        (await TrySaveUnfinishedWorkAsync(worktreePath, message, ct, warn).ConfigureAwait(false)).Commit;

    /// <summary>
    /// Like <see cref="SaveUnfinishedWorkAsync"/>, and tells a failed save (<c>Error</c> is set: the folder must stay)
    /// apart from a worktree with nothing to keep.
    /// </summary>
    public async Task<(string? Commit, string? Error)> TrySaveUnfinishedWorkAsync(string worktreePath, string message, CancellationToken ct = default, Action<string>? warn = null)
    {
        if (!Directory.Exists(worktreePath)
            || !(await RunGitAsync(worktreePath, ["symbolic-ref", "--quiet", "HEAD"], ct).ConfigureAwait(false)).Succeeded)
        {
            return (null, null);
        }

        try
        {
            if (await MergeInProgressAsync(worktreePath, ct).ConfigureAwait(false)
                && !await TryAbortMergeAsync(worktreePath, ct).ConfigureAwait(false))
            {
                await ForgetMergeAsync(worktreePath, ct).ConfigureAwait(false);
            }

            // A marker means Autopilot was killed during a review: what a reviewer left is not the task's work, and is never
            // saved silently. Losing work is worse, so it is still committed, named in the log and in the commit.
            var interrupted = await ReviewMarker.ReadAsync(this, worktreePath, ct).ConfigureAwait(false);
            if (interrupted is { Leftovers.Count: > 0 })
            {
                var (notice, suffix) = ReviewMarker.Describe(worktreePath, interrupted.Value.Leftovers);
                (warn ?? (text => System.Diagnostics.Trace.TraceWarning(text))).Invoke(notice);
                message += suffix;
            }

            var commit = await CommitAsync(worktreePath, message, ["--no-verify"], allowEmpty: false, ct).ConfigureAwait(false);
            if (interrupted is not null)
            {
                ReviewMarker.Delete(interrupted.Value.File);
            }

            return (commit, null);
        }
        catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException)
        {
            var warning = $"The unfinished work in {worktreePath} could not be committed: {ex.Message}";
            if (warn is null)
            {
                System.Diagnostics.Trace.TraceWarning(warning);
            }
            else
            {
                warn(warning);
            }

            return (null, ex.Message);
        }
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

    private async Task<string?> CommitAsync(string worktreePath, string message, IReadOnlyList<string> extra, bool allowEmpty, CancellationToken ct, bool dropRunOutput = false, IReadOnlyList<string>? leaveOut = null)
    {
        if (StripAgentTrailers)
        {
            message = AgentTrailers.Strip(message);
        }

        await RunCheckedAsync(worktreePath, ["add", "--all"], ct).ConfigureAwait(false);
        // One git process for both lists: a pathspec that matches nothing does not fail a reset.
        string[] dropped = dropRunOutput ? [.. InstallFolderPathspecs, .. RunOutputPathspecs] : InstallFolderPathspecs;
        await RunGitAsync(worktreePath, ["reset", "--quiet", "--", .. dropped], ct).ConfigureAwait(false);

        if (leaveOut is { Count: > 0 })
        {
            foreach (var part in leaveOut.Chunk(50))
            {
                await RunCheckedAsync(worktreePath, ["reset", "--quiet", "--", .. part.Select(p => ":(top,literal)" + p)], ct).ConfigureAwait(false);
            }

            if ((await RunGitAsync(worktreePath, ["diff", "--cached", "--quiet"], ct).ConfigureAwait(false)).Succeeded)
            {
                return null;
            }
        }

        var status = await RunCheckedAsync(worktreePath, ["status", "--porcelain"], ct).ConfigureAwait(false);
        if (!allowEmpty && string.IsNullOrWhiteSpace(status))
        {
            return null;
        }

        string[] commit =
        [
            "-c", "user.name=" + Identity.Name,
            "-c", "user.email=" + Identity.Email,
            "-c", "commit.gpgsign=false",
            // A first line may start with "#784" (the id-conventional style): a commit.cleanup=strip setting would drop it as a comment.
            "commit", "--quiet", "--no-edit", "--cleanup=whitespace", .. extra, "-m", message,
        ];
        var result = await RunCommitAsync(worktreePath, commit, ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new GitException($"git {string.Join(' ', commit)} failed (exit code {result.ExitCode}): {result.StandardError.Trim()}");
        }

        if (leaveOut is { Count: > 0 })
        {
            // A hook of the repository can stage files again.
            var committed = (await RunCheckedAsync(worktreePath, ["diff-tree", "-r", "-z", "--no-commit-id", "--name-only", "--no-renames", "HEAD"], ct).ConfigureAwait(false))
                .TrimEnd('\r', '\n').Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (committed.FirstOrDefault(c => leaveOut.Any(p => c == p || (p.EndsWith('/') && c.StartsWith(p, StringComparison.Ordinal)))) is { } returned)
            {
                await RunCheckedAsync(worktreePath, ["reset", "--quiet", "--soft", "HEAD~1"], ct).ConfigureAwait(false);
                throw new GitException($"a commit hook added {returned}, which was uncommitted before; the commit was undone");
            }
        }

        return await HeadCommitAsync(worktreePath, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <c>git commit</c>, the one harness call that starts the repository's hooks (ADR 0327). The hooks run files the agent
    /// has just changed, so they start from the allow-list of <see cref="ChildEnvironment"/> (plus <see cref="PassEnvironment"/>)
    /// and a fake profile folder; the owner's global git settings reach them through <c>GIT_CONFIG_GLOBAL</c>. With
    /// <see cref="HooksOff"/> no hook runs and the call keeps today's environment like every other call.
    /// </summary>
    public async Task<ProcessResult> RunCommitAsync(string worktreePath, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var env = BaseEnvironment(new Dictionary<string, string?>
        {
            ["GIT_AUTHOR_NAME"] = Identity.Name,
            ["GIT_AUTHOR_EMAIL"] = Identity.Email,
            ["GIT_COMMITTER_NAME"] = Identity.Name,
            ["GIT_COMMITTER_EMAIL"] = Identity.Email,
        });
        if (HooksOff)
        {
            GitHooks.Configure(env, hooksOff: true);
            return await ProcessRunner.RunAsync("git", arguments, worktreePath, GitTimeout, env, ct).ConfigureAwait(false);
        }

        using var global = await GlobalGitConfig.CreateAsync(worktreePath, ct, GlobalConfigEnvironment).ConfigureAwait(false);
        env["GIT_CONFIG_GLOBAL"] = global.Path;
        GitHooks.Configure(env, hooksOff: false, inheritCount: false);
        var startInfo = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = worktreePath };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return await ProcessRunner.RunAsync(startInfo, GitTimeout, env, ct, cleanEnvironment: true, passEnvironment: [.. PassEnvironment], isolateProfile: true).ConfigureAwait(false);
    }

    // The commit checked out in a worktree (git rev-parse HEAD).
    private async Task<string> HeadCommitAsync(string worktreePath, CancellationToken ct)
    {
        if (LibGitReader.TryRead(worktreePath, r => r.Head.Tip?.Sha, out var sha) && sha is not null)
        {
            return sha;
        }

        return (await RunCheckedAsync(worktreePath, ["rev-parse", "HEAD"], ct).ConfigureAwait(false)).Trim();
    }

    // The readers of the diff text know the file names by "a/" and "b/": the owner's diff.noprefix, diff.srcPrefix and diff.dstPrefix do not change them.
    internal static readonly string[] DiffPrefixes = ["--src-prefix=a/", "--dst-prefix=b/"];

    // Between two commits every change counts, a moved submodule too: diff.ignoreSubmodules and the "ignore" of .gitmodules do not leave it out.
    internal const string AllSubmodules = "--ignore-submodules=none";

    /// <summary>Unified diff between two revisions, with rename detection. The names carry the prefixes <c>a/</c> and <c>b/</c>, whatever the owner's git settings say.</summary>
    public Task<string> GetDiffAsync(string baseRevision, string headRevision, CancellationToken ct = default) =>
        RunCheckedAsync(RepositoryPath, ["-c", "core.quotepath=false", "diff", "--no-color", "--no-ext-diff", "--no-textconv", "--submodule=short", AllSubmodules, .. DiffPrefixes, "-M", baseRevision, headRevision], ct);

    /// <summary>The diff between two revisions, limited to <paramref name="paths"/> (exact paths, not patterns).</summary>
    public Task<string> GetDiffAsync(string baseRevision, string headRevision, IReadOnlyList<string> paths, CancellationToken ct = default) =>
        RunCheckedAsync(RepositoryPath,
            ["-c", "core.quotepath=false", "--literal-pathspecs", "diff", "--no-color", "--no-ext-diff", "--no-textconv", "--submodule=short", AllSubmodules, .. DiffPrefixes, baseRevision, headRevision, "--", .. paths], ct);

    /// <summary>Every changed file between two revisions with added and removed line counts.</summary>
    public async Task<IReadOnlyList<FileChange>> GetChangesAsync(string baseRevision, string headRevision, CancellationToken ct = default)
    {
        var numstat = await RunCheckedAsync(RepositoryPath, ["diff", "--no-color", "--no-ext-diff", AllSubmodules, "--numstat", "-M", "-z", baseRevision, headRevision], ct).ConfigureAwait(false);
        var nameStatus = await RunCheckedAsync(RepositoryPath, ["diff", "--no-color", "--no-ext-diff", AllSubmodules, "--name-status", "-M", "-z", baseRevision, headRevision], ct).ConfigureAwait(false);
        var raw = await RunCheckedAsync(RepositoryPath, ["diff", "--no-color", "--no-ext-diff", AllSubmodules, "--raw", "-M", "-z", baseRevision, headRevision], ct).ConfigureAwait(false);
        return ParseChanges(numstat, nameStatus, raw);
    }

    /// <summary>
    /// Every file the worktree at <paramref name="worktreePath"/> differs in from the merge base of <paramref name="baseRevision"/>
    /// and its HEAD: committed changes, uncommitted changes and untracked files. Null when there is no merge base.
    /// </summary>
    public async Task<IReadOnlyList<FileChange>?> GetWorktreeChangesAsync(string worktreePath, string baseRevision, CancellationToken ct = default)
    {
        var mergeBase = await RunGitAsync(worktreePath, ["merge-base", baseRevision, "HEAD"], ct).ConfigureAwait(false);
        if (!mergeBase.Succeeded || mergeBase.StandardOutput.Trim() is not { Length: > 0 } since)
        {
            return null;
        }

        var numstat = await RunCheckedAsync(worktreePath, ["diff", "--no-color", "--no-ext-diff", "--numstat", "-M", "-z", since], ct).ConfigureAwait(false);
        var nameStatus = await RunCheckedAsync(worktreePath, ["diff", "--no-color", "--no-ext-diff", "--name-status", "-M", "-z", since], ct).ConfigureAwait(false);
        var changes = ParseChanges(numstat, nameStatus).ToList();
        var untracked = await RunCheckedAsync(worktreePath, ["-c", "core.quotepath=false", "ls-files", "--others", "--exclude-standard", "-z"], ct).ConfigureAwait(false);
        foreach (var path in untracked.Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!changes.Any(c => c.Path == path))
            {
                changes.Add(new FileChange(path, FileChangeKind.Added, 0, 0));
            }
        }

        return changes;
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
        var env = BaseEnvironment(environment);
        GitHooks.Configure(env, hooksOff: true);
        return ProcessRunner.RunAsync("git", arguments, workingDirectory, GitTimeout, env, ct);
    }

    private static Dictionary<string, string?> BaseEnvironment(IReadOnlyDictionary<string, string?>? environment)
    {
        var env = new Dictionary<string, string?>
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["LC_ALL"] = "C",
            // Every git command reads the objects a push sends, not local replacements of them (refs/replace).
            ["GIT_NO_REPLACE_OBJECTS"] = "1",
        };
        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                env[key] = value;
            }
        }

        return env;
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
        ? $"the local {Branch.Name} is {Behind} commits behind {Remote}/{Branch.Name} and has no commit of its own, so {Remote}/{Branch.Name} ({CommitId.Short(Branch.Commit, 12)}) is used"
        : StaleLocal
            ? $"the local {Branch.Name} ({CommitId.Short(Branch.Commit, 12)}) is {Behind} commits behind {Remote}/{Branch.Name} and has {Ahead} commit(s) of its own, so the local branch is used"
            : null;

}

/// <summary>A git command failed. The message includes git's own error text.</summary>
public class GitException(string message) : Exception(message);

/// <summary>Keeping an earlier attempt's branch under another name failed: an infrastructure problem, not the task's.</summary>
public sealed class BranchKeepException(string branch, string kept, string gitError)
    : Exception($"Could not keep the branch {branch} as {kept}: {gitError}");
