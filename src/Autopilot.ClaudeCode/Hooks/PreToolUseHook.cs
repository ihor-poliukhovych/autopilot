using System.Text.Json;
using System.Text.Json.Nodes;
using Autopilot.ClaudeCode.TestSlots;
using Autopilot.Core.Policy;

namespace Autopilot.ClaudeCode.Hooks;

/// <summary>
/// The PreToolUse hook. Claude Code starts it before every tool call with the call as JSON on
/// stdin. Allow: no output, exit 0, so Claude Code's own permission rules still apply.
/// Deny: the documented <c>hookSpecificOutput</c> JSON on stdout, the reason on stderr, exit 2.
/// Any failure denies (fails closed).
/// </summary>
public static class PreToolUseHook
{
    public const int AllowExitCode = 0;

    /// <summary>Exit code 2 blocks the call even if the JSON on stdout were ignored.</summary>
    public const int DenyExitCode = 2;

    public const string LogFileName = "hook-log.jsonl";

    private const int LoggedCommandLength = 200;

    /// <summary>Readable log lines: quotes and '+' are not escaped.</summary>
    private static readonly JsonSerializerOptions LogJsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// Entry point of <c>autopilot hook pre-tool-use --policy &lt;file&gt;</c>. Reads Claude Code's hook
    /// JSON from stdin, writes the decision, returns the process exit code. Fails closed. An allowed full test run then waits for
    /// a test slot (ADR 0343); that wait comes after the decision and cannot change it.
    /// </summary>
    public static Task<int> RunAsync(string policyFile, TextReader stdin, TextWriter stdout, TextWriter stderr, CancellationToken ct = default) =>
        RunAsync(policyFile, stdin, stdout, stderr, ToolPolicyEvaluator.Evaluate, ToolCallCounter.Increment,
            (call, policy) => StallTracker.Check(call, policy, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(policy.CounterFile))!, StallTracker.FileName)),
            (call, policy, allowed) => TestRunGuard.Check(call, policy,
                Path.Combine(Path.GetDirectoryName(Path.GetFullPath(policy.CounterFile))!, TestRunGuard.FileName), TimeProvider.System.GetUtcNow(), allowed),
            (call, policy) => WaitForTestSlotAsync(call, policy, Path.GetDirectoryName(Path.GetFullPath(policyFile))!, ct),
            DecisionLimit);

    /// <summary>
    /// The longest time for the decision. Claude Code's own limit for the hook also has to allow the wait for a test slot, so a
    /// decision that hangs is ended here, and the call is denied.
    /// </summary>
    public static readonly TimeSpan DecisionLimit = TimeSpan.FromSeconds(120);

    private static async Task WaitForTestSlotAsync(ToolCall call, ToolPolicy policy, string runDirectory, CancellationToken ct)
    {
        if (await AgentTestSlotRequest.WaitAsync(call, policy, runDirectory, ct).ConfigureAwait(false) != AgentTestSlotOutcome.NotAsked)
        {
            TestRunGuard.StartsNow(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(policy.CounterFile))!, TestRunGuard.FileName), TimeProvider.System.GetUtcNow());
        }
    }

    /// <summary>
    /// Same as the other overload, with the evaluator, the counter, the stall check and the test run guard injected. Each
    /// check returns the reason to deny a call that is allowed otherwise, or null; null for a check means none.
    /// <paramref name="beforeStart"/> is awaited after an allowed decision: it delays the call, and a failure of it changes
    /// nothing. A decision that takes longer than <paramref name="decisionLimit"/> is a denial.
    /// </summary>
    public static async Task<int> RunAsync(
        string policyFile,
        TextReader stdin,
        TextWriter stdout,
        TextWriter stderr,
        Func<ToolCall, ToolPolicy, int, PolicyDecision> evaluate,
        Func<string, int> incrementCounter,
        Func<ToolCall, ToolPolicy, string?>? stallCheck = null,
        Func<ToolCall, ToolPolicy, bool, string?>? testRunCheck = null,
        Func<ToolCall, ToolPolicy, Task>? beforeStart = null,
        TimeSpan? decisionLimit = null)
    {
        ArgumentNullException.ThrowIfNull(stdin);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        ArgumentNullException.ThrowIfNull(evaluate);
        ArgumentNullException.ThrowIfNull(incrementCounter);

        Verdict verdict;
        try
        {
            var deciding = Task.Run(() => DecideAsync(policyFile, stdin, evaluate, incrementCounter, stallCheck, testRunCheck));
            verdict = await deciding.WaitAsync(decisionLimit ?? Timeout.InfiniteTimeSpan).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            verdict = new Verdict("(unknown)", null, null, null,
                PolicyDecision.Deny($"Autopilot hook failed, so the call is denied: the decision took longer than {(int)decisionLimit!.Value.TotalSeconds} seconds"));
        }

        var (toolName, callNumber, call, policy, decision) = verdict;
        TryLog(policyFile, toolName, callNumber, decision, call);
        if (!string.IsNullOrWhiteSpace(policyFile) && Path.GetDirectoryName(Path.GetFullPath(policyFile)) is { } runDirectory)
        {
            FinalAnswerFile.Record(runDirectory, call, decision.Allowed);
            EndEarlierTestRuns(runDirectory);
        }

        if (decision.Allowed)
        {
            await StartAsync(beforeStart, call!, policy!).ConfigureAwait(false);
            return AllowExitCode;
        }

        await stdout.WriteAsync(BuildDenyJson(decision.Reason)).ConfigureAwait(false);
        await stdout.FlushAsync().ConfigureAwait(false);
        await stderr.WriteLineAsync(decision.Reason).ConfigureAwait(false);
        await stderr.FlushAsync().ConfigureAwait(false);
        return DenyExitCode;
    }

    private sealed record Verdict(string ToolName, int? CallNumber, ToolCall? Call, ToolPolicy? Policy, PolicyDecision Decision);

    /// <summary>A hook that is told to stop while it waits ends with a failure, and that blocks the call. Nothing else can.</summary>
    private static async Task StartAsync(Func<ToolCall, ToolPolicy, Task>? beforeStart, ToolCall call, ToolPolicy policy)
    {
        try
        {
            await (beforeStart?.Invoke(call, policy) ?? Task.CompletedTask).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The policy allowed the call; a wait that fails is no reason to lose it.
        }
    }

    // Every call, also a denied one: the agent goes on, so its test run before this call is over.
    private static void EndEarlierTestRuns(string runDirectory)
    {
        try
        {
            AgentTestSlotFiles.EndEarlierCalls(runDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The slot is then freed when the run ends; it must not change the decision.
        }
    }

    private static async Task<Verdict> DecideAsync(
        string policyFile,
        TextReader stdin,
        Func<ToolCall, ToolPolicy, int, PolicyDecision> evaluate,
        Func<string, int> incrementCounter,
        Func<ToolCall, ToolPolicy, string?>? stallCheck,
        Func<ToolCall, ToolPolicy, bool, string?>? testRunCheck)
    {
        string toolName = "(unknown)";
        int? callNumber = null;
        PolicyDecision decision;
        ToolCall? call = null;
        ToolPolicy? policy = null;

        try
        {
            string input = await stdin.ReadToEndAsync().ConfigureAwait(false);
            call = ParseCall(input);
            toolName = call.ToolName;

            if (string.IsNullOrWhiteSpace(policyFile))
            {
                throw new InvalidDataException("No policy file was given.");
            }

            policy = PolicyJson.Deserialize(await File.ReadAllTextAsync(policyFile).ConfigureAwait(false));
            if (string.IsNullOrWhiteSpace(policy.CounterFile))
            {
                throw new InvalidDataException("The policy has no counter file.");
            }

            callNumber = incrementCounter(policy.CounterFile);
            decision = evaluate(call, policy, callNumber.Value)
                ?? throw new InvalidOperationException("The policy evaluator returned no decision.");

            // A refusal for a missing allowed entry says which policy file the hook read.
            if (!decision.Allowed && decision.Reason.Contains("is not on the allowed list", StringComparison.Ordinal))
            {
                decision = PolicyDecision.Deny($"{decision.Reason} (policy file read: {Path.GetFullPath(policyFile)})");
            }

            // Every call is recorded, so the count of calls without progress is right; only an allowed call can be denied for it.
            if (stallCheck?.Invoke(call, policy) is { } stalled && decision.Allowed)
            {
                decision = PolicyDecision.Deny(stalled);
            }

            // Every call ends the timing of a test run before it; an allowed unfiltered run after too many slow ones is denied.
            if (testRunCheck?.Invoke(call, policy, decision.Allowed) is { } testLoop)
            {
                decision = PolicyDecision.Deny(testLoop);
            }

            // Only an allowed call counts toward a command's cap.
            if (decision.Allowed && CommandLimits.Check(call, policy) is { } overCap)
            {
                decision = PolicyDecision.Deny(overCap);
            }
        }
        catch (Exception ex)
        {
            decision = PolicyDecision.Deny($"Autopilot hook failed, so the call is denied: {ex.GetType().Name}: {ex.Message}");
        }

        return new Verdict(toolName, callNumber, call, policy, decision);
    }

    /// <summary>The deny output documented for PreToolUse hooks.</summary>
    public static string BuildDenyJson(string reason) => new JsonObject
    {
        ["hookSpecificOutput"] = new JsonObject
        {
            ["hookEventName"] = "PreToolUse",
            ["permissionDecision"] = "deny",
            ["permissionDecisionReason"] = reason,
        },
    }.ToJsonString();

    /// <summary>Reads <c>tool_name</c> and <c>tool_input</c> from the hook's stdin JSON.</summary>
    public static ToolCall ParseCall(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            throw new InvalidDataException("The hook received no input.");
        }

        using JsonDocument document = JsonDocument.Parse(input);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("The hook input is not a JSON object.");
        }

        if (root.TryGetProperty("hook_event_name", out JsonElement eventName)
            && eventName.ValueKind == JsonValueKind.String
            && eventName.GetString() != "PreToolUse")
        {
            throw new InvalidDataException($"Unexpected hook event \"{eventName.GetString()}\".");
        }

        if (!root.TryGetProperty("tool_name", out JsonElement name)
            || name.ValueKind != JsonValueKind.String
            || string.IsNullOrWhiteSpace(name.GetString()))
        {
            throw new InvalidDataException("The hook input has no tool_name.");
        }

        JsonElement toolInput = root.TryGetProperty("tool_input", out JsonElement ti) && ti.ValueKind == JsonValueKind.Object
            ? ti.Clone()
            : JsonDocument.Parse("{}").RootElement.Clone();

        static string? Text(JsonElement parent, string property) =>
            parent.TryGetProperty(property, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        return new ToolCall(name.GetString()!, toolInput, Text(root, "transcript_path"), Text(root, "session_id"), Text(root, "tool_use_id"));
    }

    /// <summary>The command of a Bash call, cut to <see cref="LoggedCommandLength"/> characters; null for every other call.</summary>
    private static string? LoggedCommand(ToolCall? call)
    {
        if (call is not { ToolName: "Bash" }
            || !call.ToolInput.TryGetProperty("command", out JsonElement value)
            || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        string command = value.GetString()!;
        if (command.Length <= LoggedCommandLength)
        {
            return command;
        }

        // A surrogate pair is not cut in half.
        int length = char.IsHighSurrogate(command[LoggedCommandLength - 1]) ? LoggedCommandLength - 1 : LoggedCommandLength;
        return command[..length];
    }

    /// <summary>
    /// One line per decision: time, tool, call number, decision and reason. A Bash call also has its command, cut to
    /// 200 characters. No other tool input is logged.
    /// </summary>
    private static void TryLog(string policyFile, string toolName, int? callNumber, PolicyDecision decision, ToolCall? call)
    {
        try
        {
            string? directory = string.IsNullOrWhiteSpace(policyFile) ? null : Path.GetDirectoryName(Path.GetFullPath(policyFile));
            if (directory is null || !Directory.Exists(directory))
            {
                return;
            }

            var entry = new JsonObject
            {
                ["time"] = TimeProvider.System.GetUtcNow().ToString("O"),
                ["tool"] = toolName,
                ["call"] = callNumber,
                ["decision"] = decision.Allowed ? "allow" : "deny",
                ["reason"] = decision.Reason,
            };
            if (LoggedCommand(call) is { } command)
            {
                entry["command"] = command;
            }

            string line = entry.ToJsonString(LogJsonOptions);

            File.AppendAllText(Path.Combine(directory, LogFileName), line + Environment.NewLine);
        }
        catch (IOException)
        {
            // Logging must never change the decision.
        }
        catch (UnauthorizedAccessException)
        {
            // Logging must never change the decision.
        }
    }
}
