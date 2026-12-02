using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Policy;

namespace Autopilot.ClaudeCode.Tests;

/// <summary>Each capability <see cref="ClaudeCodeRunner"/> declares has a test that shows the behaviour behind it, and the ones it does not have stay undeclared.</summary>
public class ClaudeRunnerCapabilityTests
{
    private static readonly ClaudeRunFiles Files = ClaudeRunFiles.For(Path.Combine(Path.GetTempPath(), "run"));

    private static IAgentRunner Runner => new ClaudeCodeRunner(TestData.Options());

    [Fact]
    public void The_runner_declares_exactly_what_it_does()
    {
        Assert.Equal(
            AgentCapabilities.Resume | AgentCapabilities.ReportsTokens | AgentCapabilities.EnforcesToolAllowList | AgentCapabilities.ReadOnlyRun,
            Runner.Capabilities);
    }

    [Fact]
    public void Streaming_is_not_declared_because_the_runner_reads_one_json_result()
    {
        var args = ClaudeArgumentBuilder.Build(TestData.Request(), Files, TestData.Options());

        Assert.False(Runner.Capabilities.HasFlag(AgentCapabilities.Streaming));
        Assert.Equal("json", args[args.ToList().IndexOf("--output-format") + 1]);
        Assert.DoesNotContain("stream-json", args);
    }

    [Fact]
    public void Resume_passes_the_stored_session_to_the_cli()
    {
        var request = TestData.Request() with { SessionId = "0f8fad5b-d9cb-469f-a165-70867728950e", ResumeSession = true };

        var args = ClaudeArgumentBuilder.Build(request, Files, TestData.Options());

        Assert.True(Runner.Capabilities.HasFlag(AgentCapabilities.Resume));
        Assert.Equal(request.SessionId, args[args.ToList().IndexOf("--resume") + 1]);
    }

    [Fact]
    public void Tokens_come_from_the_cli_usage_of_a_recorded_output()
    {
        var result = ClaudeResultParser.Parse(TestData.Fixture("result-success.json"), "", 0, TimeSpan.FromSeconds(1), false);

        Assert.True(Runner.Capabilities.HasFlag(AgentCapabilities.ReportsTokens));
        Assert.NotEqual(TokenUsage.Zero, result.Usage);
    }

    [Fact]
    public void The_tool_allow_list_reaches_the_cli_and_the_hook_policy()
    {
        var role = RoleConfig.TriageDefault with { AllowedTools = ["Read", "Grep"] };
        var request = TestData.Request(role);

        var args = ClaudeArgumentBuilder.Build(request, Files, TestData.Options());

        Assert.True(Runner.Capabilities.HasFlag(AgentCapabilities.EnforcesToolAllowList));
        Assert.Equal("Read,Grep", args[args.ToList().IndexOf("--tools") + 1]);
        Assert.Equal("Read,Grep", args[args.ToList().IndexOf("--allowedTools") + 1]);
        Assert.Equal("dontAsk", args[args.ToList().IndexOf("--permission-mode") + 1]);
    }

    [Theory]
    [InlineData("Edit")]
    [InlineData("Write")]
    public void A_run_without_writable_paths_cannot_write_any_file(string tool)
    {
        string dir = TestData.NewTempDirectory();
        var policy = new ToolPolicy(
            AgentRole.Reviewer, dir, ["Read", tool], [], [], [], 10, Path.Combine(dir, "count"));
        var input = JsonSerializer.SerializeToElement(new { file_path = Path.Combine(dir, "src", "a.cs") });

        var decision = ToolPolicyEvaluator.Evaluate(new ToolCall(tool, input), policy, 1);

        Assert.True(Runner.Capabilities.HasFlag(AgentCapabilities.ReadOnlyRun));
        Assert.False(decision.Allowed, decision.Reason);
    }
}
