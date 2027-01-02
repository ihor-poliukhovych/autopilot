using System.Text.Json;
using Autopilot.Core;

namespace Autopilot.ClaudeCode;

/// <summary>Turns the single JSON object of <c>claude -p --output-format json</c> into an <see cref="AgentRunResult"/>.</summary>
public static class ClaudeResultParser
{
    public const int MaxRawOutputInError = 2000;

    public static AgentRunResult Parse(
        string stdout,
        string stderr,
        int exitCode,
        TimeSpan duration,
        bool expectStructuredOutput,
        Autopilot.Core.Pool.KillDiagnostics? diagnostics = null)
    {
        stdout ??= string.Empty;
        stderr ??= string.Empty;

        JsonDocument? document = TryParseResultObject(stdout);
        if (document is null)
        {
            string raw = stdout.Trim().Length > 0 ? stdout : stderr;
            string what = stdout.Trim().Length > 0 ? "output that is not a Claude Code JSON result" : "no output";
            string text = $"Claude Code exited with code {exitCode} and {what}. First {MaxRawOutputInError} characters: {Truncate(raw)}";
            if (stdout.Trim().Length == 0 && Autopilot.Core.Pool.HostFailures.IsExitCode(exitCode))
            {
                text = $"Claude Code was stopped by Windows (console closed or Ctrl+C), not by the task. {text}";
            }
            else if (exitCode == Autopilot.Core.Pool.AgentKill.SigKillExitCode)
            {
                // Parse runs only for a run Autopilot did not end (its own kills return their own failure first), so 137 is a kill from outside (ADR 0309).
                text = $"{Autopilot.Core.Pool.AgentKill.Outside("Claude Code", (diagnostics ?? Autopilot.Core.Pool.KillDiagnostics.ForThisMachine).Describe())} {text}";
            }

            return Failure(text, duration, KindOf(text, AgentFailureKind.Protocol));
        }

        using (document)
        {
            JsonElement root = document.RootElement;

            bool isError = GetBool(root, "is_error") ?? true;
            string subtype = GetString(root, "subtype") ?? string.Empty;
            string resultText = GetString(root, "result") ?? string.Empty;
            int turns = (int)(GetLong(root, "num_turns") ?? 0);
            TokenUsage usage = ParseUsage(root);
            string? model = ParseModel(root);

            JsonElement? structured = root.TryGetProperty("structured_output", out JsonElement so)
                && so.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                    ? so.Clone()
                    : null;

            string? error = null;
            AgentFailureKind? kind = null;
            if (isError || !string.Equals(subtype, "success", StringComparison.Ordinal))
            {
                // ADR 0349: only the answer of a call that itself ended in an error says that the plan ended, never a quote in a good answer.
                bool planEnded = isError && Autopilot.Core.Evals.PlanEnded.IsClaudeAnswer(resultText);
                string terminal = GetString(root, "terminal_reason") is { Length: > 0 } t ? $", {t}" : string.Empty;
                error = planEnded
                    ? Autopilot.Core.Evals.PlanEnded.ErrorText(Truncate(resultText))
                    : $"Claude Code reported an error ({(subtype.Length > 0 ? subtype : "no subtype")}{terminal}): {Truncate(resultText)}";
                kind = planEnded ? AgentFailureKind.PlanEnded : KindOf(error, AgentFailureKind.Other);
            }
            else if (exitCode != 0)
            {
                error = $"Claude Code exited with code {exitCode}. {Truncate(stderr)}".TrimEnd();
                kind = KindOf(error, AgentFailureKind.Other);
            }
            else if (expectStructuredOutput && structured is null)
            {
                error = "Claude Code finished without structured_output although a JSON schema was given.";
                kind = AgentFailureKind.Protocol;
            }

            return new AgentRunResult(
                error is null,
                resultText,
                structured,
                turns,
                usage,
                duration,
                model,
                error,
                ParseCost(root),
                kind,
                ParseContext(root));
        }
    }

