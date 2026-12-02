using System.Security.Cryptography;
using System.Text;
using Autopilot.Core.Config;

namespace Autopilot.Core.Prompts;

/// <summary>
/// The version of the rules triage works by: a short hash of the triage system prompt and its output schema.
/// It is stored with every verdict; when the rules change the hash changes and the older verdicts count as stale.
/// </summary>
public static class TriagePromptVersion
{
    public static string Current { get; } = Compute();

    /// <summary>True when a verdict made under <paramref name="stored"/> is not from the current rules (a record from before versions counts as old).</summary>
    public static bool IsStale(string? stored) => !string.Equals(stored, Current, StringComparison.Ordinal);

    private static string Compute()
    {
        var text = PromptLibrary.SystemPrompt(AgentRole.Triage) + "\n" + PromptLibrary.OutputSchema(AgentRole.Triage);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12];
    }
}
