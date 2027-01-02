using System.Globalization;

namespace Autopilot.Core.Git;

/// <summary>
/// The uncommitted state of a worktree at one moment. <see cref="RestoreAsync"/> undoes what was left uncommitted since:
/// new files are deleted, changed tracked files go back to the commit, and what was uncommitted before gets its content
/// back. Used around a reviewer run, because a reviewer only reads. Losing work is worse than leaving a file behind, so a
/// path that cannot be undone safely stays and is named in the result.
/// <para>
/// Not covered: a commit made since (when HEAD moved nothing is undone), a killed Autopilot process (nothing runs then; a
/// marker in git's folder of the worktree tells the next "save unfinished work" commit to name what the reviewer left),
/// and ignored files and install folders (they are not committed; an ignored file that is gone keeps every new file).
/// What was staged before gets its content back, but the staged state may be lost.
/// </para>
/// </summary>
public sealed class WorktreeSnapshot : IDisposable
{
    /// <summary>How many bytes of uncommitted files one snapshot copies; a file over what is left is only watched for a change.</summary>
    internal const long DefaultCopyLimit = 64 * 1024 * 1024;

    // A pass can reveal files that a .gitignore hid. The limit only ends a loop with a process that keeps writing files.
    private const int MaxPasses = 100;

    private static readonly StringComparison NameComparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private readonly GitClient _git;
    private readonly string _worktree;
    private readonly string _head;
    private readonly string _copies;
    private readonly WorktreeFiles _files;
    private readonly Dictionary<string, Before> _before = new(StringComparer.Ordinal);

    // Every path that was there and not committed, ignored ones included: never deleted as a new file.
    private readonly KnownPaths _known = new(NameComparison);

    // The ignored files that were there: one that is gone after the review may have been moved to a new file.
    private readonly List<string> _ignoredFiles = [];
    private string? _marker;
    private bool _keepCopies;
    private bool _lockGivenUp;
    private string? _why;

    private WorktreeSnapshot(GitClient git, string worktree, string head, string copies)
    {
        _git = git;
        _worktree = worktree;
        _head = head;
        _copies = copies;
        _files = new WorktreeFiles(worktree);
    }

    /// <summary>How a path looked, and the copy of its content when it was a file that could be copied.</summary>
    private sealed record Before(string Look, string? LinkTarget, string? Copy)
    {
        public bool CanPutBack => Look == WorktreeFiles.Absent || LinkTarget is not null || Copy is not null;
    }

