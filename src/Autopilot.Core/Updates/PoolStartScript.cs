using Autopilot.Core.Config;
using Autopilot.Core.Workspace;

namespace Autopilot.Core.Updates;

/// <summary>
/// What the setting <c>pool.startCommand</c> gives for a start: a checked script path, or the reason nothing may start, or nothing
/// when the project sets none (ADR 0293). When the settings cannot be read, there is a <see cref="Refusal"/> and no
/// <see cref="Setting"/>: nobody knows whether a script is set. <see cref="ByHand"/> is the script a person can run after they fix it.
/// </summary>
public sealed record PoolStartScriptResult(string? Setting, string? Path, string? Refusal, string? ByHand = null)
{
    public bool IsSet => Setting is not null;

    public bool IsValid => Path is not null;

    /// <summary>No script is set and nothing is wrong: the pool is started the plain way.</summary>
    public bool IsPlain => Setting is null && Refusal is null;

    /// <summary>The settings could not be read: this start is skipped, and no pause is stored, so the next one tries again.</summary>
    public bool IsUnreadable => Setting is null && Refusal is not null;
}

/// <summary>
/// Resolves <c>pool.startCommand</c>: the plain name of the script, directly in the project's folder in the workspace, that starts
/// the pool. Never a command line, never a folder, never a link, never a file in the repository, which agents write to. The folder
/// itself may be a link. Any I/O error refuses. The check is made again right before every start.
/// </summary>
public static class PoolStartScript
{
    /// <summary>The batch file Autopilot writes next to a script to start it on Windows.</summary>
    public const string WindowsWrapperName = ".pool-start.cmd";

    private static readonly string[] WindowsExtensions = [".cmd", ".bat", ".exe"];

    /// <summary>Reads <c>pool.startCommand</c> of the project and checks it.</summary>
    public static PoolStartScriptResult Resolve(Workspace.Workspace workspace, string projectKey)
    {
        var folder = workspace.ProjectFolder(projectKey);
        string? setting;
        try
        {
            setting = Read(ConfigLoader.ConfigPath(folder, folder));
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            return new PoolStartScriptResult(null, null, $"the settings of project {projectKey} cannot be read ({ex.Message})");
        }

        return setting is null ? new PoolStartScriptResult(null, null, null) : Check(folder, setting);
    }

    /// <summary>Checks one setting value against the project's folder.</summary>
    public static PoolStartScriptResult Check(string projectFolder, string setting)
    {
        if (setting is "." or ".." || setting.Any(c => c is '/' or '\\' or ':' or '=' or '"' || char.IsControl(c)))
        {
            // The value is not printed: someone may have pasted a command line with a password in it.
            return new PoolStartScriptResult(setting, null,
                "pool.startCommand must be the plain name of a file directly in the project's folder in the workspace: no folders, no path, no command line");
        }

        // A name with a space may be a command line too, so only a name without one is repeated.
        var name = setting.Any(char.IsWhiteSpace) ? "named by pool.startCommand" : setting;
        PoolStartScriptResult Refuse(string why, string? byHand = null) => new(setting, null, $"the start script {name} {why}", byHand);
        if (setting.Equals(WindowsWrapperName, StringComparison.OrdinalIgnoreCase))
        {
            return Refuse("has the name of the file Autopilot writes itself; rename it");
        }

        try
        {
            var path = System.IO.Path.Combine(System.IO.Path.GetFullPath(projectFolder), setting);
            var file = new FileInfo(path);
            if (file.LinkTarget is not null)
            {
                return Refuse("is a link; it must be a regular file in the project's folder");
            }

            if (Directory.Exists(path))
            {
                return Refuse("is a folder, not a file");
            }

            if (!file.Exists)
            {
                return Refuse("does not exist in the project's folder");
            }

            // A pipe, a socket or a device has no length; it is never opened.
            if (file.Length == 0)
            {
                return Refuse("is empty or is not a regular file");
            }

            var quoted = "\"" + path + "\"";
            if (OperatingSystem.IsWindows())
            {
                return WindowsExtensions.Contains(System.IO.Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)
                    ? new PoolStartScriptResult(setting, path, null)
                    : Refuse("must be a .cmd, .bat or .exe file");
            }

            if ((File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
            {
                return Refuse("is not executable (chmod +x)", quoted);
            }

            return HasMissingInterpreter(path)
                ? Refuse("names an interpreter in its first line that does not exist (are its line endings the Windows ones?)", quoted)
                : new PoolStartScriptResult(setting, path, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Refuse($"cannot be checked ({ex.Message})");
        }
    }

    private static bool HasMissingInterpreter(string path)
    {
        using var stream = File.OpenRead(path);
        var head = new byte[512];
        var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        var line = System.Text.Encoding.UTF8.GetString(head, 0, read).Split('\n')[0];
        if (!line.StartsWith("#!", StringComparison.Ordinal))
        {
            return false;
        }

        // '\r' is left on the name on purpose: the kernel would look for it too.
        var interpreter = line[2..].TrimStart(' ', '\t').Split(' ', '\t')[0];
        return interpreter.StartsWith('/') && !File.Exists(interpreter);
    }

    private static string? Read(string path)
    {
        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }

        return ConfigLoader.Parse(json, path).Pool?.StartCommand?.Trim() is { Length: > 0 } text ? text : null;
    }
}
