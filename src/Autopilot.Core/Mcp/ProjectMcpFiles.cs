using System.Text.Json;

namespace Autopilot.Core.Mcp;

/// <summary>Where one MCP server of a run came from (ADR 0280): the project's own file or the repository's.</summary>
/// <param name="Kind"><see cref="ProjectMcpFiles.ProjectKind"/> or <see cref="ProjectMcpFiles.RepositoryKind"/>.</param>
/// <param name="File">The full path of the file that defined it.</param>
/// <param name="OverridesRepository">True when the project's file won over a server of the same name in the repository's file.</param>
public sealed record McpServerSource(string Kind, string File, bool OverridesRepository);

/// <summary>What a lookup of servers found: the specs, where each came from, and the project's own file when there is one.</summary>
public sealed record McpLookup(IReadOnlyDictionary<string, McpServerSpec> Servers, IReadOnlyDictionary<string, McpServerSource> Sources, string? LocalFile)
{
    public static McpLookup Empty { get; } = new(new Dictionary<string, McpServerSpec>(), new Dictionary<string, McpServerSource>(), null);
}

/// <summary>
/// The two places a server of the <c>mcp</c> setting is looked up (ADR 0280, building on ADR 0174): first the project's own
/// <c>.mcp.json</c> in its workspace folder (<c>~/.autopilot/projects/&lt;project&gt;/.mcp.json</c>, next to <c>autopilot.json</c>), then the
/// repository's. The same name in both: the project's file wins. Only the file in the workspace folder counts, never a file in the
/// repository or a worktree, however it got there.
/// </summary>
public static class ProjectMcpFiles
{
    public const string FileName = ".mcp.json";
    public const string ProjectKind = "project";
    public const string RepositoryKind = "repository";

