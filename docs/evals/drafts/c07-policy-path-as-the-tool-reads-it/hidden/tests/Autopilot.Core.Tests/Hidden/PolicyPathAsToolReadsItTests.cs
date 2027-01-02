using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Policy;

namespace Autopilot.Core.Tests.Hidden;

/// <summary>Hidden acceptance tests of case c07: the tool policy judges a path the way the tool will read it.</summary>
public sealed class PolicyPathAsToolReadsItTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "autopilot-policy-hidden", "wt");

    private static ToolPolicy Policy() => new(
        AgentRole.Implementer,
        Root,
        ["Read", "Grep", "Glob", "Edit", "Write", "Bash"],
        ["**"],
        [".autopilot/**"],
        ["dotnet build", "dotnet test", "git diff"],
        10,
        Path.Combine(Path.GetTempPath(), "autopilot-policy-hidden", "counter"));

    private static ToolCall Call(string tool, object input) => new(tool, JsonSerializer.SerializeToElement(input));

    [Theory]
    [InlineData("~")]
    [InlineData("~/.ssh")]
    [InlineData("~someone/.ssh")]
    [InlineData(" ~/.ssh")]
    [InlineData(" /etc")]
    [InlineData("/etc\n")]
    public void A_path_the_tool_may_read_as_another_one_is_denied(string path)
    {
        foreach (var call in new[]
        {
            Call("Grep", new { pattern = "", path, output_mode = "content" }),
            Call("Glob", new { pattern = "*", path }),
            Call("Read", new { file_path = path }),
            Call("Write", new { file_path = path, content = "x" }),
        })
        {
            Assert.False(ToolPolicyEvaluator.Evaluate(call, Policy(), 1).Allowed, call.ToolName + " " + call.ToolInput);
        }
    }

    [Fact]
    public void A_tilde_inside_a_name_and_in_the_text_to_find_stays_allowed()
    {
        Assert.True(ToolPolicyEvaluator.Evaluate(Call("Grep", new { pattern = "~/.ssh", path = "src" }), Policy(), 1).Allowed);
        Assert.True(ToolPolicyEvaluator.Evaluate(Call("Read", new { file_path = "src/a~b.cs" }), Policy(), 1).Allowed);
        Assert.True(ToolPolicyEvaluator.Evaluate(Call("Glob", new { pattern = "**/*~" }), Policy(), 1).Allowed);
    }
}
