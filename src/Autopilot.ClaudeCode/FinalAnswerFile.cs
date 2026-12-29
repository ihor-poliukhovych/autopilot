using System.Text.Json;
using Autopilot.Core.Policy;

namespace Autopilot.ClaudeCode;

/// <summary>
/// The final answer of a run, kept in the run directory by the PreToolUse hook: an allowed <c>StructuredOutput</c>
/// call writes it, every later tool call removes it. The runner uses it when Claude Code does not exit after answering.
/// </summary>
public static class FinalAnswerFile
{
    public const string Name = "final-answer.json";

    public static string PathIn(string runDirectory) => Path.Combine(runDirectory, Name);

    /// <summary>Records one tool call. Never throws: it must not change the hook's decision.</summary>
    public static void Record(string runDirectory, ToolCall? call, bool allowed)
    {
        try
        {
            string path = PathIn(runDirectory);
            if (allowed && call is not null && string.Equals(call.ToolName, ToolPolicyEvaluator.StructuredOutputTool, StringComparison.Ordinal))
            {
                File.WriteAllText(path, call.ToolInput.GetRawText());
            }
            else
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Recording is best effort: a file that cannot be written or removed must not change the hook's decision.
        }
    }

    /// <summary>The answer when it is at least <paramref name="age"/> old and is a JSON object, otherwise null.</summary>
    public static (JsonElement Answer, string Text)? TryRead(string runDirectory, TimeSpan age)
    {
        try
        {
            string path = PathIn(runDirectory);
            if (!File.Exists(path) || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < age)
            {
                return null;
            }

            string text = File.ReadAllText(path).Trim();
            using JsonDocument document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? (document.RootElement.Clone(), text)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
