namespace Autopilot.Core.Config;

/// <summary>
/// Values of the <c>kb.storage</c> project setting and the folder of the workspace store (ADR 0118).
/// <see cref="Repository"/>: knowledge entries are files in the repository, saved on the kb/updates branch (ADR 0030).
/// <see cref="Workspace"/>: they are files in the project's workspace folder, saved at once, never committed or pushed.
/// </summary>
public static class KbStorage
{
    public const string Repository = "repository";
    public const string Workspace = "workspace";

    /// <summary>The folder inside the project's workspace folder that acts as the root of the workspace store.</summary>
    public const string FolderName = "kb";

    public static IReadOnlyList<string> All { get; } = [Repository, Workspace];

    /// <summary>True when the config keeps knowledge entries in the workspace.</summary>
    public static bool IsWorkspace(AutopilotConfig? config) =>
        string.Equals(config?.Kb?.Storage, Workspace, StringComparison.Ordinal);

    /// <summary>
    /// The root of the workspace store of a project: <c>&lt;project data folder&gt;/kb</c>. It mirrors a repository,
    /// so an entry is at <c>&lt;root&gt;/docs/knowledge/...</c> and has the same project-relative path as in the repository.
    /// </summary>
    public static string WorkspaceRoot(string dataFolder) => Path.Combine(Path.GetFullPath(dataFolder), FolderName);

    /// <summary>
    /// The workspace store root when the config chooses it and a data folder is known, or when the store already holds knowledge
    /// entries (ADR 0119: the auto-accepted code style rule is kept there whatever <c>kb.storage</c> says), else null.
    /// </summary>
    public static string? RootFor(AutopilotConfig? config, string? dataFolder)
    {
        if (string.IsNullOrWhiteSpace(dataFolder))
        {
            return null;
        }

        var root = WorkspaceRoot(dataFolder);
        return IsWorkspace(config) || HasEntries(root) ? root : null;
    }

    /// <summary>True when the store folder has a knowledge entry (a markdown file under docs/knowledge).</summary>
    public static bool HasEntries(string root)
    {
        var folder = Path.Combine(root, "docs", "knowledge");
        try
        {
            return Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.md", SearchOption.AllDirectories).Any();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
