using System.Text.Json;
using Autopilot.ClaudeCode.TestSlots;

namespace Autopilot.ClaudeCode.Hooks;

/// <summary>
/// The hook after a shell command (PostToolUse and PostToolUseFailure). It only records that the command ended, so the runner
/// frees the test slot it held (ADR 0343). It decides nothing, writes nothing to Claude Code and always succeeds.
/// </summary>
public static class PostToolUseHook
{
    public static async Task<int> RunAsync(string policyFile, TextReader stdin)
    {
        ArgumentNullException.ThrowIfNull(stdin);
        try
        {
            var input = await stdin.ReadToEndAsync().ConfigureAwait(false);
            using var document = JsonDocument.Parse(input);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("tool_use_id", out var id) && id.ValueKind == JsonValueKind.String
                && Path.GetDirectoryName(Path.GetFullPath(policyFile)) is { } runDirectory)
            {
                AgentTestSlotFiles.EndCall(runDirectory, id.GetString());
            }
        }
        catch (Exception)
        {
            // The next tool call of the agent, or the end of its run, frees the slot.
        }

        return PreToolUseHook.AllowExitCode;
    }
}
