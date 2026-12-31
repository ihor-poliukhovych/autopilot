using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Paths;

namespace Autopilot.Core.Policy;

public static class ToolPolicyEvaluator
{
    /// <summary>Tool input fields that name a file or folder.</summary>
    private static readonly string[] PathFields = ["file_path", "notebook_path", "path"];

    private static readonly HashSet<string> WriteTools = new(StringComparer.Ordinal)
    {
        "Write", "Edit", "MultiEdit", "NotebookEdit",
    };

    /// <summary>Claude Code's built-in tool for returning a --json-schema answer.</summary>
    public const string StructuredOutputTool = "StructuredOutput";

    /// <summary>
    /// Tools the evaluator has rules for. Any other tool (PowerShell, Task, Agent, WebFetch, ...)
    /// is denied even when a role lists it, because nothing here checks what it does.
    /// MCP tools (<c>mcp__*</c>) are also known; they are checked like any other tool.
    /// </summary>
    public static IReadOnlyList<string> KnownTools { get; } =
        ["Read", "Grep", "Glob", "Edit", "Write", "MultiEdit", "NotebookEdit", "Bash", "WebFetch", "WebSearch", "Skill", StructuredOutputTool];

    /// <summary>
    /// Shell text that could chain, redirect or substitute commands, expand variables or the home
    /// folder (<c>$</c>, <c>%</c>, <c>~</c>), or make bash pass other words than the hook reads: quotes and the
    /// backslash escape (<c>-\-output</c> reaches the program as <c>--output</c>), brace expansion (<c>-{-output=x,}</c>),
    /// bracket globs and extended globs or subshells (<c>[</c>, <c>(</c>).
    /// </summary>
    private static readonly string[] ForbiddenShellText =
        [";", "&", "|", ">", "<", "`", "$", "%", "~", "\"", "'", "\\", "{", "}", "[", "]", "(", ")", "\n", "\r"];

    /// <summary>The refused shell text, for tests that check the role prompts name every one of them.</summary>
    internal static IReadOnlyList<string> RefusedShellText => ForbiddenShellText;

    /// <summary>
    /// Argument prefixes denied after an allowed command prefix. They write output to a chosen place
    /// (<c>--output</c>, <c>-o</c>), compare or run files outside git's control (<c>--no-index</c>,
    /// <c>--ext-diff</c>, <c>--exec</c>), change git's or MSBuild's configuration or target folder
    /// (<c>--config</c>, <c>-c</c>, <c>--git-dir</c>, <c>--work-tree</c>, <c>-C</c>), or load code and
    /// properties from elsewhere (<c>--source</c>, <c>--property</c>, <c>-p:</c>, <c>/p:</c>).
    /// Matching ignores case, so <c>/P:</c> is covered by <c>/p:</c>.
    /// </summary>
    public static IReadOnlyList<string> ForbiddenArgumentPrefixes { get; } =
    [
        "--output", "-o", "--no-index", "--ext-diff", "--exec", "--config", "-c",
        "--git-dir", "--work-tree", "-C", "--source", "--property", "-p:", "/p:",
    ];

    /// <summary>
    /// The read-only git commands every role that has the shell may run, whatever its configured list says. <c>git branch</c> is
    /// allowed only to list (see <see cref="GitBranchProblem"/>), never to create, rename or delete a branch.
    /// </summary>
    public static IReadOnlyList<string> ReadOnlyGitCommands { get; } =
        ["git log", "git show", "git branch", "git diff", "git status", "git rev-parse", "git ls-files"];

    // The options of "git branch" that only list. Any other option can change a branch (-d, -D, -m, -c, -f, -u, ...).
    private static readonly string[] BranchListOptions =
    [
        "--list", "--show-current", "-a", "--all", "-r", "--remotes", "-v", "-vv", "--verbose", "--contains", "--no-contains",
        "--merged", "--no-merged", "--points-at", "--no-color", "--color", "--column", "--no-column", "--sort", "--abbrev", "--no-abbrev",
    ];

    // A name without one of these makes git branch create a branch.
    private static readonly string[] BranchPatternOptions = ["--list", "--contains", "--no-contains", "--merged", "--no-merged", "--points-at"];

    /// <summary>Why this <c>git branch</c> may change a branch (and so is refused), or null when it only lists.</summary>
    public static string? GitBranchProblem(string arguments)
    {
        var tokens = (arguments ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var listing = tokens.Any(t => BranchPatternOptions.Any(o => t.Equals(o, StringComparison.Ordinal) || t.StartsWith(o + "=", StringComparison.Ordinal)));
        foreach (var token in tokens)
        {
            if (!token.StartsWith('-'))
            {
                // A name, a pattern or the commit of --contains: only in a listing.
                if (!listing)
                {
                    return $"'git branch {token}' would create a branch; only listing is allowed (git branch --list {token})";
                }

                continue;
            }

            if (!BranchListOptions.Any(o => token.Equals(o, StringComparison.Ordinal) || token.StartsWith(o + "=", StringComparison.Ordinal)))
            {
                return $"'git branch {token}' can change a branch; only the listing options are allowed";
            }
        }

        return null;
    }

    /// <summary>
    /// Decides a shell command line a person stored on a task (the goal check, D-071) by the same rules as the shell of an
    /// agent: a project command exactly as configured, otherwise a command on the allowed list with arguments that pass
    /// <see cref="ForbiddenArgumentPrefixes"/> and without chaining, redirection, substitution, variables, quotes or escapes.
    /// </summary>
    public static PolicyDecision EvaluateShellCommand(string command, IReadOnlyList<string> allowedCommands, IReadOnlyList<string> configuredCommands)
    {
        ArgumentNullException.ThrowIfNull(allowedCommands);
        ArgumentNullException.ThrowIfNull(configuredCommands);
        var input = JsonSerializer.SerializeToElement(new { command = command ?? string.Empty });
        var policy = new ToolPolicy(Config.AgentRole.Implementer, Path.GetTempPath(), ["Bash"], [], [], allowedCommands, 1, string.Empty, configuredCommands);
        return Evaluate(new ToolCall("Bash", input), policy, 1);
    }

    /// <summary>Decides one tool call. callNumber is 1 for the first call of the run.</summary>
    public static PolicyDecision Evaluate(ToolCall call, ToolPolicy policy, int callNumber)
    {
        try
        {
            using var paths = PathWalk.Begin(policy is null ? [] :
                [policy.WorktreeRoot, policy.WorkspaceProjectsFolder, policy.KnowledgeFolder, .. policy.ExtraFolders ?? [], .. policy.ReadOnlyFolders ?? [], .. policy.RunConfigFolders ?? []]);
            return EvaluateCore(call!, policy!, callNumber);
        }
        catch (PathDeniedException ex)
        {
            return PolicyDecision.Deny(ex.Message);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Fail closed: anything unexpected is a deny.
            return PolicyDecision.Deny($"policy check failed: {ex.Message}");
        }
    }

    /// <summary>
    /// The web tools only reach public https pages: no other scheme, no credentials in the address, no port other than 443,
    /// no local or private host (loopback, link-local, private ranges, single-label and .local/.internal names).
    /// A name that resolves to a private address cannot be seen here; the roles that get these tools have no shell and no write access.
    /// A scheduled prompt that was given WebFetch (ADR 0224) carries <paramref name="hosts"/>: the address must also be on one of
    /// them or on a subdomain of one, and a private or local address is denied even when it is listed. The research role has no
    /// list (null), so its rules are unchanged. A scheduled run has a shell, so a listed name that resolves to a private address
    /// is not caught here either; the list is the person's own choice of public sites.
    /// </summary>
    private static PolicyDecision EvaluateWeb(string tool, JsonElement input, IReadOnlyList<string>? hosts = null)
    {
        if (input.ValueKind != JsonValueKind.Object)
        {
            return PolicyDecision.Deny($"{tool} needs an input object");
        }

        if (tool == "WebSearch")
        {
            return input.TryGetProperty("query", out var query)
                && query.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(query.GetString())
                && query.GetString()!.Length <= 400
                ? PolicyDecision.Allow("web search")
                : PolicyDecision.Deny("WebSearch needs a 'query' text of at most 400 characters");
        }

        if (!input.TryGetProperty("url", out var url) || url.ValueKind != JsonValueKind.String
            || !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri))
        {
            return PolicyDecision.Deny("WebFetch needs a 'url' with an absolute address");
        }

        if (uri.Scheme != Uri.UriSchemeHttps)
        {
            return PolicyDecision.Deny("WebFetch reaches https addresses only");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return PolicyDecision.Deny("WebFetch address must not carry credentials");
        }

        if (!uri.IsDefaultPort)
        {
            return PolicyDecision.Deny("WebFetch address must use the default port");
        }

        if (uri.AbsoluteUri.Length > 2000)
        {
            return PolicyDecision.Deny("WebFetch address is too long");
        }

        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        if (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var ip))
        {
            if (!IsPublicAddress(ip))
            {
                return PolicyDecision.Deny("WebFetch must not reach a private or local address");
            }

            return OnHostList(host, hosts) ? PolicyDecision.Allow("web fetch") : PolicyDecision.Deny($"WebFetch host {host} is not on this schedule's host list");
        }

