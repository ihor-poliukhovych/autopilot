namespace Autopilot.Core.Git;

/// <summary>
/// The uncommitted state of a worktree at one moment. <see cref="RestoreAsync"/> puts the worktree back to it: files
/// created since are removed, tracked files changed since are restored, and what was already uncommitted stays as it was.
/// Used after a reviewer run, because a reviewer only reads, so a folder it builds into never reaches a commit.
/// </summary>
public sealed class WorktreeSnapshot
{
    private readonly string _worktree;
    private readonly Dictionary<string, byte[]?> _before;

    private WorktreeSnapshot(string worktree, Dictionary<string, byte[]?> before)
    {
        _worktree = worktree;
        _before = before;
    }

    /// <summary>Records the uncommitted paths of the worktree and the content of each.</summary>
    public static async Task<WorktreeSnapshot> TakeAsync(string worktree, CancellationToken ct = default)
    {
        var before = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        foreach (var (_, path) in await StatusAsync(worktree, ct).ConfigureAwait(false))
        {
            before[path] = Read(worktree, path);
        }

        return new WorktreeSnapshot(worktree, before);
    }

    /// <summary>Undoes what happened since the snapshot. Returns the paths removed or restored.</summary>
    public async Task<IReadOnlyList<string>> RestoreAsync(CancellationToken ct = default)
    {
        var changed = new List<string>();
        var now = await StatusAsync(_worktree, ct).ConfigureAwait(false);
        foreach (var (code, path) in now)
        {
            if (_before.ContainsKey(path))
            {
                continue;
            }

            if (code == "??")
            {
                Delete(path);
            }
            else
            {
                var restored = await GitClient.RunAsync(_worktree, ["checkout", "HEAD", "--", path], ct).ConfigureAwait(false);
                if (!restored.Succeeded)
                {
                    // Not in HEAD: a file the reviewer added to the index.
                    await GitClient.RunAsync(_worktree, ["rm", "--force", "--cached", "--quiet", "--", path], ct).ConfigureAwait(false);
                    Delete(path);
                }
            }

            changed.Add(path);
        }

        foreach (var (path, content) in _before)
        {
            var current = Read(_worktree, path);
            if (content is null ? current is null : current is not null && content.AsSpan().SequenceEqual(current))
            {
                continue;
            }

            if (content is null)
            {
                Delete(path);
            }
            else
            {
                var full = Full(path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllBytes(full, content);
            }

            changed.Add(path);
        }

        return changed;
    }

    private string Full(string path) => Path.Combine(_worktree, path.Replace('/', Path.DirectorySeparatorChar));

    private void Delete(string path)
    {
        var full = Full(path);
        if (File.Exists(full))
        {
            File.Delete(full);
        }
        else if (Directory.Exists(full))
        {
            Directory.Delete(full, recursive: true);
        }

        // Leave no empty folder behind, up to the worktree.
        var root = Path.GetFullPath(_worktree);
        var parent = Path.GetDirectoryName(Path.GetFullPath(full));
        while (parent is not null && parent.Length > root.Length && Directory.Exists(parent) && !Directory.EnumerateFileSystemEntries(parent).Any())
        {
            Directory.Delete(parent);
            parent = Path.GetDirectoryName(parent);
        }
    }

    private static byte[]? Read(string worktree, string path)
    {
        var full = Path.Combine(worktree, path.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(full) ? File.ReadAllBytes(full) : null;
    }

    private static async Task<List<(string Code, string Path)>> StatusAsync(string worktree, CancellationToken ct)
    {
        var result = await GitClient.RunAsync(worktree, ["status", "--porcelain", "-z", "--no-branch", "--no-renames", "--untracked-files=all"], ct).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new GitException($"git status failed (exit code {result.ExitCode}): {result.StandardError.Trim()}");
        }

        return [.. result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(e => e.Length > 3)
            .Select(e => (e[..2], e[3..]))];
    }
}
