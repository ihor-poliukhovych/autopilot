using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Autopilot.ClaudeCode.TestSlots;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Gate;
using Autopilot.Core.Policy;

namespace Autopilot.ClaudeCode;

/// <summary>Paths of the files one run writes to its run directory.</summary>
public sealed record ClaudeRunFiles(
    string RunDirectory,
    string PolicyFile,
    string SettingsFile,
    string McpConfigFile,
    string SystemPromptFile,
    string CounterFile,
    string StdoutFile,
    string StderrFile)
{
    public const string PolicyFileName = "policy.json";
    public const string SettingsFileName = "settings.json";
    public const string McpConfigFileName = "mcp.json";
    public const string SystemPromptFileName = "system-prompt.md";
    public const string CounterFileName = "tool-calls.count";
    public const string StdoutFileName = "claude-stdout.json";
    public const string StderrFileName = "claude-stderr.txt";

    public static ClaudeRunFiles For(string runDirectory)
    {
        string dir = Path.GetFullPath(runDirectory);
        return new ClaudeRunFiles(
            dir,
            Path.Combine(dir, PolicyFileName),
            Path.Combine(dir, SettingsFileName),
            Path.Combine(dir, McpConfigFileName),
            Path.Combine(dir, SystemPromptFileName),
            Path.Combine(dir, CounterFileName),
            Path.Combine(dir, StdoutFileName),
            Path.Combine(dir, StderrFileName));
    }
}

/// <summary>JSON format of policy.json, shared by the runner (writes) and the hook (reads).</summary>
public static class PolicyJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Serialize(ToolPolicy policy) => JsonSerializer.Serialize(policy, Options);

    public static ToolPolicy Deserialize(string json) =>
        JsonSerializer.Deserialize<ToolPolicy>(json, Options)
        ?? throw new InvalidDataException("The policy file is empty.");
}

/// <summary>Builds the content of the files the runner writes before it starts Claude Code.</summary>
public static class ClaudeRunFileWriter
{
    public static ToolPolicy BuildPolicy(AgentRunRequest request, ClaudeRunFiles files, string? workspaceRoot = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(files);

        return new ToolPolicy(
            request.Role,
            Path.GetFullPath(request.WorkingDirectory),
            request.RoleConfig.AllowedTools,
            request.WritablePaths,
            MergeGate.ProtectedPaths.Concat(request.ProtectedPaths ?? []).Distinct(StringComparer.Ordinal).ToList(),
            request.RoleConfig.AllowedCommands,
            request.RoleConfig.MaxToolCalls,
            files.CounterFile,
            request.ConfiguredCommands is { Count: > 0 } configured ? configured : null,
            request.ReadableFiles is { Count: > 0 } readable ? readable : null,
            // Only a role that can change files has a stall check: for a role that reads, 40 reads in a row are its work.
            request.RoleConfig.CanChangeFiles ? request.RoleConfig.StallCalls : 0,
            request.ExtraFolders is { Count: > 0 } extra ? extra : null,
            request.ReadOnlyFolders is { Count: > 0 } readOnly ? readOnly : null,
            request.CommandLimits is { Count: > 0 } limits ? limits : null,
            request.GateOnlyTestCommand,
            request.GuardedTestCommand,
            WorkspaceHomeFolder: null,
            SecretFilesReadable: request.SecretFilesReadable is { Count: > 0 } secrets ? secrets : null,
            DenyEnvironmentReads: request.Runner is RunnerKinds.Api or RunnerKinds.Bedrock or RunnerKinds.Vertex,
            AllowedUrlHosts: request.AllowedUrlHosts is { Count: > 0 } hosts ? hosts : null,
            WebFetchHosts: request.WebFetchHosts,
            HiddenFiles: [Path.GetFullPath(files.McpConfigFile)],
            KnowledgeFolder: string.IsNullOrWhiteSpace(request.KnowledgeFolder) ? null : request.KnowledgeFolder,
            WorkspaceProjectsFolder: new Autopilot.Core.Workspace.Workspace(workspaceRoot ?? Autopilot.Core.Workspace.Workspace.ResolveRoot(null)).ProjectsFolder,
            RunConfigFolders: request.RunConfigFolders is { Count: > 0 } runConfigs ? runConfigs : null,
            TestSlotCommand: request.TestSlotCommand);
    }

