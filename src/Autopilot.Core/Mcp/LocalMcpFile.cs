using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Core.Mcp;

/// <summary>
/// Reads the project's own <c>.mcp.json</c> (ADR 0280) and fails closed. A server starts in the agent's worktree (Claude Code ignores
/// a <c>cwd</c> in the run's mcp.json), so a relative path would name a file an agent can write, and that code would get the server's
/// env. Every path is therefore made absolute from the folder of the file, and a server is left out, with a reason, when that is not
/// possible. A bare command is the file of that name next to the
/// project's file, else the full path that PATH gives. A shell is kept only for a full path, and a launcher that cannot be checked
/// is never kept (<see cref="LocalShell"/>).
/// </summary>
internal static partial class LocalMcpFile
{
    private static readonly HashSet<string> PathExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".js", ".mjs", ".cjs", ".ts", ".py", ".rb", ".php", ".pl", ".lua", ".sh", ".ps1", ".cmd", ".bat", ".exe", ".dll", ".jar",
        ".json", ".yaml", ".yml", ".toml", ".ini", ".conf", ".config", ".env", ".db", ".sqlite", ".txt", ".md",
    };

    /// <summary>Interpreters whose first plain argument is the script they run.</summary>
    internal static readonly HashSet<string> Interpreters = new(StringComparer.OrdinalIgnoreCase) { "node", "nodejs", "python", "python3", "py", "ruby", "php", "perl" };

    /// <summary>After one of these, what follows is not a script file.</summary>
    private static readonly HashSet<string> NoScript = new(StringComparer.Ordinal) { "-m", "-c", "-e", "-p", "--eval", "--print" };

    /// <summary>For php, <c>-c</c> names an ini file and <c>-e</c> only adds debug information: a script still follows.</summary>
    private static readonly HashSet<string> PhpNotCode = new(StringComparer.Ordinal) { "-c", "-e" };

    /// <summary>Options whose value is the next argument and is not the script.</summary>
    private static readonly HashSet<string> TakesValue = new(StringComparer.Ordinal) { "-r", "--require", "--import", "--loader", "-W", "-X" };

    [GeneratedRegex(@"^@[a-z0-9~-][a-z0-9._~-]*/[a-z0-9._~-]+(@[^/\\]*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex ScopedPackage();

    private sealed class Problem(string what) : Exception(what);

    /// <summary>The servers of <paramref name="names"/> the file defines and can be used, and why each other one is left out.</summary>
    public static (Dictionary<string, McpServerSpec> Servers, Dictionary<string, string> Problems) Read(string file, IReadOnlyList<string> names)
    {
        var servers = new Dictionary<string, McpServerSpec>(StringComparer.Ordinal);
        var problems = new Dictionary<string, string>(StringComparer.Ordinal);
        var folder = Path.GetDirectoryName(file)!;
        string? broken = null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                broken = "is not a JSON object";
            }
            else if (!doc.RootElement.TryGetProperty("mcpServers", out var entries) || entries.ValueKind != JsonValueKind.Object)
            {
                broken = "has no \"mcpServers\" object";
            }
            else
            {
                foreach (var name in names)
                {
                    if (!entries.TryGetProperty(name, out var entry))
                    {
                        continue;
                    }

                    try
                    {
                        servers[name] = SpecOf(entry, folder);
                    }
                    catch (Exception ex) when (ex is Problem or ArgumentException or NotSupportedException or IOException)
                    {
                        problems[name] = $"{file}: the entry \"{name}\" {(ex is Problem ? ex.Message : "has a path that cannot be read")}";
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            // The line only: the parser's own message can quote the text of the file.
            broken = $"is not valid JSON (line {(ex.LineNumber ?? 0) + 1})";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            broken = "cannot be read";
        }

        if (broken is not null)
        {
            foreach (var name in names)
            {
                problems[name] = $"{file} {broken}";
            }
        }

        return (servers, problems);
    }

    private static McpServerSpec SpecOf(JsonElement entry, string folder)
    {
        if (entry.ValueKind != JsonValueKind.Object)
        {
            throw new Problem("is not an object");
        }

        if (!entry.TryGetProperty("command", out var command) || command.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(command.GetString()))
        {
            throw new Problem("has no \"command\" text (only stdio servers are supported)");
        }

        var args = new List<string>();
        if (entry.TryGetProperty("args", out var a))
        {
            if (a.ValueKind != JsonValueKind.Array || a.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String))
            {
                throw new Problem("has \"args\" that is not a list of texts");
            }

            args = [.. a.EnumerateArray().Select(x => x.GetString()!)];
        }

        if (entry.TryGetProperty("env", out var env)
            && (env.ValueKind != JsonValueKind.Object || env.EnumerateObject().Any(p => p.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False))))
        {
            throw new Problem("has an \"env\" that is not an object of texts");
        }

        if (entry.TryGetProperty("cwd", out _))
        {
            throw new Problem("has a \"cwd\", which Claude Code ignores; remove it and write full paths");
        }

        var program = Command(command.GetString()!, folder);
        if (LocalShell.IsUncheckedLauncher(program, args))
        {
            var how = LocalShell.IsNpmExec(program, args)
                ? "; for npm exec, name the package, give only options such as -y before --, and the package's options after it, as in: npm exec pkg -- --port 1 (--package=pkg and --package pkg are accepted before --, only for a plain registry name such as pkg, @scope/pkg or pkg@1.2.3, not a path, URL, git or file value; -p is not accepted; with --package the command after it must be there and be a plain program name such as pkg-server, not a path or URL, not an interpreter, a shell or another launcher such as node, sh or npx, and not a shell word such as exec)"
                : string.Empty;
            throw new Problem("starts a launcher that would look in the agent's worktree and cannot be checked; write the program itself with the full path of what it runs" + how);
        }

        // The image exception is judged on the command as written, before it becomes a full path.
        var written = command.GetString()!;
        var image = IsFull(written) || written.IndexOfAny(['/', '\\', ':']) < 0 ? LocalShell.ContainerImageIndex(written, args) : -1;
        var resolved = args.Select((x, i) => i == image ? Image(x, folder, i) : Argument(x, folder, i)).ToList();
        RequireFullScript(program, resolved, folder);
        if (LocalShell.RunsTheWorktree(program, resolved))
        {
            throw new Problem("starts a shell that would look in the agent's worktree; write the program itself, or give the shell the full path of a file that exists");
        }

        return new McpServerSpec(program, resolved, ProjectMcpFiles.EnvOf(entry));
    }

    private static string Command(string command, string folder)
    {
        if (command.StartsWith("${", StringComparison.Ordinal))
        {
            var expanded = McpEnvironment.Expand(command, Environment.GetEnvironmentVariable);
            return IsFull(expanded) ? expanded : throw new Problem("has a command that does not expand to a full path");
        }

        if (IsFull(command))
        {
            return command;
        }

        var hasFolder = command.Contains('/', StringComparison.Ordinal) || command.Contains('\\', StringComparison.Ordinal) || command.Contains(':', StringComparison.Ordinal);
        var path = Combine(folder, command);
        string[] extensions = OperatingSystem.IsWindows() ? [string.Empty, ".exe", ".cmd", ".bat", ".com"] : [string.Empty];
        if (extensions.Select(e => path + e).FirstOrDefault(File.Exists) is { } found)
        {
            return found;
        }

        if (hasFolder)
        {
            throw new Problem("has a command that is a relative path to nothing in the folder of the file");
        }

        // The full path, so that a file in the worktree cannot win the lookup. A name PATH does not have is left for the run to report.
        return OnPath(command, Environment.GetEnvironmentVariable("PATH"), OperatingSystem.IsWindows()) ?? command;
    }

    /// <summary>The file a bare name starts, looked up in the folders of <paramref name="path"/> that are full paths; null when none has it.</summary>
    internal static string? OnPath(string command, string? path, bool windows)
    {
        string[] extensions = !windows ? [string.Empty] : Path.HasExtension(command) ? [string.Empty, ".com", ".exe", ".bat", ".cmd"] : [".com", ".exe", ".bat", ".cmd"];
        return (path ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(Path.IsPathFullyQualified)
            .SelectMany(folder => extensions.Select(e => Path.Combine(folder, command + e)))
            .FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// The argument in the image position after <c>docker run</c> or <c>podman run</c> (ADR 0305). One with a transport prefix leaves the
    /// server out. A registry image reference that names no file or folder next to the file is kept as written; anything else is judged
    /// as any argument.
    /// </summary>
    private static string Image(string value, string folder, int index)
    {
        var text = value.StartsWith("${", StringComparison.Ordinal) ? McpEnvironment.Expand(value, Environment.GetEnvironmentVariable) : value;
        if (LocalShell.HasImageTransport(text))
        {
            throw new Problem($"has an image (argument number {index + 1}) with a transport prefix such as docker-archive: or dir:; name an image of a registry");
        }

        var path = Combine(folder, value);
        return LocalShell.IsRegistryImage(value) && !File.Exists(path) && !Directory.Exists(path) ? value : Argument(value, folder, index);
    }

    private static string Argument(string argument, string folder, int index)
    {
        var what = $"has an argument (number {index + 1}) that looks like a relative path to nothing in the folder of the file; write a full path";
        var prefix = string.Empty;
        var value = argument;
        var equals = argument.IndexOf('=', StringComparison.Ordinal);
        if (equals > 0 && argument.AsSpan(0, equals).IndexOfAny('/', '\\') < 0)
        {
            // An "=" inside a reference (${NAME:---a=b}) is part of its default: what follows it is judged as text, whatever the
            // variable holds, and then the reference is judged as a whole.
            if (argument.StartsWith("${", StringComparison.Ordinal) && equals < argument.IndexOf('}', StringComparison.Ordinal))
            {
                RefuseRelativeText(argument[(equals + 1)..], folder, what);
            }
            else
            {
                prefix = argument[..(equals + 1)];
                value = argument[(equals + 1)..];
            }
        }

        if (value.Length == 0)
        {
            return argument;
        }

        if (value.StartsWith("${", StringComparison.Ordinal))
        {
            var expanded = McpEnvironment.Expand(value, Environment.GetEnvironmentVariable);
            if (IsFull(expanded))
            {
                return prefix + expanded;
            }

            // A value that is one reference and nothing else (a key, a name) stays as written, unless what it holds is a relative path.
            if (value.IndexOf('}', StringComparison.Ordinal) != value.Length - 1)
            {
                throw new Problem(what);
            }

            return !IsRelativePath(expanded, folder) ? argument
                : throw new Problem($"has an argument (number {index + 1}) that is a reference to a relative path; put a full path in the variable");
        }

        // A full path, or a Windows switch such as /c.
        if (IsFull(value) || IsSwitch(value))
        {
            return argument;
        }

        if (value.StartsWith('-'))
        {
            // An option without "=": a path glued to it (-r./hook.js) cannot be told apart from the option.
            return value.Contains('/', StringComparison.Ordinal) || value.Contains('\\', StringComparison.Ordinal) ? throw new Problem(what) : argument;
        }

        if (ScopedPackage().IsMatch(value))
        {
            return argument;
        }

        var path = Combine(folder, value);
        if (File.Exists(path) || Directory.Exists(path))
        {
            return prefix + path;
        }

        if (value.Contains("://", StringComparison.Ordinal))
        {
            return argument;
        }

        return LooksLikePath(value) ? throw new Problem(what) : argument;
    }

    /// <summary>Leaves the server out when the text in a reference's default, after its "=", looks like a relative path to nothing.</summary>
    private static void RefuseRelativeText(string text, string folder, string what)
    {
        if (text.Length == 0 || IsFull(text) || IsSwitch(text))
        {
            return;
        }

        var refused = text.StartsWith('-')
            ? text.Contains('/', StringComparison.Ordinal) || text.Contains('\\', StringComparison.Ordinal)
            : !ScopedPackage().IsMatch(text) && !text.Contains("://", StringComparison.Ordinal) && LooksLikePath(text)
                && !File.Exists(Combine(folder, text)) && !Directory.Exists(Combine(folder, text));
        if (refused)
        {
            throw new Problem(what);
        }
    }

    private static bool LooksLikePath(string value) =>
        value is "." or ".." || value.Contains('/', StringComparison.Ordinal) || value.Contains('\\', StringComparison.Ordinal)
        || PathExtensions.Contains(Path.GetExtension(value));

    /// <summary>
    /// True when the value of a variable, not a full path, would be read as a path from the current folder: it looks like one (an option
    /// with a slash too), or a file or folder of that name is next to the project's file.
    /// </summary>
    private static bool IsRelativePath(string value, string folder)
    {
        // "--name=value" is judged by its value, as the same text written out is.
        var equals = value.IndexOf('=', StringComparison.Ordinal);
        if (equals > 0 && value.AsSpan(0, equals).IndexOfAny('/', '\\') < 0)
        {
            value = value[(equals + 1)..];
        }

        if (value.Length == 0 || IsFull(value) || IsSwitch(value) || ScopedPackage().IsMatch(value))
        {
            return false;
        }

        if (value.StartsWith('-'))
        {
            return value.Contains('/', StringComparison.Ordinal) || value.Contains('\\', StringComparison.Ordinal);
        }

        var path = Combine(folder, value);
        return File.Exists(path) || Directory.Exists(path) || (!value.Contains("://", StringComparison.Ordinal) && LooksLikePath(value));
    }

    /// <summary><c>node server</c> runs <c>server.js</c> of the current folder, so the script of an interpreter must end as a full path.</summary>
    private static void RequireFullScript(string command, List<string> args, string folder)
    {
        var interpreter = Path.GetFileNameWithoutExtension(command);
        if (!Interpreters.Contains(interpreter))
        {
            return;
        }

        var php = interpreter.Equals("php", StringComparison.OrdinalIgnoreCase);

        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (NoScript.Contains(arg) && !(php && PhpNotCode.Contains(arg)))
            {
                return;
            }

            if (TakesValue.Contains(arg) || (php && arg == "-c"))
            {
                i++;
                continue;
            }

            if (arg.StartsWith('-') || IsSwitch(arg) || IsFull(arg))
            {
                continue;
            }

            var path = Combine(folder, arg);
            args[i] = new[] { ".js", ".cjs", ".mjs", ".py" }.Select(e => path + e).FirstOrDefault(File.Exists)
                ?? throw new Problem($"has a script (argument number {i + 1}) that is not a file in the folder of the file; write a full path");
            return;
        }
    }

    /// <summary>True for a path that does not depend on the current folder (a path from the root of the current drive counts).</summary>
    private static bool IsFull(string value) =>
        Path.IsPathFullyQualified(value) || (Path.IsPathRooted(value) && (value[0] == '/' || value[0] == '\\') && value.AsSpan(1).IndexOfAny('/', '\\') >= 0);

    private static bool IsSwitch(string value) =>
        OperatingSystem.IsWindows() && value.Length > 1 && value[0] == '/' && value.AsSpan(1).IndexOfAny('/', '\\') < 0;

    private static string Combine(string folder, string value) =>
        Path.GetFullPath(Path.Combine(folder, value.Replace('\\', Path.DirectorySeparatorChar)));
}
