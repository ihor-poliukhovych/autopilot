using System.Text.Json;

namespace Autopilot.Core.Mcp;

/// <summary>Where one MCP server of a run came from (ADR 0280): the project's own file or the repository's.</summary>
/// <param name="Kind"><see cref="ProjectMcpFiles.ProjectKind"/> or <see cref="ProjectMcpFiles.RepositoryKind"/>.</param>
/// <param name="File">The full path of the file that defined it.</param>
/// <param name="OverridesRepository">True when the project's file won over a server of the same name in the repository's file.</param>
public sealed record McpServerSource(string Kind, string File, bool OverridesRepository);

/// <summary>What a lookup of servers found: the specs, where each came from, and the project's own file when there is one.</summary>
/// <param name="Problems">
/// Server name to why it is left out although it is listed: the project's own file, or its entry there, cannot be used. The reason
/// names the file and the problem, never a value. The repository's server of that name is not taken in its place.
/// </param>
public sealed record McpLookup(IReadOnlyDictionary<string, McpServerSpec> Servers, IReadOnlyDictionary<string, McpServerSource> Sources, string? LocalFile,
    IReadOnlyDictionary<string, string>? Problems = null)
{
    public static McpLookup Empty { get; } = new(new Dictionary<string, McpServerSpec>(), new Dictionary<string, McpServerSource>(), null);
}

/// <summary>
/// The two places a server of the <c>mcp</c> setting is looked up (ADR 0280, building on ADR 0174): first the project's own
/// <c>.mcp.json</c> in its workspace folder (<c>~/.autopilot/projects/&lt;project&gt;/.mcp.json</c>, next to <c>autopilot.json</c>), then the
/// repository's. The same name in both: the project's file wins. Only the file in the workspace folder counts, never a file in the
/// repository or a worktree, however it got there. A project file that cannot be used never falls back to the repository's server.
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

        // A folder of that name is a broken file, not a missing one.
        return File.Exists(file) || Directory.Exists(file) ? file : null;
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
        var repository = Read(repositoryFile, names, out var refused);
        var local = LocalFile(repositoryFolder, dataFolder);
        if (local is null)
        {
            return new McpLookup(repository, new Dictionary<string, McpServerSource>(), null, refused.Count == 0 ? null : refused);
        }

        var (own, problems) = LocalMcpFile.Read(local, names);
        var servers = new Dictionary<string, McpServerSpec>(StringComparer.Ordinal);
        var sources = new Dictionary<string, McpServerSource>(StringComparer.Ordinal);
        foreach (var (name, spec) in repository)
        {
            if (!problems.ContainsKey(name))
            {
                servers[name] = spec;
                sources[name] = new McpServerSource(RepositoryKind, repositoryFile, false);
            }
        }

        foreach (var (name, spec) in own)
        {
            servers[name] = spec;
            sources[name] = new McpServerSource(ProjectKind, local, repository.ContainsKey(name) || refused.ContainsKey(name));
        }

        // A refused server of the repository counts only when the project's own file has nothing under that name.
        var reasons = new Dictionary<string, string>(problems, StringComparer.Ordinal);
        foreach (var (name, why) in refused.Where(r => !own.ContainsKey(r.Key)))
        {
            reasons.TryAdd(name, why);
        }

        return new McpLookup(servers, sources, local, reasons.Count == 0 ? null : reasons);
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
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("mcpServers", out var servers) && servers.ValueKind == JsonValueKind.Object
                ? [.. servers.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)]
                : [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// The stdio servers of <paramref name="names"/> in the repository's file, as written (a <c>cwd</c> there is not used). A name the
    /// file does not have, or a server that is not a command, is left out. The project's own file is read by <see cref="LocalMcpFile"/>.
    /// </summary>
    public static IReadOnlyDictionary<string, McpServerSpec> Read(string file, IReadOnlyList<string> names) => Read(file, names, out _);

    /// <param name="file">The repository's file.</param>
    /// <param name="names">The servers wanted.</param>
    /// <param name="refused">Name to why: a server that refers to a variable Autopilot never passes to a child process (ADR 0337).</param>
    private static Dictionary<string, McpServerSpec> Read(string file, IReadOnlyList<string> names, out Dictionary<string, string> refused)
    {
        refused = new Dictionary<string, string>(StringComparer.Ordinal);
        var result = new Dictionary<string, McpServerSpec>(StringComparer.Ordinal);
        if (names.Count == 0 || !File.Exists(file))
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("mcpServers", out var servers) || servers.ValueKind != JsonValueKind.Object)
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
                    var env = EnvOf(server);
                    var never = args.Prepend(program).Concat(env?.Values.AsEnumerable() ?? []).SelectMany(McpEnvironment.NeverPassed).Distinct(StringComparer.Ordinal).ToList();
                    if (never.Count > 0)
                    {
                        refused[name] = $"it refers to {string.Join(", ", never)}, which Autopilot does not give to a server of the repository's {FileName}; put the server in the project's own {FileName}, or use a variable with another name";
                        continue;
                    }

                    result[name] = new McpServerSpec(program, args, env);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // An unreadable file means no server: the tools stay denied.
        }

        return result;
    }

    /// <summary>The <c>env</c> object of an entry, values as text; null when it has none.</summary>
    internal static Dictionary<string, string>? EnvOf(JsonElement server)
    {
        if (!server.TryGetProperty("env", out var e) || e.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var env = new Dictionary<string, string>();
        foreach (var p in e.EnumerateObject())
        {
            env[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? string.Empty : p.Value.ToString();
        }

        return env.Count > 0 ? env : null;
    }
}
