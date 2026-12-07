using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Policy;

namespace Autopilot.Core.Tests.Policy;

/// <summary>ADR 0068: with commands.fullTestsInGateOnly an agent runs only the tests of its change.</summary>
public class GateOnlyTestSuiteTests
{
    private const string Suite = "dotnet test \"App.slnx\"";

    private static PolicyDecision Call(string command, string? gateOnly) => ToolPolicyEvaluator.Evaluate(
        new ToolCall("Bash", JsonSerializer.SerializeToElement(new { command })),
        new ToolPolicy(
            AgentRole.Implementer,
            Path.Combine(Path.GetTempPath(), "autopilot-policy-tests", "wt"),
            ["Bash"],
            ["src/**"],
            [".autopilot/**"],
            ["dotnet build", "dotnet test"],
            10,
            Path.Combine(Path.GetTempPath(), "autopilot-policy-tests", "counter"),
            [Suite],
            GateOnlyTestCommand: gateOnly),
        1);

    [Theory]
    [InlineData(Suite)]
    [InlineData("dotnet test")]
    [InlineData("dotnet test tests/App.Tests --no-build")]
    public void A_run_without_a_filter_is_denied_and_the_reason_names_the_gate(string command)
    {
        var decision = Call(command, Suite);

        Assert.False(decision.Allowed);
        Assert.Contains("the merge gate runs the whole test suite", decision.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("dotnet test tests/App.Tests --filter FullyQualifiedName=App.Tests.SizeTests.Boundaries")]
    [InlineData("dotnet test tests/App.Tests --filter=Name=Size")]
    [InlineData("dotnet build")]
    public void A_filtered_run_and_the_build_are_allowed(string command) => Assert.True(Call(command, Suite).Allowed);

    [Fact]
    public void Without_the_setting_the_whole_suite_is_allowed() => Assert.True(Call(Suite, null).Allowed);
}