    /// <summary>
    /// The project's own file, or null when there is none. <paramref name="dataFolder"/> is the project's workspace folder; null (a project
    /// whose data lives in the repository) has no such file, and a folder inside the repository is never taken.
    /// </summary>
    public static string? LocalFile(string repositoryFolder, string? dataFolder)
    {
        if (string.IsNullOrWhiteSpace(dataFolder))
        {
            return null;
        }

        string file;
        try
        {
            file = Path.GetFullPath(Path.Combine(dataFolder, FileName));
            if (!string.IsNullOrWhiteSpace(repositoryFolder) && IsInside(file, Path.GetFullPath(repositoryFolder)))
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        return File.Exists(file) ? file : null;
    }

    private static bool IsInside(string path, string folder)
    {
        var root = Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.StartsWith(root, comparison);
    }

    /// <summary>The servers named in <paramref name="names"/>: the project's file first, then the repository's. Without a project file it is the repository's alone.</summary>
    public static McpLookup Find(string repositoryFolder, string? dataFolder, IReadOnlyList<string> names)
    {
        var repositoryFile = Path.Combine(repositoryFolder, FileName);
        var repository = Read(repositoryFile, names, relativeTo: null);
        var local = LocalFile(repositoryFolder, dataFolder);
        if (local is null)
        {
            return new McpLookup(repository, new Dictionary<string, McpServerSource>(), null);
        }

        var own = Read(local, names, relativeTo: Path.GetDirectoryName(local));
        var servers = new Dictionary<string, McpServerSpec>(StringComparer.Ordinal);
        var sources = new Dictionary<string, McpServerSource>(StringComparer.Ordinal);
        foreach (var (name, spec) in repository)
        {
            servers[name] = spec;
            sources[name] = new McpServerSource(RepositoryKind, repositoryFile, false);
        }

        foreach (var (name, spec) in own)
        {
            servers[name] = spec;
            sources[name] = new McpServerSource(ProjectKind, local, repository.ContainsKey(name));
        }

        return new McpLookup(servers, sources, local);
    }

    /// <summary>The server names of the project's own file and of the repository's, each sorted. A file that is missing or unreadable has none.</summary>
    public static (IReadOnlyList<string> Local, IReadOnlyList<string> Repository, string? LocalFile) NamesOf(string repositoryFolder, string? dataFolder)
    {
        var local = LocalFile(repositoryFolder, dataFolder);
        return (local is null ? [] : NamesIn(local), NamesIn(Path.Combine(repositoryFolder, FileName)), local);
    }

    private static string[] NamesIn(string file)
    {
        try
        {
            if (!File.Exists(file))
            {
                return [];
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            return doc.RootElement.TryGetProperty("mcpServers", out var servers) && servers.ValueKind == JsonValueKind.Object
                ? [.. servers.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)]
                : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// The stdio servers of <paramref name="names"/> in one file. A name the file does not have, or a server that is not a command, is
    /// left out. With <paramref name="relativeTo"/>, a relative path in the command, an argument or <c>cwd</c> starts from that folder.
    /// </summary>
    public static IReadOnlyDictionary<string, McpServerSpec> Read(string file, IReadOnlyList<string> names, string? relativeTo)
    {
        var result = new Dictionary<string, McpServerSpec>(StringComparer.Ordinal);
        if (names.Count == 0 || !File.Exists(file))
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (!doc.RootElement.TryGetProperty("mcpServers", out var servers) || servers.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            foreach (var name in names)
            {
                if (servers.TryGetProperty(name, out var server) && server.ValueKind == JsonValueKind.Object
                    && server.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String
                    && command.GetString() is { Length: > 0 } program)
                {
                    var args = server.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Array
                        ? a.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? string.Empty : string.Empty).ToList()
                        : [];
                    Dictionary<string, string>? env = null;
                    if (server.TryGetProperty("env", out var e) && e.ValueKind == JsonValueKind.Object)
                    {
                        env = [];
                        foreach (var p in e.EnumerateObject())
                        {
                            env[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? string.Empty : p.Value.ToString();
                        }
                    }

                    string? cwd = server.TryGetProperty("cwd", out var c) && c.ValueKind == JsonValueKind.String && c.GetString() is { Length: > 0 } dir ? dir : null;
                    if (relativeTo is not null)
                    {
                        program = ResolveCommand(program, relativeTo);
                        args = [.. args.Select(x => ResolveArgument(x, relativeTo))];
                        cwd = cwd is null ? null : ResolvePath(cwd, relativeTo);
                    }

                    result[name] = new McpServerSpec(program, args, env is { Count: > 0 } ? env : null, cwd);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // An unreadable file means no server: the tools stay denied.
        }

        return result;
    }

    private static bool HasSeparator(string value) => value.Contains('/', StringComparison.Ordinal) || value.Contains('\\', StringComparison.Ordinal);

    private static bool Explicit(string value) =>
        value is "." or ".." || value.StartsWith("./", StringComparison.Ordinal) || value.StartsWith(".\\", StringComparison.Ordinal)
        || value.StartsWith("../", StringComparison.Ordinal) || value.StartsWith("..\\", StringComparison.Ordinal);

    /// <summary>A command that names a folder (<c>bin/server</c>, <c>./server</c>) and is not a full path starts from the file's folder; a bare name is looked up on PATH.</summary>
    private static string ResolveCommand(string command, string folder) =>
        HasSeparator(command) && !Path.IsPathRooted(command) && !command.StartsWith('@') ? ResolvePath(command, folder) : command;

    /// <summary>An argument is resolved only when it is written as a relative path (<c>./x</c>, <c>../x</c>), so <c>-y</c> and <c>@scope/pkg</c> stay as they are.</summary>
    private static string ResolveArgument(string argument, string folder) => Explicit(argument) ? ResolvePath(argument, folder) : argument;

    private static string ResolvePath(string value, string folder) =>
        Path.IsPathRooted(value) ? value : Path.GetFullPath(Path.Combine(folder, value.Replace('\\', Path.DirectorySeparatorChar)));
}
