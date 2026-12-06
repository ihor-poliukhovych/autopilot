using System.Collections.Concurrent;
using LibGit2Sharp;

namespace Autopilot.Core.Git;

/// <summary>
/// Reads refs, commits, trees and config in-process with libgit2 instead of starting git.exe (D-101). Each read opens
/// the repository and closes it again: refs written by git.exe a moment ago are seen, and no file stays open in a
/// worktree that is about to be deleted. Writes stay on git.exe, and git.exe stays the source of truth: a repository
/// libgit2 cannot open (an extension it does not know, such as reftable) and any libgit2 error during a read go to
/// git.exe instead.
/// </summary>
internal static class LibGitReader
{
    // Git folders libgit2 refused to open; their reads go to git.exe for the life of the process.
    private static readonly ConcurrentDictionary<string, bool> Refused = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Runs <paramref name="read"/> on the repository that contains <paramref name="path"/>. Returns false when the
    /// caller must ask git.exe: libgit2 found no repository, could not open it, or failed during the read.
    /// </summary>
    public static bool TryRead<T>(string path, Func<Repository, T> read, out T result)
    {
        result = default!;
        string? gitFolder;
        try
        {
            gitFolder = Directory.Exists(path) ? Repository.Discover(path) : null;
        }
        catch (LibGit2SharpException)
        {
            return false;
        }

        if (gitFolder is null || Refused.ContainsKey(gitFolder))
        {
            return false;
        }

        Repository repository;
        try
        {
            repository = new Repository(gitFolder);
        }
        catch (LibGit2SharpException)
        {
            Refused[gitFolder] = true;
            return false;
        }

        using (repository)
        {
            try
            {
                result = read(repository);
                return true;
            }
            catch (LibGit2SharpException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// The commit or tree a revision names (<see cref="Commit"/> or <see cref="Tree"/>), or null when there is none,
    /// like <c>git rev-parse --verify --quiet rev^{type}</c>. A revision that names something else throws, and the
    /// read goes to git.exe.
    /// </summary>
    public static T? Peel<T>(Repository repository, string revision)
        where T : GitObject
    {
        if (string.IsNullOrWhiteSpace(revision) || revision.StartsWith('-'))
        {
            return null;
        }

        try
        {
            var type = typeof(T) == typeof(Commit) ? "commit" : typeof(T) == typeof(Tree) ? "tree" : throw new ArgumentException($"cannot peel to {typeof(T).Name}");
            return repository.Lookup($"{revision}^{{{type}}}") as T;
        }
        catch (Exception ex) when (ex is NotFoundException or AmbiguousSpecificationException or InvalidSpecificationException)
        {
            return null;
        }
    }
}
