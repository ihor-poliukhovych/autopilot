using System.Text.Json;
using Autopilot.Core.Config;

namespace Autopilot.Core.Policy;

/// <summary>
/// Everything the PreToolUse hook needs to decide on one tool call. Written to a JSON file
/// in the run directory before the agent starts; the hook reads it on every call.
/// </summary>
public sealed record ToolPolicy(
    AgentRole Role,
    /// <summary>Absolute path of the worktree; no file access outside it.</summary>
    string WorktreeRoot,
    IReadOnlyList<string> AllowedTools,
    IReadOnlyList<string> WritablePaths,
    /// <summary>Always denied for writing, even when inside WritablePaths (for example ".autopilot/**").</summary>
    IReadOnlyList<string> ProtectedPaths,
    IReadOnlyList<string> AllowedCommands,
    /// <summary>The hard ceiling of tool calls in the run (see RoleConfig.MaxToolCalls).</summary>
    int MaxToolCalls,
    /// <summary>File where the hook keeps its call counter.</summary>
    string CounterFile,
    /// <summary>
    /// The project's configured build and test command lines. Each is allowed exactly as written (after
    /// trimming), even with quotes or options such as <c>-p:Name=Value</c> that the normal argument rules
    /// deny, and with extra trailing arguments that pass the normal rules. Null or empty: none.
    /// </summary>
    IReadOnlyList<string>? ConfiguredCommands = null,
    /// <summary>
    /// Absolute paths of single files outside the worktree that the Read tool may open (the images of the work
    /// item). No other tool and no other path gets this exception. Null or empty: none.
    /// </summary>
    IReadOnlyList<string>? ReadableFiles = null,
    /// <summary>
    /// The stall check: the run stops after this many tool calls in a row with no new file change and no new build or
    /// test run. 0 or less: no stall check (the roles that only read).
    /// </summary>
    int StallCalls = 0,
    /// <summary>
    /// Absolute folders outside the worktree where the file tools may read and write (the extra write folders of a
    /// scheduled prompt). Only a full path inside one of them counts; Bash keeps refusing absolute paths. Null or empty: none.
    /// </summary>
    IReadOnlyList<string>? ExtraFolders = null,
    /// <summary>
    /// Absolute folders outside the worktree where the file tools may only read (Read, Grep, Glob): the run folders of the
    /// scheduled run's own project. Write, Edit and the rest are denied there. Null or empty: none.
    /// </summary>
    IReadOnlyList<string>? ReadOnlyFolders = null,
    /// <summary>
    /// Shell command lines (an allowed prefix) mapped to the most times the run may use each. A call over the cap is denied.
    /// Null or empty: no cap.
    /// </summary>
    IReadOnlyDictionary<string, int>? CommandLimits = null,
    /// <summary>
    /// The project's test command when only the merge gate may run the whole suite
    /// (<c>commands.fullTestsInGateOnly</c>): that line, and a <c>dotnet test</c> without <c>--filter</c>, are denied.
    /// Null: no such rule.
    /// </summary>
    string? GateOnlyTestCommand = null,
    /// <summary>
    /// The project's test command that <see cref="TestRunGuard"/> watches: after slow unfiltered runs, further ones are
    /// denied. Null: no guard.
    /// </summary>
    string? GuardedTestCommand = null,
    /// <summary>
    /// The workspace home folder (<c>~/.autopilot/home/</c>) that no write, edit or shell command may touch, whatever
    /// the extra folders say. Reads are not changed by this rule. Null: the default folder under the user profile.
    /// </summary>
    string? WorkspaceHomeFolder = null,
    /// <summary>
    /// Glob patterns (relative to the worktree) of secret files (<c>.env</c>, <c>appsettings.*.json</c>) that the project lets the
    /// agent read anyway. Other secret files are never read, see <see cref="SecretFiles"/>. Null or empty: none.
    /// </summary>
    IReadOnlyList<string>? SecretFilesReadable = null,
    /// <summary>
    /// True on a run whose claude process holds a key or cloud credentials (the api, bedrock and vertex runners, ADR 0195):
    /// shell commands that read the environment are then denied. False (the default): the rule does not run, so a
    /// subscription run is as before.
    /// </summary>
    bool DenyEnvironmentReads = false,
    /// <summary>
    /// Host names whose http and https URLs an allowed shell command may take as an argument (<c>allowedUrlHosts</c>, ADR 0220).
    /// Exact match, ignoring case. Null or empty: no URL argument is allowed.
    /// </summary>
    IReadOnlyList<string>? AllowedUrlHosts = null,
    /// <summary>
    /// The hosts WebFetch may reach in this run (a scheduled prompt with web tools, ADR 0224): an address must be on one of them or
    /// on a subdomain, on top of the public-https rules. Null: no host list (the research role).
    /// </summary>
    IReadOnlyList<string>? WebFetchHosts = null,
    /// <summary>
    /// Full paths of files the agent may not read or name in a shell command, whatever else allows the folder: the run's
    /// <c>mcp.json</c>, which can hold the expanded <c>env</c> values of a project MCP server (ADR 0245). Null or empty: none.
    /// </summary>
    IReadOnlyList<string>? HiddenFiles = null,
    /// <summary>
    /// The person's knowledge folder (<c>kb.folder</c>, ADR 0274): no write, edit or shell command may touch it or anything inside
    /// it; reads stay allowed. Taken from the config Autopilot loaded at run start, never from the worktree. Null: none is set.
    /// </summary>
    string? KnowledgeFolder = null,
    /// <summary>
    /// The projects folder of the run's real workspace (it can be anywhere: <c>--workspace</c>, <c>AUTOPILOT_WORKSPACE</c>): no tool may
    /// read, search or write a <c>&lt;name&gt;/.mcp.json</c> in it (ADR 0280), on top of the rule by the text of the path. Null: that rule alone.
    /// </summary>
    string? WorkspaceProjectsFolder = null,
    /// <summary>
    /// Folders that hold run folders (a project's out folder): the <c>mcp.json</c> of any run in them is neither read, searched nor
    /// written. Null or empty: none.
    /// </summary>
    IReadOnlyList<string>? RunConfigFolders = null,
    /// <summary>
    /// The project's test command (empty: none is set) when a full test run of this agent takes a test slot of the machine
    /// (ADR 0343). It limits the load and is no security rule: it never decides whether a call is allowed. Null: no limit.
    /// </summary>
    string? TestSlotCommand = null);

/// <summary>A tool call as Claude Code sends it to a PreToolUse hook.</summary>
public sealed record ToolCall(string ToolName, JsonElement ToolInput, string? TranscriptPath = null, string? SessionId = null, string? ToolUseId = null);

public sealed record PolicyDecision(bool Allowed, string Reason)
{
    public static PolicyDecision Allow(string reason = "allowed") => new(true, reason);
    public static PolicyDecision Deny(string reason) => new(false, reason);
}
