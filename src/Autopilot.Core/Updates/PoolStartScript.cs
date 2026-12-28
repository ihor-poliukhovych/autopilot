using Autopilot.Core.Config;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Updates;

/// <summary>
/// What the setting <c>pool.startCommand</c> gives for a restart: a checked script path, or the reason it was refused, or nothing
/// when the project sets none (ADR 0293). <see cref="Path"/> is a real path inside the project's folder in the workspace.
/// </summary>
public sealed record PoolStartScriptResult(string? Setting, string? Path, string? Refusal)
{
    public bool IsSet => Setting is not null;

    public bool IsValid => Path is not null;
}

/// <summary>
/// Resolves <c>pool.startCommand</c>, the project-relative path of the script that starts the pool. It is never a command line and
/// never lives in the repository, which agents write to. An absolute path, a <c>..</c> and a file or link that leads outside the
/// project's workspace folder are refused. The check is made again right before every start.
/// </summary>
public static class PoolStartScript
{
    /// <summary>Reads <c>pool.startCommand</c> of the project and checks it. Not set: <see cref="PoolStartScriptResult.IsSet"/> is false.</summary>
    public static PoolStartScriptResult Resolve(Workspace.Workspace workspace, string projectKey)
    {
        string? setting;
        try
        {
            setting = Read(workspace, projectKey);
        }
        catch (ConfigException ex)
        {
            return new PoolStartScriptResult("pool.startCommand", null, $"the settings of project {projectKey} cannot be read ({ex.Message})");
        }

        return setting is null ? new PoolStartScriptResult(null, null, null) : Check(workspace.ProjectFolder(projectKey), setting);
    }

    /// <summary>Checks one setting value against the project's folder.</summary>
    public static PoolStartScriptResult Check(string projectFolder, string setting)
    {
        var refuse = (string why) => new PoolStartScriptResult(setting, null, why);
        var parts = setting.Split('/', '\\');
        if (System.IO.Path.IsPathRooted(setting) || setting.StartsWith('/') || setting.StartsWith('\\') || setting.Contains(':', StringComparison.Ordinal))
        {
            return refuse("pool.startCommand must be a path relative to the project's folder in the workspace, not an absolute path");
        }

        if (parts.Any(p => p == ".."))
        {
            return refuse("pool.startCommand must not contain '..'");
        }

        var root = RealPath(System.IO.Path.GetFullPath(projectFolder));
        var current = root;
        foreach (var part in parts.Where(p => p.Length > 0 && p != "."))
        {
            current = RealPath(System.IO.Path.Combine(current, part));
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefix = root.TrimEnd(System.IO.Path.DirectorySeparatorChar) + System.IO.Path.DirectorySeparatorChar;
        if (!current.StartsWith(prefix, comparison))
        {
            return refuse("pool.startCommand leads outside the project's folder in the workspace (a link?)");
        }

        return File.Exists(current)
            ? new PoolStartScriptResult(setting, current, null)
            : refuse($"the start script {setting} does not exist in the project's folder");
    }

    private static string? Read(Workspace.Workspace workspace, string projectKey)
    {
        if (new ProjectRegistry(workspace).Get(projectKey) is not { } record)
        {
            return null;
        }

        var path = ConfigLoader.ConfigPath(record.RepositoryFolder, workspace.ProjectFolder(projectKey));
        return File.Exists(path) && ConfigLoader.LoadFile(path).Pool.StartCommand?.Trim() is { Length: > 0 } text ? text : null;
    }

    /// <summary>The path with every link on it followed. A path that does not exist keeps its last known form.</summary>
    private static string RealPath(string path)
    {
        try
        {
            FileSystemInfo info = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
            return info.LinkTarget is not null && info.ResolveLinkTarget(true) is { } target ? target.FullName : path;
        }
        catch (IOException)
        {
            return path;
        }
    }
}