        if (!host.Contains('.', StringComparison.Ordinal)
            || host == "localhost" || host.EndsWith(".localhost", StringComparison.Ordinal)
            || host.EndsWith(".local", StringComparison.Ordinal) || host.EndsWith(".internal", StringComparison.Ordinal)
            || host.EndsWith(".lan", StringComparison.Ordinal) || host.EndsWith(".home.arpa", StringComparison.Ordinal))
        {
            return PolicyDecision.Deny("WebFetch must not reach a local host name");
        }

        return OnHostList(host, hosts) ? PolicyDecision.Allow("web fetch") : PolicyDecision.Deny($"WebFetch host {host} is not on this schedule's host list");
    }

    /// <summary>True when there is no host list (null; an empty list allows nothing), or the host is a listed host or a subdomain of one.</summary>
    private static bool OnHostList(string host, IReadOnlyList<string>? hosts) =>
        hosts is null
        || hosts.Any(h => host.Equals(h, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));

    /// <summary>False for an address that is not on the public internet. Shared by <c>WebFetch</c> and the links of tasks (ADR 0275).</summary>
    internal static bool IsPublicAddress(System.Net.IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (System.Net.IPAddress.IsLoopback(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast
            || ip.Equals(System.Net.IPAddress.Any) || ip.Equals(System.Net.IPAddress.IPv6Any))
        {
            return false;
        }

        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            var b6 = ip.GetAddressBytes();
            // fc00::/7 unique local, and 64:ff9b::/96 (NAT64), which stands for any IPv4 address, private ones too.
            return (b6[0] & 0xFE) != 0xFC
                && !(b6[0] == 0 && b6[1] == 0x64 && b6[2] == 0xff && b6[3] == 0x9b && b6.AsSpan(4, 8).IndexOfAnyExcept((byte)0) < 0);
        }

        var b = ip.GetAddressBytes();
        return !(b[0] == 10
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 100 && b[1] is >= 64 and <= 127)
            || (b[0] == 192 && b[1] == 0 && b[2] == 0)
            || (b[0] == 198 && b[1] is 18 or 19)
            || (b[0] == 168 && b[1] == 63 && b[2] == 129 && b[3] == 16) // a cloud platform's internal service
            || b[0] == 0 || b[0] >= 224);
    }

    private static PolicyDecision EvaluateCore(ToolCall call, ToolPolicy policy, int callNumber)
    {
        if (call is null || policy is null)
        {
            return PolicyDecision.Deny("no tool call or no policy");
        }

        // Claude Code returns --json-schema answers through this tool. It only carries the
        // final answer, touches no files, and must work even at the call limit so a run can end.
        if (string.Equals(call.ToolName, StructuredOutputTool, StringComparison.Ordinal))
        {
            return PolicyDecision.Allow("final structured answer");
        }

        var tool = call.ToolName ?? string.Empty;
        if (!IsKnownTool(tool))
        {
            return PolicyDecision.Deny($"no policy for tool {tool}");
        }

        if (callNumber > policy.MaxToolCalls)
        {
            return PolicyDecision.Deny($"hard ceiling of {policy.MaxToolCalls} tool calls in one run reached (the run made too many calls in total). Give your final answer now.");
        }

        // An entry "mcp__<server>" allows every tool of that MCP server (a scheduled prompt's picked servers).
        var allowedTool = (policy.AllowedTools ?? []).Contains(tool, StringComparer.Ordinal)
            || (policy.AllowedTools ?? []).Any(a => a.Length > "mcp__".Length && a.StartsWith("mcp__", StringComparison.Ordinal)
                && a.IndexOf("__", "mcp__".Length, StringComparison.Ordinal) < 0
                && tool.StartsWith(a + "__", StringComparison.Ordinal));
        if (!allowedTool)
        {
            return PolicyDecision.Deny($"tool '{tool}' is not allowed for the {policy.Role} role");
        }

        if (string.IsNullOrWhiteSpace(policy.WorktreeRoot) || !Path.IsPathFullyQualified(policy.WorktreeRoot))
        {
            return PolicyDecision.Deny("the policy has no absolute worktree root");
        }

        if (tool is "WebFetch" or "WebSearch")
        {
            return EvaluateWeb(tool, call.ToolInput, policy.WebFetchHosts);
        }

        var input = call.ToolInput;
        var hasObject = input.ValueKind == JsonValueKind.Object;

        // Before anything looks at a path: a path on a network share would be contacted by looking at it.
        if (hasObject && NamesNetworkShare(tool, input))
        {
            return PolicyDecision.Deny(PathWalk.Network);
        }

        // The workspace home folder is outside every repository and is never written by an agent. This comes before
        // the extra folders, so a folder that is or contains it cannot open it for writing.
        if (hasObject && WriteTools.Contains(tool))
        {
            foreach (var field in PathFields)
            {
                if (input.TryGetProperty(field, out var homeValue) && homeValue.ValueKind == JsonValueKind.String
                    && IsInsideWorkspaceHome(homeValue.GetString()!, policy))
                {
                    return PolicyDecision.Deny($"{field} '{homeValue.GetString()}' is in the workspace home folder, which agents cannot write");
                }
            }
        }

        // A project's own .mcp.json in its workspace folder (ADR 0280) is neither read nor written by an agent, with any tool, whatever the
        // extra folders, the read-only folders or the role say. It is judged by the text of the path and by the real workspace folder.
        if (hasObject && ProjectMcpFileProblem(tool, input, policy) is { } mcpFileProblem)
        {
            return PolicyDecision.Deny(mcpFileProblem);
        }

        // The mcp.json of other runs, in a folder of run folders this run may read.
        if (hasObject && RunConfigGuard.Problem(tool, input, policy) is { } runConfigProblem)
        {
            return PolicyDecision.Deny(runConfigProblem);
        }

        // The person's knowledge folder (kb.folder, ADR 0274) is read only for agents, whatever the extra folders say.
        if (hasObject && WriteTools.Contains(tool) && !string.IsNullOrWhiteSpace(policy.KnowledgeFolder))
        {
            foreach (var field in PathFields)
            {
                if (input.TryGetProperty(field, out var folderValue) && folderValue.ValueKind == JsonValueKind.String
                    && IsInsideKnowledgeFolder(folderValue.GetString()!, policy))
                {
                    return PolicyDecision.Deny($"{field} '{folderValue.GetString()}' is in the project's knowledge folder, which agents only read (rule: knowledge-folder)");
                }
            }
        }

        if (hasObject && policy.HiddenFiles is { Count: > 0 } hidden)
        {
            foreach (var field in PathFields)
            {
                if (input.TryGetProperty(field, out var hiddenValue) && hiddenValue.ValueKind == JsonValueKind.String
                    && NamesHiddenFile(hiddenValue.GetString()!, hidden, policy, tool is "Grep" or "Glob"))
                {
                    return PolicyDecision.Deny($"{field} '{hiddenValue.GetString()}' is the run's MCP config, which can hold credentials and agents cannot read (rule: hidden-file)");
                }
            }

            foreach (var patternField in new[] { "glob", "pattern" })
            {
                if (input.TryGetProperty(patternField, out var p) && p.ValueKind == JsonValueKind.String
                    && NamesHiddenFile(p.GetString()!, hidden, policy, false))
                {
                    return PolicyDecision.Deny($"{patternField} names the run's MCP config, which agents cannot read (rule: hidden-file)");
                }
            }
        }

        if (tool == "Read" && hasObject && IsReadableFile(input, policy.ReadableFiles))
        {
            return PolicyDecision.Allow("Read of an image of the work item");
        }

        // Every path argument, whatever the tool, must stay inside the worktree.
        var relativePaths = new Dictionary<string, string>(StringComparer.Ordinal);
        var inExtraFolder = new HashSet<string>(StringComparer.Ordinal);
        var inReadOnlyFolder = new HashSet<string>(StringComparer.Ordinal);
        if (hasObject)
        {
            foreach (var field in PathFields)
            {
                if (!input.TryGetProperty(field, out var value) || value.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                if (value.ValueKind != JsonValueKind.String)
                {
                    return PolicyDecision.Deny($"'{field}' must be a string");
                }

                var raw = value.GetString()!;
                var check = ResolveInsideWorktree(raw, policy.WorktreeRoot);
                if (check.Error is not null && Path.IsPathRooted(raw))
                {
                    // A full path may lie in one of the extra folders of the run (a scheduled prompt's write folders).
                    foreach (var extra in policy.ExtraFolders ?? [])
                    {
                        if (!string.IsNullOrWhiteSpace(extra) && Path.IsPathFullyQualified(extra))
                        {
                            var inside = ResolveInsideWorktree(raw, extra);
                            if (inside.Error is null)
                            {
                                check = inside;
                                inExtraFolder.Add(field);
                                break;
                            }
                        }
                    }
                }

                if (check.Error is not null && Path.IsPathRooted(raw))
                {
                    // A full path may lie in a read-only folder (the run folders of the scheduled run's own project).
                    var readOnlyFolders = (policy.ReadOnlyFolders ?? []).ToList();
                    if (SessionToolResultsFolder(call) is { } toolResults)
                    {
                        readOnlyFolders.Add(toolResults);
                    }

                    foreach (var folder in readOnlyFolders)
                    {
                        if (!string.IsNullOrWhiteSpace(folder) && Path.IsPathFullyQualified(folder))
                        {
                            var inside = ResolveInsideWorktree(raw, folder);
                            if (inside.Error is null)
                            {
                                check = inside;
                                inReadOnlyFolder.Add(field);
                                break;
                            }
                        }
                    }
                }

                if (check.Error is not null)
                {
                    return PolicyDecision.Deny($"{field} '{raw}': {check.Error}");
                }

                relativePaths[field] = check.Relative!;
            }
        }

        if (WriteTools.Contains(tool))
        {
            var field = tool == "NotebookEdit" ? "notebook_path" : "file_path";
            if (!relativePaths.TryGetValue(field, out var relative) || relative.Length == 0)
            {
                return PolicyDecision.Deny($"{tool} needs a '{field}' that names a file");
            }

            if (inReadOnlyFolder.Contains(field))
            {
                return PolicyDecision.Deny($"'{relative}' is in a read-only folder and cannot be written");
            }

            if (inExtraFolder.Contains(field))
            {
                // An extra folder can hold another project's repository (ADR 0337).
                if (GlobMatcher.IsMatch(relative, ["**/" + Mcp.ProjectMcpFiles.FileName]))
                {
                    return PolicyDecision.Deny($"'{relative}' is protected and cannot be written");
                }

                return PolicyDecision.Allow($"{tool} on '{relative}' is inside an extra write folder");
            }

            if (GlobMatcher.IsMatch(relative, policy.ProtectedPaths ?? []))
            {
                return PolicyDecision.Deny($"'{relative}' is protected and cannot be written");
            }

            if (!GlobMatcher.IsMatch(relative, policy.WritablePaths ?? []))
            {
                return PolicyDecision.Deny($"'{relative}' is outside the writable paths");
            }

            return PolicyDecision.Allow($"{tool} on '{relative}' is inside the writable paths");
        }

        // Secret files of the worktree (.env, appsettings.*.json) are not read, whatever the role may read otherwise.
        if (tool is "Read" or "Grep" && hasObject)
        {
            foreach (var (field, relative) in relativePaths)
            {
                if (SecretFiles.ReadProblem(relative, policy.SecretFilesReadable) is { } problem)
                {
                    return PolicyDecision.Deny($"{field} {problem}");
                }
            }

            if (tool == "Grep" && input.TryGetProperty("glob", out var grepGlob) && grepGlob.ValueKind == JsonValueKind.String
                && SecretFiles.ReadProblem(grepGlob.GetString()!, policy.SecretFilesReadable) is { } globProblem)
            {
                return PolicyDecision.Deny($"glob {globProblem}");
            }
        }

        if (tool == "Glob" && hasObject && input.TryGetProperty("pattern", out var pattern))
        {
            if (pattern.ValueKind != JsonValueKind.String)
            {
                return PolicyDecision.Deny("'pattern' must be a string");
            }

            var text = pattern.GetString()!.Replace('\\', '/');
            if (text.StartsWith('/') || text.Contains(':', StringComparison.Ordinal) || text.Split('/').Contains(".."))
            {
                return PolicyDecision.Deny($"glob pattern '{pattern.GetString()}' may reach outside the worktree");
            }

            if (NotAsWritten(pattern.GetString()!) is { } changed)
            {
                return PolicyDecision.Deny($"glob pattern '{pattern.GetString()}' {changed}");
            }
        }

        if (tool == "Bash")
        {
            return EvaluateBash(input, policy);
        }

        return relativePaths.Count > 0
            ? PolicyDecision.Allow($"{tool} inside the worktree")
            : PolicyDecision.Allow($"{tool} is allowed for the {policy.Role} role");
    }

    /// <summary>
    /// The folder where Claude Code saves the large tool output of the current session:
    /// <c>&lt;config&gt;/projects/&lt;slug&gt;/&lt;session id&gt;/tool-results</c>, worked out from the hook input's transcript path
    /// (<c>&lt;config&gt;/projects/&lt;slug&gt;/&lt;session id&gt;.jsonl</c>). Null when there is no transcript path, it has another shape,
    /// or a given session id does not match its file name. Only the file tools may read it (ADR 0221).
    /// </summary>
    internal static string? SessionToolResultsFolder(ToolCall call)
    {
        var transcript = call.TranscriptPath;
        if (string.IsNullOrWhiteSpace(transcript) || transcript.Contains('\0') || !Path.IsPathFullyQualified(transcript))
        {
            return null;
        }

        var full = Path.GetFullPath(transcript);
        if (!string.Equals(Path.GetExtension(full), ".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var session = Path.GetFileNameWithoutExtension(full);
        if (session.Length == 0 || session.StartsWith('.')
            || (!string.IsNullOrWhiteSpace(call.SessionId) && !string.Equals(call.SessionId, session, StringComparison.Ordinal)))
        {
            return null;
        }

        var slugFolder = Path.GetDirectoryName(full);
        var projects = slugFolder is null ? null : Path.GetDirectoryName(slugFolder);
        if (slugFolder is null || projects is null
            || !string.Equals(Path.GetFileName(projects), "projects", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return Path.Combine(slugFolder, session, "tool-results");
    }

    /// <summary>True when a path field, or the glob of Grep or the pattern of Glob, names a network share by its text.</summary>
    private static bool NamesNetworkShare(string tool, JsonElement input)
    {
        IEnumerable<string> fields = tool == "Grep" ? [.. PathFields, "glob"] : tool == "Glob" ? [.. PathFields, "pattern"] : PathFields;
        return fields.Any(f => input.TryGetProperty(f, out var v) && v.ValueKind == JsonValueKind.String && PathWalk.IsForeignShare(PolicyPath.Expanded(v.GetString()!)));
    }

    private const string ProjectMcpFileRule = "is a project's own .mcp.json in the workspace, which can hold the command and the credentials of a local server and agents can neither read nor write (rule: project-mcp-file)";

    /// <summary>The reason to deny a file tool call that names a project's own <c>.mcp.json</c> (ADR 0280), or null.</summary>
    private static string? ProjectMcpFileProblem(string tool, JsonElement input, ToolPolicy policy)
    {
        var projects = policy.WorkspaceProjectsFolder;
        var search = tool is "Grep" or "Glob";
        foreach (var field in PathFields)
        {
            if (input.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var raw = value.GetString()!;
                if (ProjectMcpFileGuard.NamesFile(raw, policy.WorktreeRoot, projects) || (search && ProjectMcpFileGuard.ReachesFile(raw, policy.WorktreeRoot, projects, searchTool: true)))
                {
                    return $"{field} '{raw}' {ProjectMcpFileRule}";
                }
            }
        }

        // A search without a path walks the worktree, which can hold the workspace.
        var from = input.TryGetProperty("path", out var given) && given.ValueKind == JsonValueKind.String && given.GetString() is { Length: > 0 } folder ? folder : null;
        if (search && from is null && ProjectMcpFileGuard.ReachesFile(policy.WorktreeRoot, policy.WorktreeRoot, projects, searchTool: true))
        {
            return $"the worktree {ProjectMcpFileRule}";
        }

        // Grep's glob and Glob's pattern are paths with wildcards; Grep's pattern is text to find and is not a path.
        foreach (var textField in tool == "Grep" ? new[] { "glob" } : tool == "Glob" ? ["pattern"] : Array.Empty<string>())
        {
            if (input.TryGetProperty(textField, out var text) && text.ValueKind == JsonValueKind.String
                && (ProjectMcpFileGuard.TextNamesFile(text.GetString()!, Path.GetFullPath(from ?? ".", policy.WorktreeRoot), projects)
                    || ProjectMcpFileGuard.NamesFile(text.GetString()!, policy.WorktreeRoot, projects)))
            {
                return $"{textField} '{text.GetString()}' reaches a project's own .mcp.json in the workspace, which agents can neither read nor write (rule: project-mcp-file)";
            }
        }

        if (tool == "Bash" && input.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String
            && ProjectMcpFileGuard.ShellNamesFile(command.GetString()!, policy.WorktreeRoot, projects))
        {
            return "the command names a project's own .mcp.json in the workspace, which agents can neither read nor write (rule: project-mcp-file)";
        }

        return null;
    }

    /// <summary>The default workspace home folder, the one the agents read: <see cref="Knowledge.HomeKnowledge.Folder"/>.</summary>
    public static string DefaultWorkspaceHomeFolder() => Knowledge.HomeKnowledge.Folder;

    /// <summary>
    /// True when <paramref name="raw"/> (a path or a shell token, with <c>~</c>, relative parts and <c>..</c>) resolves to the
    /// workspace home folder or something inside it. A sibling such as <c>home2</c> does not match. Case is ignored on Windows and macOS.
    /// </summary>
    private static bool IsInsideWorkspaceHome(string raw, ToolPolicy policy) =>
        IsInsideFolder(raw, string.IsNullOrWhiteSpace(policy.WorkspaceHomeFolder) ? DefaultWorkspaceHomeFolder() : policy.WorkspaceHomeFolder, policy);

    /// <summary>True when <paramref name="raw"/> resolves to the person's knowledge folder (<c>kb.folder</c>) or inside it. False when none is set.</summary>
    private static bool IsInsideKnowledgeFolder(string raw, ToolPolicy policy) =>
        !string.IsNullOrWhiteSpace(policy.KnowledgeFolder) && IsInsideFolder(raw, policy.KnowledgeFolder, policy);

    private static bool IsInsideFolder(string raw, string? home, ToolPolicy policy)
    {
        if (string.IsNullOrWhiteSpace(home) || !Path.IsPathFullyQualified(home) || string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var path = raw.Trim().Trim('"', '\'');
        if (path == "~" || path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.Length > 2 ? path[2..] : string.Empty);
        }

        string full;
        try
        {
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, Path.GetFullPath(policy.WorktreeRoot)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home));
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return full.Equals(root, comparison) || full.StartsWith(root + Path.DirectorySeparatorChar, comparison);
    }

    /// <summary>True when a token of a shell command (or the value after '=' in it) points into the workspace home folder.</summary>
    /// <summary>
    /// True when <paramref name="raw"/> names one of the hidden files: the same path, or, when <paramref name="orFolder"/>, the folder
    /// that holds it; or a glob or text whose last segment is a hidden file's name inside that folder's text.
    /// </summary>
    private static bool NamesHiddenFile(string raw, IReadOnlyList<string> hidden, ToolPolicy policy, bool orFolder)
    {
        var text = raw.Trim().Trim('"', '\'').Replace('\\', '/');
        if (text.Length == 0)
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var file in hidden)
        {
            if (string.IsNullOrWhiteSpace(file) || !Path.IsPathFullyQualified(file))
            {
                continue;
            }

            var full = Path.GetFullPath(file).Replace('\\', '/');
            var folder = full[..full.LastIndexOf('/')];
            if (text.Contains(full, comparison))
            {
                return true;
            }

            try
            {
                var resolved = Path.TrimEndingDirectorySeparator(Path.GetFullPath(text, Path.GetFullPath(policy.WorktreeRoot))).Replace('\\', '/');
                if (resolved.Equals(full, comparison) || (orFolder && resolved.Equals(folder, comparison)))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Not a path: the text check above is all there is.
            }
        }

        return false;
    }

    private static bool ShellTouchesWorkspaceHome(string command, ToolPolicy policy) => ShellTouches(command, token => IsInsideWorkspaceHome(token, policy));

    private static bool ShellTouches(string command, Func<string, bool> inside, bool gluedRedirects = false)
    {
        foreach (var token in command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (inside(token))
            {
                return true;
            }

            var eq = token.IndexOf('=');
            if (eq >= 0 && inside(token[(eq + 1)..]))
            {
                return true;
            }

            // A redirect glued to its target, such as >C:\notes\x.md or 2>/notes/x.md.
            var redirect = token.TrimStart('0', '1', '2', '&');
            if (gluedRedirects && redirect.StartsWith('>') && inside(redirect.TrimStart('>')))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// True when the call names exactly one of the listed files: a full path that resolves to the same file, with no
    /// other path field, and the file is not a link. A folder, a neighbour file or a relative path does not match.
    /// </summary>
    private static bool IsReadableFile(JsonElement input, IReadOnlyList<string>? readable)
    {
        if (readable is not { Count: > 0 }
            || !input.TryGetProperty("file_path", out var value) || value.ValueKind != JsonValueKind.String
            || PathFields.Any(f => f != "file_path" && input.TryGetProperty(f, out _)))
        {
            return false;
        }

        var raw = value.GetString()!;
        if (raw.Contains('\0') || raw.Replace('\\', '/').StartsWith("//", StringComparison.Ordinal) || !Path.IsPathFullyQualified(raw))
        {
            return false;
        }

        var full = Path.GetFullPath(raw);
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return readable.Any(file => Path.IsPathFullyQualified(file) && full.Equals(Path.GetFullPath(file), comparison))
            && new FileInfo(full).LinkTarget is null;
    }

    /// <summary>
    /// True when <paramref name="command"/> runs the whole test suite: the configured test command exactly, or a
    /// <c>dotnet test</c> without <c>--filter</c>.
    /// </summary>
    public static bool IsWholeTestSuite(string command, string suite)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(suite);
        command = command.Trim();
        if (command.Equals(suite.Trim(), StringComparison.Ordinal))
        {
            return true;
        }

        var tokens = command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return tokens is ["dotnet", "test", ..]
            && !tokens.Any(t => t == "--filter" || t.StartsWith("--filter=", StringComparison.Ordinal) || t.StartsWith("--filter:", StringComparison.Ordinal));
    }

    // The "contains" operator of a dotnet test filter (Name~x, Name!~x). A shell expands '~' only at the start of a word or
    // after '=' or ':', so one that follows a name inside the --filter value is plain text.
    private static readonly Regex FilterContains = new(@"(?<=(?:^|\s)--filter(?:\s+|=)[^\s]*[A-Za-z0-9_.!])~", RegexOptions.CultureInvariant);

    private static readonly Regex EnvironmentText = new(
        @"(?:^|[\s(])\$?env:|\$env\b|\$\{?env\b|ANTHROPIC_|/proc/[^\s]*/environ|\[(?:system\.)?environment\]|GetEnvironmentVariable",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>
    /// True when a shell command lists or prints the environment: <c>env</c>, <c>printenv</c>, <c>set</c>, a variable
    /// reference such as <c>echo $ANTHROPIC_API_KEY</c>, the PowerShell <c>env:</c> drive, or <c>/proc/self/environ</c>.
    /// It looks at the first word of every part of a line (split at ; | &amp; and newlines) and at the whole text.
    /// </summary>
    public static bool ReadsEnvironment(string command)
    {
        if (EnvironmentText.IsMatch(command))
        {
            return true;
        }

        foreach (var part in command.Split([';', '|', '&', '\n', '\r', '(', '`'], StringSplitOptions.RemoveEmptyEntries))
        {
            var words = part.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0)
            {
                continue;
            }

            var program = Path.GetFileName(words[0].Trim('"', '\'')).ToLowerInvariant();
            if (program.EndsWith(".exe", StringComparison.Ordinal))
            {
                program = program[..^4];
            }

            // "echo", "cat", "ls" and the like only read the environment when they name a variable or a path of it;
            // those are caught by the text check above. "env", "printenv" and "set" always do.
            if (program is "env" or "printenv" or "set" or "export" or "declare" or "typeset" or "compgen" or "setenv")
            {
                return true;
            }
        }

        return false;
    }

    private static PolicyDecision EvaluateBash(JsonElement input, ToolPolicy policy)
    {
        var allowed = policy.AllowedCommands ?? [];
        var configured = (policy.ConfiguredCommands ?? [])
            .Select(c => c?.Trim())
            .Where(c => !string.IsNullOrEmpty(c))
            .Select(c => c!)
            .ToList();
        if (allowed.Count == 0 && configured.Count == 0)
        {
            return PolicyDecision.Deny($"no shell commands are allowed for the {policy.Role} role (rule: no-shell-commands)");
        }

        if (input.ValueKind != JsonValueKind.Object
            || !input.TryGetProperty("command", out var commandValue)
            || commandValue.ValueKind != JsonValueKind.String)
        {
            return PolicyDecision.Deny("Bash needs a 'command' string");
        }

        var command = commandValue.GetString()!.Trim();
        if (command.Length == 0)
        {
            return PolicyDecision.Deny("empty shell command");
        }

        if (policy.DenyEnvironmentReads && ReadsEnvironment(command))
        {
            return PolicyDecision.Deny("the command reads the environment, which can hold a key; agents cannot list or print environment variables (rule: environment-read)");
        }

        if (policy.HiddenFiles is { Count: > 0 } hiddenFiles
            && command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Any(t => NamesHiddenFile(t, hiddenFiles, policy, true)))
        {
            return PolicyDecision.Deny("the command names the run's MCP config, which can hold credentials and agents cannot read (rule: hidden-file)");
        }

        if (ShellTouchesWorkspaceHome(command, policy))
        {
            return PolicyDecision.Deny("the command names the workspace home folder, which agents cannot write (rule: workspace-home)");
        }

        if (!string.IsNullOrWhiteSpace(policy.KnowledgeFolder) && ShellTouches(command, token => IsInsideKnowledgeFolder(token, policy), gluedRedirects: true))
        {
            return PolicyDecision.Deny("the command names the project's knowledge folder, which agents only read (rule: knowledge-folder)");
        }

        // A background shell keeps Claude Code open after the final answer and wakes the agent again.
        if (input.TryGetProperty("run_in_background", out var background)
            && (background.ValueKind == JsonValueKind.True
                || (background.ValueKind == JsonValueKind.String
                    && string.Equals(background.GetString(), "true", StringComparison.OrdinalIgnoreCase))))
        {
            return PolicyDecision.Deny("run it in the foreground; background shells keep the session open after your answer (rule: background)");
        }

        var filterAllowed = false;
        if (policy.GateOnlyTestCommand?.Trim() is { Length: > 0 } suite)
        {
            if (IsWholeTestSuite(command, suite))
            {
                return PolicyDecision.Deny("the merge gate runs the whole test suite; run only the tests of your change, for example 'dotnet test <project> --filter FullyQualifiedName~<TestClass>' (rule: whole-test-suite)");
            }

            filterAllowed = command.StartsWith("dotnet test ", StringComparison.Ordinal);
        }

        string Unfiltered(string text) => filterAllowed ? FilterContains.Replace(text, "_") : text;

        // The project's own build and test command lines come from its reviewed config, so they are
        // allowed exactly as written. Extra trailing arguments must pass the normal rules.
        foreach (var line in configured)
        {
            if (command.Equals(line, StringComparison.Ordinal))
            {
                return PolicyDecision.Allow("shell command is the configured build or test command");
            }

            if (command.StartsWith(line + " ", StringComparison.Ordinal))
            {
                var extra = command[line.Length..];
                if (ForbiddenTextProblem(Unfiltered(extra)) is null && CheckArguments(extra, ProgramOf(command)) is null)
                {
                    return PolicyDecision.Allow("shell command is the configured build or test command with extra arguments");
                }
            }
        }

        var textProblem = ForbiddenTextProblem(Unfiltered(command));
        if (textProblem is not null)
        {
            return PolicyDecision.Deny($"{textProblem} (rule: forbidden-text)");
        }

        if (command.Equals("git rm", StringComparison.Ordinal) || command.StartsWith("git rm ", StringComparison.Ordinal))
        {
            var removal = EvaluateGitRemove(command["git rm".Length..], policy);
            return removal.Allowed ? removal : PolicyDecision.Deny($"{removal.Reason} (rule: git-rm)");
        }

        foreach (var entry in allowed)
        {
            var prefix = entry?.Trim();
            if (string.IsNullOrEmpty(prefix))
            {
                continue;
            }

            if (command.Equals(prefix, StringComparison.Ordinal)
                || command.StartsWith(prefix + " ", StringComparison.Ordinal))
            {
                var argumentProblem = (prefix.StartsWith("autopilot ", StringComparison.Ordinal) ? AutopilotProjectProblem(prefix, command[prefix.Length..]) : null)
                    ?? CheckArguments(command[prefix.Length..], ProgramOf(command), policy.AllowedUrlHosts, prefix.StartsWith("autopilot task add", StringComparison.Ordinal))
                    ?? (prefix.Equals("git branch", StringComparison.Ordinal) ? GitBranchProblem(command[prefix.Length..]) : null);
                return argumentProblem is null
                    ? PolicyDecision.Allow($"shell command matches allowed '{prefix}'")
                    : PolicyDecision.Deny($"shell command '{command}': {argumentProblem} (rule: forbidden-argument)");
            }
        }

        var entries = allowed.Select(e => e?.Trim()).Where(e => !string.IsNullOrEmpty(e)).ToList();
        var listed = entries.Count == 0 ? "none" : string.Join(", ", entries.Select(e => $"'{e}'"));
        return PolicyDecision.Deny($"shell command '{command}' is not on the allowed list (rule: allowed-commands, no entry matches; allowed entries of the {policy.Role} role: {listed})");
    }

    /// <summary>
    /// An allowed <c>autopilot ...</c> line already carries its own <c>--project &lt;key&gt;</c>; any further <c>--project</c>
    /// (also <c>--project=x</c>) after it is refused, so the project stays the one in the allowed line.
    /// </summary>
    private static string? AutopilotProjectProblem(string prefix, string rest)
    {
        // An allowed line may also fix a label option ("--label process-improvement", "--require-label process-improvement"):
        // the option is part of the prefix, so it cannot be dropped, and it cannot be given again (a second value would add
        // a label or, for a single-value option, replace the fixed one).
        var fixedOptions = prefix.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t is "--label" or "--require-label").ToList();
        foreach (var token in rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var option in fixedOptions)
            {
                if (token.Equals(option, StringComparison.OrdinalIgnoreCase) || token.StartsWith(option + "=", StringComparison.OrdinalIgnoreCase))
                {
                    return $"'{option}' is fixed by the allowed command and cannot be given again";
                }
            }

            if (token.Equals("--project", StringComparison.OrdinalIgnoreCase) || token.StartsWith("--project=", StringComparison.OrdinalIgnoreCase))
            {
                return "the project of an autopilot command is fixed; '--project' cannot be given again";
            }

            if (token.Equals("--workspace", StringComparison.OrdinalIgnoreCase) || token.StartsWith("--workspace=", StringComparison.OrdinalIgnoreCase))
            {
                return "the workspace of an autopilot command is fixed; '--workspace' cannot be given";
            }
        }

        return null;
    }

    // The only options of "git rm" a role may pass. -r, -f, --cached and the rest are refused.
    private static readonly string[] GitRemoveOptions = ["-q", "--quiet", "--"];

    /// <summary>
    /// <c>git rm</c> of single files, for a role that may write them: every path must pass the checks of the Write tool (inside
    /// the worktree, not protected, inside the writable paths). Removing a file is the same right as overwriting it, and without
    /// it a run loops when a reviewer asks to delete a leftover file.
    /// </summary>
    private static PolicyDecision EvaluateGitRemove(string arguments, ToolPolicy policy)
    {
        if (policy.WritablePaths is not { Count: > 0 } || !policy.AllowedTools.Any(WriteTools.Contains))
        {
            return PolicyDecision.Deny($"the {policy.Role} role cannot change files, so it cannot git rm");
        }

        var paths = new List<string>();
        foreach (var token in arguments.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.StartsWith('-'))
            {
                if (!GitRemoveOptions.Contains(token, StringComparer.Ordinal))
                {
                    return PolicyDecision.Deny($"git rm option '{token}' is not allowed; only git rm [-q] [--] <file>... is");
                }

                continue;
            }

            if (token.IndexOfAny(['*', '?', '[']) >= 0)
            {
                return PolicyDecision.Deny($"git rm '{token}' is a pattern; name each file");
            }

            var problem = CheckArguments(" " + token, "git");
            if (problem is not null)
            {
                return PolicyDecision.Deny($"git rm: {problem}");
            }

            var check = ResolveInsideWorktree(token, policy.WorktreeRoot);
            if (check.Error is not null)
            {
                return PolicyDecision.Deny($"git rm '{token}': {check.Error}");
            }

            var relative = check.Relative!;
            if (relative.Length == 0 || Directory.Exists(Path.Combine(policy.WorktreeRoot, relative)))
            {
                return PolicyDecision.Deny($"git rm '{token}' needs files, not a folder");
            }

            if (GlobMatcher.IsMatch(relative, policy.ProtectedPaths ?? []))
            {
                return PolicyDecision.Deny($"'{relative}' is protected and cannot be removed");
            }

            if (!GlobMatcher.IsMatch(relative, policy.WritablePaths))
            {
                return PolicyDecision.Deny($"'{relative}' is outside the writable paths");
            }

            paths.Add(relative);
        }

        return paths.Count == 0
            ? PolicyDecision.Deny("git rm needs files: git rm [-q] [--] <file>...")
            : PolicyDecision.Allow($"git rm of {string.Join(", ", paths)}, inside the writable paths");
    }

    /// <summary>
    /// Why the shell text is refused (chaining, redirection, variables, quotes, escapes, braces, brackets, newlines, other
    /// control characters and any blank other than a space or a tab), or null.
    /// </summary>
    private static string? ForbiddenTextProblem(string command)
    {
        foreach (var forbidden in ForbiddenShellText)
        {
            if (command.Contains(forbidden, StringComparison.Ordinal))
            {
                var shown = forbidden switch
                {
                    "\n" => "a newline",
                    "\r" => "a carriage return",
                    _ => $"'{forbidden}'",
                };
                return $"shell command contains {shown}; chaining, redirection, substitution, variables, quotes, escapes, braces and brackets are not allowed";
            }
        }

        // Bash splits words on spaces and tabs only, so any other blank or control character would make the hook's words
        // differ from the ones the program gets.
        foreach (var c in command)
        {
            if (c != ' ' && c != '\t' && (char.IsControl(c) || char.IsWhiteSpace(c)))
            {
                return $"shell command contains the character U+{(int)c:X4}; only spaces and tabs may separate words";
            }
        }

        return null;
    }

    public static bool IsKnownTool(string tool) =>
        (tool.StartsWith("mcp__", StringComparison.Ordinal) && tool.Length > "mcp__".Length)
        || KnownTools.Contains(tool, StringComparer.Ordinal);

    /// <summary>
    /// Long options ("--output") match the exact token, "--output=value" and an abbreviation of at least one letter that
    /// git or another parser could expand ("--outp", "--outp=value"), so "--configuration" is still not mistaken for
    /// "--config". Short options ("-o") and options ending in ':' ("-p:") also match with an attached value ("-obin", "-p:X=1").
    /// </summary>
    private static bool IsForbiddenOption(string token, string option)
    {
        if (token.Equals(option, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var isLong = option.StartsWith("--", StringComparison.Ordinal);
        if (!isLong)
        {
            return token.StartsWith(option, StringComparison.OrdinalIgnoreCase);
        }

        var eq = token.IndexOf('=');
        var name = eq < 0 ? token : token[..eq];
        return name.Length > 2 && name.StartsWith("--", StringComparison.Ordinal) && option.StartsWith(name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Null when <paramref name="token"/> is not an http or https URL (the colon rule then applies). Otherwise "" when its host is
    /// in <paramref name="hosts"/> and the URL has no user info, or the reason it is refused (ADR 0220).
    /// </summary>
    private static string? UrlProblem(string token, IReadOnlyList<string>? hosts)
    {
        if (!token.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !token.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (token.Contains('\\', StringComparison.Ordinal)
            || !Uri.TryCreate(token, UriKind.Absolute, out var uri)
            || uri.UserInfo.Length > 0
            || uri.Host.Length == 0)
        {
            return $"argument '{token}' is not a plain http or https URL (no user info, no backslash)";
        }

        if (hosts is not null && hosts.Any(h => string.Equals(h?.Trim(), uri.Host, StringComparison.OrdinalIgnoreCase)))
        {
            return "";
        }

        return $"argument '{token}' is a URL whose host '{uri.Host}' is not in the allowedUrlHosts setting";
    }

    /// <summary>
    /// The dotnet CLI's names for an MSBuild property given as its own word (<c>dotnet build -p Name=value</c>): the
    /// separate-word form of the refused <c>-p:</c>. Compared without case, also with an attached <c>=value</c>.
    /// </summary>
    private static readonly string[] DotnetPropertyOptions = ["-p", "--p", "-property", "-rp", "--rp", "-restoreproperty", "--restoreproperty"];

    /// <summary>The program a command line starts with (its first word), for the rules that hold for one program only.</summary>
    private static string ProgramOf(string command) =>
        command.TrimStart().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries) is [var first, ..] ? first : string.Empty;

    /// <summary>
    /// Checks the arguments after the allowed prefix (the prefix itself comes from the project's own config). Tokens are
    /// split on spaces and tabs, as bash splits them; quotes, escapes, braces and brackets are already denied, so a token is
    /// the word the program gets, except for a <c>*</c> or <c>?</c> glob (see <see cref="GlobProblem"/>).
    /// Returns null when every token is fine.
    /// </summary>
    private static string? CheckArguments(string arguments, string program, IReadOnlyList<string>? urlHosts = null, bool titleColons = false)
    {
        var dotnet = program.Equals("dotnet", StringComparison.OrdinalIgnoreCase);
        foreach (var token in arguments.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var prefix = ForbiddenArgumentPrefixes.FirstOrDefault(p => IsForbiddenOption(token, p));
            if (prefix is not null)
            {
                return $"argument '{token}' is not allowed ('{prefix}' options can write, run or read outside the worktree)";
            }

            if (dotnet)
            {
                var eq = token.IndexOf('=');
                var name = eq < 0 ? token : token[..eq];
                if (DotnetPropertyOptions.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    return $"argument '{token}' is not allowed (it sets an MSBuild property, like '-p:')";
                }
            }

            // A response file: dotnet and MSBuild read more arguments from it, which this check never sees.
            if (token.StartsWith('@'))
            {
                return $"argument '{token}' is not allowed (a word that starts with '@' reads arguments from a file)";
            }

            // Bash drops a word that starts with '#' and everything after it.
            if (token.StartsWith('#'))
            {
                return $"argument '{token}' starts a shell comment";
            }

            if (token.Contains("..", StringComparison.Ordinal))
            {
                return $"argument '{token}' contains '..'";
            }

            var url = UrlProblem(token, urlHosts);
            if (url is not null)
            {
                if (url.Length > 0)
                {
                    return url;
                }

                continue;
            }

            // A title word of "autopilot task add" such as "area:" ends in a colon; a drive path has more after it.
            var titleWord = titleColons && token.Length > 1 && token[^1] == ':' && token.IndexOf(':') == token.Length - 1
                && token.IndexOfAny(['/', '\\']) < 0 && !Path.IsPathRooted(token);
            if (!titleWord && token.Contains(':', StringComparison.Ordinal))
            {
                return $"argument '{token}' contains ':'";
            }

            if (GlobProblem(token) is { } glob)
            {
                return glob;
            }

            // Covers "/x", "\x" and "\\server\share", also as a value after '=' or ',' ("OutDir=/x",
            // "--results-directory=/x", "A=1,B=/x"); drive paths already failed on ':'.
            foreach (var part in token.Split(['=', ',']))
            {
                if (part.StartsWith('/') || part.StartsWith('\\') || Path.IsPathRooted(part))
                {
                    return part.Length == token.Length
                        ? $"argument '{token}' is an absolute path"
                        : $"argument '{token}' carries an absolute path ('{part}')";
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Why a <c>*</c> or <c>?</c> glob in a token is refused, or null. Bash replaces a glob by the names it matches, which the
    /// hook cannot see. A glob is kept only where every match is harmless: the token starts with a letter, a digit or '_'
    /// (so no match can be an option or an absolute path), and no part of it that holds a glob starts with '.' (in older bash
    /// <c>.*</c> also matches <c>..</c>, the parent folder).
    /// </summary>
    private static string? GlobProblem(string token)
    {
        if (token.IndexOfAny(['*', '?']) < 0)
        {
            return null;
        }

        if (!(char.IsAsciiLetterOrDigit(token[0]) || token[0] == '_'))
        {
            return $"argument '{token}' is a pattern that does not start with a letter or a digit; the shell could expand it to an option or a path outside the worktree";
        }

        foreach (var segment in token.Split('/'))
        {
            if (segment.StartsWith('.') && segment.IndexOfAny(['*', '?']) >= 0)
            {
                return $"argument '{token}' has a pattern that starts with '.'; the shell could expand it to '..'";
            }
        }

        return null;
    }

    private readonly record struct PathCheck(string? Relative, string? Error);

    /// <summary>
    /// Why a path or pattern may name another place for the tool than it does as text, or null: a tool can expand a leading <c>~</c> to
    /// the home folder and drop white space (or a byte order mark) around the text before it opens the path.
    /// </summary>
    private static string? NotAsWritten(string text)
    {
        if (text.Length > 0 && (IsDropped(text[0]) || IsDropped(text[^1])))
        {
            return "starts or ends with white space";
        }

        return text.StartsWith('~') ? "starts with '~', which can mean the home folder; write ./ before a file of that name" : null;

        static bool IsDropped(char c) => char.IsWhiteSpace(c) || c == '\uFEFF';
    }

    private static PathCheck ResolveInsideWorktree(string rawPath, string worktreeRoot)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return new(null, "empty path");
        }

        if (rawPath.Contains('\0'))
        {
            return new(null, "path contains a null character");
        }

        if (NotAsWritten(rawPath) is { } changed)
        {
            return new(null, changed);
        }

        var path = rawPath.Replace('\\', '/');

        if (path.StartsWith("//", StringComparison.Ordinal))
        {
            return new(null, "network and device paths are not allowed");
        }

        var hasDrive = path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';
        if (hasDrive)
        {
            if (!OperatingSystem.IsWindows())
            {
                return new(null, "drive paths are not allowed");
            }

            if (path.Length == 2 || path[2] != '/')
            {
                return new(null, "drive-relative paths are not allowed");
            }
        }

        // Any other colon (for example an NTFS alternate data stream) is refused.
        if (path.IndexOf(':', hasDrive ? 2 : 0) >= 0)
        {
            return new(null, "path contains ':'");
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktreeRoot));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, root));
        var comparison = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var inside = full.Equals(root, comparison)
                     || full.StartsWith(root + Path.DirectorySeparatorChar, comparison);
        if (!inside)
        {
            return new(null, "outside the worktree");
        }

        var relative = GlobMatcher.Normalize(Path.GetRelativePath(root, full));
        if (relative == ".")
        {
            relative = string.Empty;
        }

        var first = relative.Split('/', 2)[0];
        if (first.Equals(".git", StringComparison.OrdinalIgnoreCase))
        {
            return new(null, "access to .git is not allowed");
        }

        var link = FindLink(root, relative);
        if (link is not null)
        {
            return new(null, $"'{link}' is a link (symlink, junction or other reparse point); links are not followed");
        }

        return new(relative, null);
    }

    /// <summary>
    /// Walks every existing segment from the worktree root down to the target and returns the first
    /// one that is a symlink, junction or other reparse point, or null. A link inside the worktree
    /// could point anywhere, so the path check above would not hold for it.
    /// </summary>
    private static string? FindLink(string root, string relative)
    {
        var current = root;
        var shown = string.Empty;
        foreach (var segment in relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            shown = shown.Length == 0 ? segment : shown + "/" + segment;

            var info = new FileInfo(current);
            if (info.LinkTarget is not null)
            {
                return shown;
            }

            if (!info.Exists && !Directory.Exists(current))
            {
                // Nothing exists from here down, so nothing further can be a link.
                return null;
            }

            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
            {
                return shown;
            }
        }

        return null;
    }
}
