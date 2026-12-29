namespace Autopilot.Core.Git;

/// <summary>
/// Repository hooks run files of the repository, which an agent has just changed. Every harness git call except
/// <c>git commit</c> therefore runs with hooks off (<c>-c core.hooksPath=&lt;empty folder&gt;</c>) and with its usual
/// environment, so LFS, the SSH agent, credentials and proxies keep working. Only the commit runs hooks (a commit-msg
/// hook checks the subject), and it does so from a clean environment (see <see cref="GitClient"/>).
/// </summary>
public static class GitHooks
{
    private static readonly object Gate = new();
    private static string? _folder;

    /// <summary>
    /// The arguments that switch repository hooks off for one git call. The folder is made by <see cref="Directory.CreateTempSubdirectory(string?)"/>
    /// (a random name, readable and writable by its owner only on Unix, in the user's own temp folder on Windows), so no
    /// other process or user can put a hook into it by a name known in advance. It is checked before each use; a folder that
    /// is no longer empty is left alone and a new one is made.
    /// </summary>
    public static string[] OffArguments() => ["-c", "core.hooksPath=" + EmptyFolder()];

    /// <summary>
    /// The one rule for <c>sandbox.runAs</c>: with it set, no repository hook runs as the owner, not even the commit's.
    /// </summary>
    public static bool OffFor(Autopilot.Core.Config.AutopilotConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return !string.IsNullOrWhiteSpace(config.Sandbox?.RunAs);
    }

    /// <summary>An empty folder only the owner can write to; a new one when the last one holds anything or is gone.</summary>
    public static string EmptyFolder()
    {
        lock (Gate)
        {
            if (_folder is not null && Directory.Exists(_folder) && !Directory.EnumerateFileSystemEntries(_folder).Any())
            {
                return _folder;
            }

            _folder = Directory.CreateTempSubdirectory("autopilot-no-hooks-").FullName;
            return _folder;
        }
    }
}
