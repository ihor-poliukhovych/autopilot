using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Policy;

namespace Autopilot.Core.Tests.Hidden;

/// <summary>Hidden acceptance test of case c16: a word of an "autopilot task add" title may end in a colon, nothing else may hold one.</summary>
public sealed class TaskAddTitleColonTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "autopilot-policy-hidden", "wt");

    private static ToolPolicy Policy() => new(
        AgentRole.Implementer,
        Root,
        ["Bash"],
        ["src/**"],
        [".autopilot/**"],
        ["autopilot task add --project x --label y", "autopilot task list"],
        10,
        Path.Combine(Path.GetTempPath(), "autopilot-policy-hidden", "counter"));

    [Theory]
    [InlineData("autopilot task add --project x --label y area: what changes", true)]
    [InlineData("autopilot task add --project x --label y docs: fix the link", true)]
    [InlineData("autopilot task add --project x --label y C:\\Windows\\System32", false)]
    [InlineData("autopilot task add --project x --label y D:/other/file", false)]
    [InlineData("autopilot task add --project x --label y a:b", false)]
    [InlineData("autopilot task list area: x", false)]
    public void A_title_word_ending_in_a_colon_is_allowed_only_for_task_add(string command, bool allowed)
    {
        var call = new ToolCall("Bash", JsonSerializer.SerializeToElement(new { command }));

        Assert.Equal(allowed, ToolPolicyEvaluator.Evaluate(call, Policy(), 1).Allowed);
    }
}
