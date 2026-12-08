namespace Autopilot.Core.Git;

/// <summary>
/// The branches of the remote <c>origin</c> that a repository already knows (its remote-tracking refs), without network
/// access. A small seam so tests can give a fixed list.
/// </summary>
public interface IRemoteBranchReader
{
    /// <summary>The branch names without the remote, for example <c>release/2026.1</c>. Empty when there is none or the repository cannot be read.</summary>
    IReadOnlyList<string> ReadOriginBranches(string repositoryFolder);
}

/// <summary>Reads <c>refs/remotes/origin/*</c> in-process with libgit2. Never fetches.</summary>
public sealed class LibGitRemoteBranchReader : IRemoteBranchReader
{
    private const string Prefix = "refs/remotes/origin/";

    public IReadOnlyList<string> ReadOriginBranches(string repositoryFolder) =>
        LibGitReader.TryRead(repositoryFolder, repo => (IReadOnlyList<string>)[.. repo.Refs
            .Select(r => r.CanonicalName)
            .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal))
            .Select(n => n[Prefix.Length..])
            .Where(n => n.Length > 0 && n != "HEAD")
            .Order(StringComparer.Ordinal)], out var branches)
            ? branches
            : [];
}