    /// <summary>Records the uncommitted paths of the worktree. File contents are copied into git's own folder of the worktree, not held in memory.</summary>
    public static async Task<WorktreeSnapshot> TakeAsync(GitClient git, string worktree, CancellationToken ct = default, long copyLimit = DefaultCopyLimit)
    {
        var copies = await GitAsync(worktree, ["rev-parse", "--git-path", "autopilot-snapshot-" + Guid.NewGuid().ToString("N")], ct).ConfigureAwait(false);
        var snapshot = new WorktreeSnapshot(git, worktree, await HeadAsync(worktree, ct).ConfigureAwait(false), Path.GetFullPath(copies.Trim(), Path.GetFullPath(worktree)));
        try
        {
            foreach (var (code, path) in await StatusAsync(worktree, "--ignored=matching", ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                snapshot._known.Add(path);
                if (code == "!!" && !path.EndsWith('/') && !IsBuildOutput(path))
                {
                    snapshot._ignoredFiles.Add(path);
                }

                if (code != "!!" && !snapshot._before.ContainsKey(path))
                {
                    snapshot._before[path] = snapshot.Record(path, ref copyLimit);
                }
            }

            // A kill during the review leaves this behind: the next save of unfinished work reads it.
            snapshot._marker = await ReviewMarker.LocateAsync(worktree, ct).ConfigureAwait(false);
            ReviewMarker.Write(snapshot._marker, snapshot._known);
            return snapshot;
        }
        catch
        {
            snapshot.Dispose();
            throw;
        }
    }

    /// <summary>Undoes what was left uncommitted since the snapshot and says what it did and what stayed.</summary>
    public async Task<WorktreeCleanup> RestoreAsync(CancellationToken ct = default)
    {
        var tried = new HashSet<string>(StringComparer.Ordinal);
        List<(string Code, string Path)> now = [];
        try
        {
            var head = await HeadAsync(_worktree, ct).ConfigureAwait(false);
            if (head != _head)
            {
                // Work of the task may now look like new files, so nothing can be told apart safely.
                throw new GitException($"HEAD moved from {CommitId.Short(_head, 12)} to {CommitId.Short(head, 12)}, so nothing was undone");
            }

            // A file that could not be copied and is gone may have been moved: the only copy of it may be any file that is there now.
            var inDoubt = _before.Any(b => !b.Value.CanPutBack && Changed(b.Key, b.Value));
            _why = inDoubt ? "a file that was uncommitted before and could not be copied has changed, so no file was deleted or replaced" : null;
            // An ignored file that is gone (not build output) may be a new file now: no new file is deleted then.
            var gone = _ignoredFiles.Where(p => _files.Look(p) == WorktreeFiles.Absent).ToList();
            for (var pass = 0; ; pass++)
            {
                now = [.. (await StatusAsync(_worktree, "--ignored=no", ct).ConfigureAwait(false)).Where(e => !_before.ContainsKey(e.Path))];
                var fresh = now.Select(e => e.Path).Where(tried.Add).ToList();
                // Deletions first: a file may have to go before the folder of the same name comes back.
                var lost = _before.Where(b => b.Value.CanPutBack && Changed(b.Key, b.Value) && tried.Add(b.Key)).OrderBy(b => b.Value.Look != WorktreeFiles.Absent).ToList();
                if (pass == MaxPasses || fresh.Count + lost.Count == 0)
                {
                    break;
                }

                // New files go before anything comes back: one named like a folder is in the way of what was in that folder.
                await UndoAsync(fresh, now.Where(e => e.Code != "??").Select(e => e.Path).ToHashSet(StringComparer.Ordinal), inDoubt, gone.Count > 0, ct).ConfigureAwait(false);
                foreach (var (path, before) in lost.Where(b => !inDoubt || _files.Look(b.Key) == WorktreeFiles.Absent))
                {
                    await TryAsync(() => PutBack(path, before), ct).ConfigureAwait(false);
                }
            }

            var candidates = now.Where(e => e.Code == "??").Select(e => e.Path).ToList();
            if (gone.Count > 0 && candidates.Count > 0)
            {
                var said = $"an ignored file that was there before is gone ({NamesOf(gone)}), so no new file was deleted; it may be one of: {NamesOf(candidates)}";
                _why = _why is null ? said : _why + "; " + said;
            }
        }
        catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException)
        {
            _why = ex.Message;
        }

        var changed = _before.Where(b => Changed(b.Key, b.Value)).ToList();
        _keepCopies = changed.Any(b => b.Value.Copy is not null);
        var stayed = now.Select(e => e.Path).Concat(changed.Select(b => b.Key)).ToHashSet(StringComparer.Ordinal);
        return new WorktreeCleanup([.. tried.Where(p => !stayed.Contains(p) && (_before.ContainsKey(p) || !WasThere(p)))], [.. stayed], _why, _keepCopies ? _copies : null);
    }