    /// <summary>
    /// The context size when the CLI names it (<c>usage.context_tokens</c> or a top-level <c>context_tokens</c>). Null when
    /// it does not: the size of the model's context window (<c>contextWindow</c>) is a limit, not what the run used.
    /// </summary>
    private static long? ParseContext(JsonElement root)
    {
        if (root.TryGetProperty("usage", out JsonElement usage) && usage.ValueKind == JsonValueKind.Object && GetLong(usage, "context_tokens") is { } inUsage)
        {
            return inUsage;
        }

        return GetLong(root, "context_tokens");
    }

    /// <summary>The CLI's own figure (<c>total_cost_usd</c>): an API-price equivalent, not a bill. Null when not reported.</summary>
    private static decimal? ParseCost(JsonElement root) =>
        root.TryGetProperty("total_cost_usd", out JsonElement cost) && cost.ValueKind == JsonValueKind.Number && cost.TryGetDecimal(out decimal value)
            ? value
            : null;

    public static AgentRunResult Failure(string error, TimeSpan duration, AgentFailureKind kind = AgentFailureKind.Other) =>
        new(false, string.Empty, null, 0, TokenUsage.Zero, duration, null, error, Kind: kind);

    /// <summary>The kind of a failure text: usage limit, sign-in, otherwise <paramref name="fallback"/>.</summary>
    internal static AgentFailureKind KindOf(string error, AgentFailureKind fallback)
    {
        if (Autopilot.Core.Evals.UsageLimit.IsUsageLimit(error))
        {
            return AgentFailureKind.UsageLimit;
        }

        string? reason = Autopilot.Core.Evals.InfrastructureErrors.Classify(error);
        if (Autopilot.Core.Evals.InfrastructureErrors.IsAccountProblem(reason))
        {
            return AgentFailureKind.Auth;
        }

        // Another infrastructure text (overloaded, rate limit, could not start): Protocol would hide it from the
        // text check, so the kind stays Other and the text check still sees it.
        return reason is not null && fallback == AgentFailureKind.Protocol ? AgentFailureKind.Other : fallback;
    }

    private static JsonDocument? TryParseResultObject(string stdout)
    {
        string text = stdout.Trim();
        if (text.Length == 0)
        {
            return null;
        }

        JsonDocument? whole = TryParse(text);
        if (whole is not null)
        {
            if (IsResult(whole.RootElement))
            {
                return whole;
            }

            whole.Dispose();
        }

        // Tolerate stray lines (warnings) around the JSON object: take the last line that is a result.
        foreach (string line in text.Split('\n').Reverse())
        {
            JsonDocument? doc = TryParse(line.Trim());
            if (doc is null)
            {
                continue;
            }

            if (IsResult(doc.RootElement))
            {
                return doc;
            }

            doc.Dispose();
        }

        return null;
    }

    private static bool IsResult(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object
        && (GetString(root, "type") == "result" || root.TryGetProperty("is_error", out _));

    private static JsonDocument? TryParse(string text)
    {
        if (!text.StartsWith('{'))
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static TokenUsage ParseUsage(JsonElement root)
    {
        if (!root.TryGetProperty("usage", out JsonElement usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return TokenUsage.Zero;
        }

        return new TokenUsage(
            GetLong(usage, "input_tokens") ?? 0,
            GetLong(usage, "output_tokens") ?? 0,
            GetLong(usage, "cache_read_input_tokens") ?? 0,
            GetLong(usage, "cache_creation_input_tokens") ?? 0);
    }

    /// <summary>
    /// The model that did most of the work: a top-level <c>model</c> when present, otherwise the
    /// <c>modelUsage</c> entry with the most output tokens.
    /// </summary>
    private static string? ParseModel(JsonElement root)
    {
        if (GetString(root, "model") is { Length: > 0 } model)
        {
            return model;
        }

        if (!root.TryGetProperty("modelUsage", out JsonElement models) || models.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return models.EnumerateObject()
            .OrderByDescending(p => p.Value.ValueKind == JsonValueKind.Object ? GetLong(p.Value, "outputTokens") ?? 0 : 0)
            .Select(p => p.Name)
            .FirstOrDefault();
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool? GetBool(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;

    private static long? GetLong(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long n)
            ? n
            : null;

    private static string Truncate(string text) =>
        text.Length <= MaxRawOutputInError ? text : text[..MaxRawOutputInError];
}