    /// <summary>The hook command line: the configured command plus <c>--policy "&lt;file&gt;"</c>.</summary>
    public static string BuildHookCommand(string hookCommand, string policyFile)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hookCommand);

        // Forward slashes work on Windows too and survive both cmd.exe and a POSIX shell.
        string path = policyFile.Replace('\\', '/');
        if (path.Contains('"'))
        {
            throw new ArgumentException("The policy path must not contain a double quote.", nameof(policyFile));
        }

        return $"{hookCommand.Trim()} --policy \"{path}\"";
    }

    /// <summary>
    /// Settings passed with <c>--settings</c>: one PreToolUse hook for every tool. It enforces the tool policy, so it has
    /// <c>onFailure: "block"</c> (Claude Code 2.1.295 or later): a hook that times out, cannot start or exits with a code other
    /// than 0 or 2 then blocks the call instead of letting it through (ADR 0299). A hook that only records something must not get
    /// this field, so a failure of it never stops a run. With <paramref name="postHookCommandLine"/> there is such a hook after every
    /// shell command, whether it worked or not: it records that the command ended (ADR 0343).
    /// </summary>
    public static string BuildSettingsJson(string hookCommandLine, int hookTimeoutSeconds, string? postHookCommandLine = null)
    {
        var hooks = new JsonObject
        {
            ["PreToolUse"] = HookEntry("*", hookCommandLine, hookTimeoutSeconds, blocks: true),
        };
        if (postHookCommandLine is not null)
        {
            hooks["PostToolUse"] = HookEntry("Bash", postHookCommandLine, PostHookTimeoutSeconds, blocks: false);
            hooks["PostToolUseFailure"] = HookEntry("Bash", postHookCommandLine, PostHookTimeoutSeconds, blocks: false);
        }

        var settings = new JsonObject { ["hooks"] = hooks };
        return settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private const int PostHookTimeoutSeconds = 60;

    private static JsonArray HookEntry(string matcher, string commandLine, int timeoutSeconds, bool blocks)
    {
        var hook = new JsonObject { ["type"] = "command", ["command"] = commandLine, ["timeout"] = timeoutSeconds };
        if (blocks)
        {
            hook["onFailure"] = "block";
        }

        return [new JsonObject { ["matcher"] = matcher, ["hooks"] = new JsonArray { hook } }];
    }

    public static string EmptyMcpConfigJson => "{\n  \"mcpServers\": {}\n}";

    /// <summary>
    /// The run's mcp.json: <c>{"mcpServers": {"&lt;name&gt;": {"type": "stdio", "command": ..., "args": [...]}}}</c>.
    /// A server whose <c>.mcp.json</c> entry has an <c>env</c> block gets it here, with <c>${VAR}</c> and <c>${VAR:-default}</c> expanded
    /// from <paramref name="getEnvironment"/> (Autopilot's own environment, ADR 0245); one without gets no <c>env</c> key and inherits
    /// Claude Code's already filtered environment. The file is deleted when the run ends and the agent's policy hides it.
    /// </summary>
    public static string BuildMcpConfigJson(IReadOnlyDictionary<string, McpServerSpec>? servers, Func<string, string?>? getEnvironment = null)
    {
        getEnvironment ??= Environment.GetEnvironmentVariable;
        if (servers is null || servers.Count == 0)
        {
            return EmptyMcpConfigJson;
        }

        var entries = new JsonObject();
        foreach (var (name, server) in servers.OrderBy(s => s.Key, StringComparer.Ordinal))
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            ArgumentException.ThrowIfNullOrWhiteSpace(server.Command);
            var args = new JsonArray();
            foreach (var arg in server.Args)
            {
                args.Add(arg);
            }

            var entry = new JsonObject
            {
                ["type"] = "stdio",
                ["command"] = server.Command,
                ["args"] = args,
            };
            if (server.Env is { Count: > 0 } || server.Context is { Count: > 0 })
            {
                var values = new JsonObject();
                foreach (var (variable, literal) in (server.Context ?? new Dictionary<string, string>()).OrderBy(e => e.Key, StringComparer.Ordinal))
                {
                    values[variable] = literal;
                }

                // The server's own env block wins, and only its values are expanded (ADR 0245).
                foreach (var (variable, raw) in (server.Env ?? new Dictionary<string, string>()).OrderBy(e => e.Key, StringComparer.Ordinal))
                {
                    values[variable] = Autopilot.Core.Mcp.McpEnvironment.Expand(raw, getEnvironment);
                }

                entry["env"] = values;
            }

            entries[name] = entry;
        }

        return new JsonObject { ["mcpServers"] = entries }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>Creates the run directory and writes policy, settings, MCP config and system prompt.</summary>
    public static ClaudeRunFiles Write(AgentRunRequest request, ClaudeCodeRunnerOptions options)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(options);

        ClaudeRunFiles files = ClaudeRunFiles.For(request.RunDirectory);
        Directory.CreateDirectory(files.RunDirectory);

        // Without slots in this runner nobody would answer the hook, so the policy does not make it ask.
        bool limited = options.TestSlots is not null && request.TestSlotCommand is not null;
        ToolPolicy policy = BuildPolicy(request, files, options.WorkspaceRoot);
        File.WriteAllText(files.PolicyFile, PolicyJson.Serialize(limited ? policy : policy with { TestSlotCommand = null }));
        File.WriteAllText(
            files.SettingsFile,
            limited
                ? BuildSettingsJson(
                    BuildHookCommand(options.HookCommand, files.PolicyFile),
                    options.HookTimeoutSeconds + (int)AgentTestSlotTiming.Default.MaxWait.TotalSeconds,
                    options.PostHookCommand is { } post ? BuildHookCommand(post, files.PolicyFile) : null)
                : BuildSettingsJson(BuildHookCommand(options.HookCommand, files.PolicyFile), options.HookTimeoutSeconds));
        File.WriteAllText(files.McpConfigFile, BuildMcpConfigJson(request.McpServers, options.GetEnvironmentVariable));
        File.WriteAllText(files.SystemPromptFile, request.SystemPrompt ?? string.Empty);

        // A fresh counter, and a fresh stall check, for every run.
        if (File.Exists(files.CounterFile))
        {
            File.Delete(files.CounterFile);
        }

        var stallFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(files.CounterFile))!, Autopilot.Core.Policy.StallTracker.FileName);
        if (File.Exists(stallFile))
        {
            File.Delete(stallFile);
        }

        File.Delete(Path.Combine(files.RunDirectory, TestRunGuard.FileName));

        // An answer left by an earlier run in this folder must not end this one.
        File.Delete(FinalAnswerFile.PathIn(files.RunDirectory));

        return files;
    }
}