    /// <summary>Deletes the copies, unless one of them is the only one with the earlier content.</summary>
    public void Dispose()
    {
        ReviewMarker.Delete(_marker);
        try
        {
            if (!_keepCopies)
            {
                WorktreeFiles.DeleteDirectory(_copies);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The folder is inside git's folder of the worktree: it is never committed and goes away with the worktree.
        }
    }

    private Before Record(string path, ref long room)
    {
        var look = _files.Look(path);
        var file = new FileInfo(_files.Full(path));
        if (look is WorktreeFiles.Absent or WorktreeFiles.Folder || file.LinkTarget is not null)
        {
            return new Before(look, file.LinkTarget, null);
        }

        try
        {
            if (file.Length <= room)
            {
                Directory.CreateDirectory(_copies);
                var copy = Path.Combine(_copies, _before.Count.ToString(CultureInfo.InvariantCulture));
                File.Copy(file.FullName, copy);
                room -= file.Length;
                return new Before(look, null, copy);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not readable: it is watched for a change instead, like a file that is too large.
        }

        return new Before(look, null, null);
    }

    private bool Changed(string path, Before before) =>
        before.Copy is null ? _files.Look(path) != before.Look : !_files.IsSameFile(path, before.Copy);

    private async Task UndoAsync(List<string> paths, HashSet<string> staged, bool inDoubt, bool ignoredGone, CancellationToken ct)
    {
        var inHead = new Dictionary<string, string>(StringComparer.Ordinal);
        var added = new List<string>();
        foreach (var part in paths.Chunk(50))
        {
            // When git does not answer, the paths of this part are left alone.
            if (await TryAsync(() => AddHeadEntriesAsync(part, inHead, ct), ct).ConfigureAwait(false))
            {
                added.AddRange(part.Where(p => !inHead.ContainsKey(p) && !(p.EndsWith('/') && inHead.Keys.Any(k => k.StartsWith(p, StringComparison.Ordinal)))));
            }
        }

        foreach (var part in added.Where(staged.Contains).Chunk(50))
        {
            await TryAsync(() => ChangeAsync(["rm", "--cached", "--force", "--quiet", "--ignore-unmatch", "--", .. part], ct), ct).ConfigureAwait(false);
        }

        // One retry for all of them, because its pauses are long: every try deletes what it can.
        var left = inDoubt || ignoredGone ? [] : added.Where(p => !WasThere(p)).ToList();
        await TryAsync(() =>
        {
            Exception? failure = null;
            left.RemoveAll(path => Deleted(path, ref failure));
            return failure is null ? Task.CompletedTask : Task.FromException(failure);
        }, ct).ConfigureAwait(false);

        // git deletes whatever is in the way of a checkout, so a path is left alone when a file that stays is in its way.
        bool IsFree(string path)
        {
            try
            {
                return !_files.InTheWay(path) && (inDoubt ? _files.Look(path) == WorktreeFiles.Absent : inHead[path] == "commit" || !_files.HoldsFiles(path));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A folder that cannot be read is not known to be free: this path stays, the others are still restored.
                _why ??= ex.Message;
                return false;
            }
        }


        foreach (var part in paths.Where(p => inHead.ContainsKey(p) && IsFree(p)).Chunk(50))
        {
            await TryAsync(() => ChangeAsync(["checkout", "--quiet", _head, "--", .. part], ct), ct).ConfigureAwait(false);
        }
    }

    // Asks which of the paths the commit has (and what it has below a path that ends with '/'), with git's type of each.
    private async Task AddHeadEntriesAsync(string[] paths, Dictionary<string, string> found, CancellationToken ct)
    {
        var folders = paths.Where(p => p.EndsWith('/')).ToList();
        foreach (var entry in Split(await GitAsync(_worktree, ["--literal-pathspecs", "ls-tree", "-z", _head, "--", .. paths], ct).ConfigureAwait(false)))
        {
            // "100644 blob <id>\t<path>". A folder of the commit does not make a new file of that name a tracked one.
            var tab = entry.IndexOf('\t', StringComparison.Ordinal);
            var (type, path) = (entry[..tab].Split(' ')[1], entry[(tab + 1)..]);
            if (type != "tree" || folders.Any(p => path.StartsWith(p, StringComparison.Ordinal)))
            {
                found[path] = type;
            }
        }
    }

    // True for a path that was there: itself, below a folder git names as one path, or a folder with such a path inside.
    private bool WasThere(string path) => _known.Covers(path);

    private static string NamesOf(IReadOnlyList<string> paths) =>
        string.Join(", ", paths.Take(5)) + (paths.Count > 5 ? $" and {paths.Count - 5} more" : string.Empty);

    // Build output is removed by a clean and made again by a build: its absence says nothing about a moved file.
    private static bool IsBuildOutput(string path) =>
        path.Split('/').SkipLast(1).Any(s => s.Equals("bin", NameComparison) || s.Equals("obj", NameComparison) || s.Equals("TestResults", NameComparison));

    private bool Deleted(string path, ref Exception? failure)
    {
        try
        {
            // Only a path that git names with a '/' is a folder; another one changed since git looked, and stays.
            if (!_files.InTheWay(path) && (path.EndsWith('/') || _files.Look(path) != WorktreeFiles.Folder))
            {
                _files.Delete(path);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            failure = ex;
            return false;
        }
    }

    private Task PutBack(string path, Before before)
    {
        if (_files.InTheWay(path) || _files.HoldsFiles(path))
        {
            throw new GitException($"something else is now in the place of {path}");
        }

        _files.Delete(path);
        if (before.Look != WorktreeFiles.Absent)
        {
            _files.Create(path, before.Copy, before.LinkTarget);
        }

        return Task.CompletedTask;
    }

    // False when it failed, also after the retries for a locked file. Once those are used up, later operations are tried once.
    private async Task<bool> TryAsync(Func<Task> operation, CancellationToken ct)
    {
        try
        {
            // Only a file that another process holds is retried; a refusal for lack of rights does not shut the build servers down.
            await (_lockGivenUp ? operation() : _git.FolderRetry.RunAsync(_worktree, _git.RepositoryPath, operation, ct, LockedFolderRetry.IsHeldFile)).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException)
        {
            _lockGivenUp |= ex is LockedFolderException;
            _why ??= ex is LockedFolderException { InnerException: { } inner } ? inner.Message : ex.Message;
            return false;
        }
    }

    private Task ChangeAsync(string[] arguments, CancellationToken ct) => GitAsync(_worktree, ["--literal-pathspecs", .. arguments], ct);

    private static async Task<string> HeadAsync(string worktree, CancellationToken ct) =>
        (await GitAsync(worktree, ["rev-parse", "--verify", "HEAD"], ct).ConfigureAwait(false)).Trim();

    private static async Task<List<(string Code, string Path)>> StatusAsync(string worktree, string ignored, CancellationToken ct) =>
        [.. Split(await GitAsync(worktree,
            ["status", "--porcelain", "-z", "--no-branch", "--no-renames", "--untracked-files=all", ignored, "--", ".",
                .. GitClient.InstallFolderPathspecs.Select(p => p.Replace(":(glob)", ":(exclude,glob)", StringComparison.Ordinal))], ct).ConfigureAwait(false))
            .Select(e => (e[..2], e[3..]))];

    // The process runner ends the output with a line break of its own.
    private static IEnumerable<string> Split(string output) => output.Split('\0').Where(e => e.Length > 3);

    private static async Task<string> GitAsync(string worktree, string[] arguments, CancellationToken ct)
    {
        var result = await GitClient.RunAsync(worktree, arguments, ct).ConfigureAwait(false);
        if (result.Succeeded)
        {
            return result.StandardOutput;
        }

        var message = $"git {arguments.First(a => !a.StartsWith('-'))} failed (exit code {result.ExitCode}): {result.StandardError.Trim()}";
        // "Permission denied" alone is a refusal for lack of rights, not a lock.
        throw LockedFolderRetry.LooksLocked(result.StandardError) && !result.StandardError.Contains("Permission denied", StringComparison.OrdinalIgnoreCase)
            ? new IOException(message) : new GitException(message);
    }
}
