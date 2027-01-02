using System.Text.RegularExpressions;

namespace Autopilot.Core.Git;

/// <summary>
/// The paths that were there before a review, with lookups by set. A path is covered when it is one of them, lies below
/// a folder that git names as one path (ends with '/'), or is such a folder with a known path inside.
/// </summary>
internal sealed class KnownPaths(StringComparison comparison)
{
    private readonly HashSet<string> _paths = new(StringComparer.FromComparison(comparison));
    private readonly HashSet<string> _folders = new(StringComparer.FromComparison(comparison));
    private readonly HashSet<string> _parents = new(StringComparer.FromComparison(comparison));

    public IEnumerable<string> Paths => _paths;

    public void Add(string path)
    {
        if (!_paths.Add(path))
        {
            return;
        }

        if (path.EndsWith('/'))
        {
            _folders.Add(path);
        }

        for (var i = path.IndexOf('/', StringComparison.Ordinal); i >= 0; i = path.IndexOf('/', i + 1))
        {
            _parents.Add(path[..(i + 1)]);
        }
    }

    public bool Contains(string path) => _paths.Contains(path);

    public bool Covers(string path)
    {
        if (_paths.Contains(path) || (path.EndsWith('/') && _parents.Contains(path)))
        {
            return true;
        }

        for (var i = path.IndexOf('/', StringComparison.Ordinal); i >= 0; i = path.IndexOf('/', i + 1))
        {
            if (_folders.Contains(path[..(i + 1)]))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// A file in git's own folder of the worktree that exists while a review runs and holds the paths that were uncommitted
/// before it. An Autopilot process that is killed during the review cannot clean up, so the marker stays; the next
/// "save unfinished work" commit reads it and names what the reviewer left. It is outside the tracked tree and outside
/// <c>.autopilot/</c>, so it never reaches a commit.
/// </summary>
internal static partial class ReviewMarker
{
    private const string FileName = "autopilot-review-marker";

    /// <summary>The full path of the marker of the worktree, or null when git does not say.</summary>
    public static async Task<string?> LocateAsync(string worktree, CancellationToken ct)
    {
        var result = await GitClient.RunAsync(worktree, ["rev-parse", "--git-path", FileName], ct).ConfigureAwait(false);
        return result.Succeeded && result.StandardOutput.Trim() is { Length: > 0 } relative ? Path.GetFullPath(relative, Path.GetFullPath(worktree)) : null;
    }

    /// <summary>Writes the marker. A marker that cannot be written only means that a kill is not noticed.</summary>
    public static void Write(string? file, KnownPaths known)
    {
        if (file is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, string.Join('\0', known.Paths));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without the marker a kill during the review is not noticed; the review itself is not stopped.
        }
    }

    /// <summary>The log line and the commit message with the paths an interrupted review may have left.</summary>
    public static (string Notice, string Message) Describe(string worktree, IReadOnlyList<string> leftovers, string message)
    {
        var names = WorktreeCleanup.Names(leftovers);
        var paragraph = $"\n\nLeft by a review that was interrupted (may not be the task's work): {names}";
        // git reads trailers such as "Refs: #7" only in the last paragraph, so the names go before it.
        var last = message.LastIndexOf("\n\n", StringComparison.Ordinal);
        var at = last > 0 && message[last..].Trim().Split('\n').All(l => TrailerLine().IsMatch(l)) ? last : message.Length;
        return ($"A review was interrupted in {worktree}; these uncommitted paths are not from before it and may have been left by the reviewer: {names}",
            message.Insert(at, paragraph));
    }

    [GeneratedRegex(@"^[A-Za-z0-9-]+: ", RegexOptions.CultureInvariant)]
    private static partial Regex TrailerLine();

    public static void Delete(string? file)
    {
        try
        {
            if (file is not null)
            {
                File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next save names the same files again; nothing is lost.
        }
    }

    /// <summary>
    /// The uncommitted paths that are not among those of the marker, or null when no review was interrupted. The marker is
    /// deleted by the caller when the files are committed.
    /// </summary>
    public static async Task<(string File, IReadOnlyList<string> Leftovers)?> ReadAsync(string worktree, CancellationToken ct)
    {
        var file = await LocateAsync(worktree, ct).ConfigureAwait(false);
        if (file is null || !File.Exists(file))
        {
            return null;
        }

        var known = new KnownPaths(OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        try
        {
            foreach (var path in (await File.ReadAllTextAsync(file, ct).ConfigureAwait(false)).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                known.Add(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not readable: the review is known to have been interrupted, but not what was there before, so every path is named.
        }

        var leftovers = (await WorktreeSnapshot.StatusAsync(worktree, "--ignored=no", ct).ConfigureAwait(false)).Select(e => e.Path).Distinct(StringComparer.Ordinal).Where(p => !known.Covers(p)).ToList();
        return (file, leftovers);
    }
}
