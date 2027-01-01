using LibGit2Sharp;

namespace Autopilot.Core.Git;

public sealed partial class GitClient
{
    /// <summary>
    /// One file of a commit as bytes, read from the object database and never from a working folder. Null when the
    /// path is not a file of the commit (a folder, a missing path, a path through a symbolic link, or a repository
    /// libgit2 cannot read). A symbolic link (mode 120000) is reported with <see cref="RepoBlob.IsSymbolicLink"/> and
    /// no content; a file over <paramref name="maxBytes"/> has its size but no content.
    /// </summary>
    public Task<RepoBlob?> TryReadBlobAtAsync(string commit, string path, long maxBytes, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var normalized = path.Replace('\\', '/');
        if (!LibGitReader.TryRead(RepositoryPath, r => ReadBlob(r, commit, normalized, maxBytes), out var blob))
        {
            return Task.FromResult<RepoBlob?>(null);
        }

        return Task.FromResult(blob);
    }

    private static RepoBlob? ReadBlob(Repository repository, string commit, string path, long maxBytes)
    {
        var tree = LibGitReader.Peel<Tree>(repository, commit);
        if (tree is null || tree[path] is not { } entry || entry.TargetType != TreeEntryTargetType.Blob)
        {
            return null;
        }

        if (entry.Mode == Mode.SymbolicLink)
        {
            return new RepoBlob(true, 0, null);
        }

        var blob = (Blob)entry.Target;
        if (blob.Size > maxBytes)
        {
            return new RepoBlob(false, blob.Size, null);
        }

        using var stream = blob.GetContentStream();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return new RepoBlob(false, blob.Size, memory.ToArray());
    }
}
