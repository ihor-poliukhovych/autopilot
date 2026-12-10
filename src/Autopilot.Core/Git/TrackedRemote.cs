namespace Autopilot.Core.Git;

/// <summary>The remote a branch tracks: <c>branch.&lt;name&gt;.remote</c> in the repository's git config (ADR 0145).</summary>
public static class TrackedRemote
{
    /// <summary>
    /// The name of the remote that <paramref name="branch"/> tracks, or null when the branch tracks none, tracks the
    /// local repository (".") or the folder is not a repository. Reads the config in-process; never starts git.
    /// </summary>
    public static string? Read(string repositoryFolder, string branch)
    {
        if (string.IsNullOrWhiteSpace(branch)
            || !LibGitReader.TryRead(repositoryFolder, repo => repo.Config.Get<string>($"branch.{branch}.remote")?.Value, out var remote))
        {
            return null;
        }

        remote = remote?.Trim();
        return string.IsNullOrEmpty(remote) || remote == "." || remote.StartsWith('-') ? null : remote;
    }
}
