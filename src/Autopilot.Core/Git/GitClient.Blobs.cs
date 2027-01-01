using LibGit2Sharp;

namespace Autopilot.Core.Git;

public sealed partial class GitClient
{
    /// <summary>
    /// Reads files of a commit as text lines, in-process when libgit2 can and with <c>git cat-file</c> otherwise. A file over
    /// <paramref name="maxBytes"/> is not read. Only the lines of a text file are kept, and only with <paramref name="keepLines"/>.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, BlobRead>> ReadBlobsAtAsync(string commit, IReadOnlyList<string> paths, long maxBytes, bool keepLines, CancellationToken ct = default)
    {
        if (LibGitReader.TryRead(RepositoryPath, r => ReadBlobs(r, commit, paths, maxBytes, keepLines), out var found) && found is not null)
        {
            return found;
        }

        var result = new Dictionary<string, BlobRead>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            try
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(await ReadFileAtAsync(commit, path, ct).ConfigureAwait(false));
                result[path] = bytes.Length > maxBytes ? BlobRead.TooBig : BlobRead.Classify(bytes, keepLines);
            }
            catch (GitException)
            {
                result[path] = BlobRead.Missing;
            }
        }

        return result;
    }

    private static Dictionary<string, BlobRead> ReadBlobs(Repository repository, string commit, IReadOnlyList<string> paths, long maxBytes, bool keepLines)
    {
        var tip = LibGitReader.Peel<Commit>(repository, commit);
        var result = new Dictionary<string, BlobRead>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            if (tip?[path.Replace('\\', '/')]?.Target is not Blob blob)
            {
                result[path] = BlobRead.Missing;
                continue;
            }

            if (blob.Size > maxBytes)
            {
                result[path] = BlobRead.TooBig;
                continue;
            }

            using var stream = new MemoryStream();
            using (var content = blob.GetContentStream())
            {
                content.CopyTo(stream);
            }

            result[path] = BlobRead.Classify(stream.ToArray(), keepLines);
        }

        return result;
    }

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
