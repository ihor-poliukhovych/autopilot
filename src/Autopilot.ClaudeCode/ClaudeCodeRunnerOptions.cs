namespace Autopilot.ClaudeCode;

public sealed record ClaudeCodeRunnerOptions
{
    /// <summary>
    /// Claude Code executable: an absolute path, or a name looked up on PATH. On Windows an npm
    /// shim (<c>claude.cmd</c>, <c>claude.ps1</c>) is replaced by the <c>claude.exe</c> it starts,
    /// because arguments passed through <c>cmd.exe</c> cannot be quoted safely.
    /// </summary>
    public string ClaudeExecutable { get; init; } = "claude";

    /// <summary>
    /// Command line that starts the PreToolUse hook, without the policy argument. The runner
    /// appends <c>--policy "&lt;file&gt;"</c>. Example: <c>"C:\tools\autopilot.exe" hook pre-tool-use</c>.
    /// </summary>
    public required string HookCommand { get; init; }

    /// <summary>
    /// Command line that starts the hook after a shell command, without the policy argument: it only records that the command
    /// ended, so its test slot is freed at once (ADR 0343). Null: no such hook, and the next tool call frees the slot.
    /// </summary>
    public string? PostHookCommand { get; init; }

    /// <summary>The test slots of the machine that a full test run of an agent takes (ADR 0343). Null: such runs are not limited.</summary>
    public Autopilot.Core.Facts.GateTestSlots? TestSlots { get; init; }

    /// <summary>How many test slots there are (<c>gate.maxConcurrentTestSteps</c>).</summary>
    public int MaxConcurrentTestSteps { get; init; } = 1;

    /// <summary>The clock of the run's time limit. For tests.</summary>
    public TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>The root of the workspace in use; the policy guards the projects' own files in it. Null: the default one.</summary>
    public string? WorkspaceRoot { get; init; }

    /// <summary>
    /// How long one run may take when the role's own <c>timeoutMinutes</c> is not set. Null: the role's default
    /// (60 minutes for the implementer, 30 for the others, see <c>RoleConfig.DefaultTimeoutMinutes</c>).
    /// </summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    /// How long Claude Code may stay alive after its final answer with no further tool call before the runner stops it
    /// and takes that answer.
    /// </summary>
    public TimeSpan AnswerGrace { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Changes how the process is started, just before it starts. For tests that put a fake in its place.</summary>
    public Action<System.Diagnostics.ProcessStartInfo>? ConfigureProcess { get; init; }

    /// <summary>
    /// Seconds Claude Code waits for one hook call. Claude Code lets a call go ahead when its hook times
    /// out, so this is generous: a cold start of the hook must never run into it. In a run with test slots the longest wait for a
    /// slot is added to it (ADR 0343).
    /// </summary>
    public int HookTimeoutSeconds { get; init; } = 120;

    /// <summary>
    /// Extra environment variable names passed to Claude Code (from the config's <c>passEnvironment</c>).
    /// ANTHROPIC_* and AUTOPILOT_* are never passed.
    /// </summary>
    public IReadOnlyList<string> PassEnvironment { get; init; } = [];

    /// <summary>
    /// Extra MCP config files passed to <c>--mcp-config</c> next to the run's own empty config.
    /// When empty and the request names no MCP servers, every MCP tool is also denied with
    /// <c>--disallowedTools "mcp__*"</c>.
    /// </summary>
    public IReadOnlyList<string> McpConfigFiles { get; init; } = [];

    /// <summary>
    /// The resolved model (for example from <c>--model</c>). Passed as <c>--model</c> and used instead of the
    /// role's own model. Null: the role's model is used.
    /// </summary>
    public string? Model { get; init; }

    /// <summary>The resolved effort (low, medium or high), passed as <c>--effort</c>. Null: Claude Code's own default.</summary>
    public string? Effort { get; init; }

    /// <summary>
    /// The workspace sign-ins taken in turn (ADR 0074). Null: no rotation, the run uses the environment as it is (the
    /// default sign-in), as before.
    /// </summary>
    public Autopilot.Core.Workspace.ClaudeSignInRotation? SignIns { get; init; }

    /// <summary>Reads an environment variable of Autopilot's own process (the key of an api runner). Null: the real environment. For tests.</summary>
    public Func<string, string?>? GetEnvironmentVariable { get; init; }

    /// <summary>
    /// Where the sessions Autopilot starts are recorded, so a run that was killed hard is cleaned up later (ADR 0287).
    /// Null: nothing is recorded and nothing is swept.
    /// </summary>
    public ClaudeSessionRecords? Sessions { get; init; }

    /// <summary>Takes one line about a problem that does not change a run's result. Null: nothing is written.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>
    /// Reads the output of <c>claude --version</c> for an executable, so the start of a run can say that a Claude Code older
    /// than 2.1.295 does not block a call when the policy hook fails (ADR 0299). Null: the version is not read.
    /// </summary>
    public Func<string, CancellationToken, Task<string?>>? ReadVersion { get; init; }

    /// <summary>Optional <c>--max-turns</c> limit. Null means no limit beyond the hook's tool call limit.</summary>
    public int? MaxTurns { get; init; }
}
