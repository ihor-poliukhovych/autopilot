using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Policy;

namespace Autopilot.Core.Tests.Policy;

/// <summary>Task 815: a background shell keeps the session open after the final answer, so it is denied.</summary>
public class BackgroundBashTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "autopilot-policy-tests", "wt");

    private static ToolPolicy Policy(IReadOnlyList<string>? configured = null) => new(
        AgentRole.Implementer,
        Root,
        ["Read", "Bash"],
        ["src/**"],
        [".autopilot/**"],
        ["dotnet build", "dotnet test"],
        10,
        Path.Combine(Path.GetTempPath(), "autopilot-policy-tests", "counter"),
        configured);

    private static PolicyDecision Call(string tool, string json, ToolPolicy policy) =>
        ToolPolicyEvaluator.Evaluate(new ToolCall(tool, JsonDocument.Parse(json).RootElement.Clone()), policy, 1);

    [Fact]
    public void Background_bash_is_denied_and_the_reason_names_the_foreground()
    {
        var decision = Call("Bash", "{\"command\":\"dotnet test\",\"run_in_background\":true}", Policy());

        Assert.False(decision.Allowed);
        Assert.Contains("run it in the foreground", decision.Reason, StringComparison.Ordinal);
        Assert.Contains("background shells keep the session open after your answer", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Background_bash_is_denied_even_for_an_exact_configured_line()
    {
        var decision = Call("Bash", "{\"command\":\"dotnet test\",\"run_in_background\":true}", Policy(["dotnet test"]));

        Assert.False(decision.Allowed);
        Assert.Contains("foreground", decision.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"command\":\"dotnet test\"}")]
    [InlineData("{\"command\":\"dotnet test\",\"run_in_background\":false}")]
    public void The_same_call_without_the_flag_is_allowed(string json)
    {
        Assert.True(Call("Bash", json, Policy()).Allowed);
        Assert.True(Call("Bash", json, Policy(["dotnet test"])).Allowed);
    }

    [Theory]
    [InlineData("BashOutput", "{\"bash_id\":\"1\"}")]
    [InlineData("KillShell", "{\"shell_id\":\"1\"}")]
    [InlineData("Monitor", "{\"command\":\"dotnet test\"}")]
    public void Shell_follow_up_tools_stay_denied(string tool, string json)
    {
        Assert.False(Call(tool, json, Policy()).Allowed);
    }
}
