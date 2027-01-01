using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Policy;

namespace Autopilot.Core.Tests.Hidden;

/// <summary>Hidden acceptance test of case c19: a refused shell command says what the role may run, and a hyphenated entry still allows its commands.</summary>
public sealed class RefusalNamesAllowedCommandsTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "autopilot-policy-hidden", "wt");

    private static ToolPolicy Policy() => new(
        AgentRole.Implementer,
        Root,
        ["Bash"],
        ["src/**"],
        [".autopilot/**"],
        ["dotnet build", "yt-dlp"],
        10,
        Path.Combine(Path.GetTempPath(), "autopilot-policy-hidden", "counter"));

    private static PolicyDecision Eval(string command) =>
        ToolPolicyEvaluator.Evaluate(new ToolCall("Bash", JsonSerializer.SerializeToElement(new { command })), Policy(), 1);

    [Fact]
    public void A_hyphenated_entry_allows_its_commands_and_not_a_longer_program_name()
    {
        Assert.True(Eval("yt-dlp --version").Allowed);
        Assert.True(Eval("yt-dlp --skip-download --write-auto-subs --sub-langs ru --sub-format vtt --paths tmp-subs --no-update -- dQw4w9WgXcQ").Allowed);
        Assert.False(Eval("yt-dlpx --version").Allowed);
    }

    [Fact]
    public void A_refused_command_names_the_entries_the_role_may_run()
    {
        var refused = Eval("curl https://example.com");

        Assert.False(refused.Allowed);
        Assert.Contains("'dotnet build'", refused.Reason, StringComparison.Ordinal);
        Assert.Contains("'yt-dlp'", refused.Reason, StringComparison.Ordinal);
    }
}
