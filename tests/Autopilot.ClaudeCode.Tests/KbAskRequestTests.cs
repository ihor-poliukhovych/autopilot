using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Policy;

namespace Autopilot.ClaudeCode.Tests;

/// <summary>The run the Ask box starts (task 728): Sonnet, only kb_search and kb_read, nothing writable, every other tool denied.</summary>
public class KbAskRequestTests
{
    private static readonly ClaudeRunFiles Files = ClaudeRunFiles.For(Path.Combine(Path.GetTempPath(), "ask-run"));
    private static readonly McpServerSpec Server = new("autopilot", ["mcp", "kb", "--project", "demo"]);

    private static AgentRunRequest Request() =>
        new KbAsk(new NoRunner(), Server).BuildRequest("Why does the gate build on a clean checkout?", Path.Combine(Path.GetTempPath(), "repo"), Path.Combine(Path.GetTempPath(), "ask-run"));

    private static string? ValueOf(IReadOnlyList<string> args, string flag)
    {
        var i = args.ToList().IndexOf(flag);
        return i >= 0 && i + 1 < args.Count ? args[i + 1] : null;
    }

    [Fact]
    public void The_request_is_a_Sonnet_run_with_only_the_kb_search_and_kb_read_tools_and_no_writable_path()
    {
        var request = Request();

        Assert.Equal("sonnet", request.Model);
        Assert.Equal("sonnet", request.RoleConfig.Model);
        Assert.Equal(["mcp__kb__kb_search", "mcp__kb__kb_read"], request.RoleConfig.AllowedTools);
        Assert.Empty(request.WritablePaths);
        Assert.Empty(request.RoleConfig.AllowedCommands);
        Assert.False(request.RoleConfig.CanChangeFiles);
        Assert.Equal(20, request.RoleConfig.MaxToolCalls);
        Assert.Equal(["kb"], request.McpServers!.Keys);
        Assert.Null(request.ReadableFiles);
        Assert.Null(request.ExtraFolders);
        Assert.StartsWith("Question: Why does the gate build", request.Prompt);
    }

    [Fact]
    public void The_command_line_names_Sonnet_and_allows_no_built_in_tool_and_no_other_tool()
    {
        var args = ClaudeArgumentBuilder.Build(Request(), Files, TestData.Options(maxTurns: 20));

        Assert.Equal("sonnet", ValueOf(args, "--model"));
        Assert.Equal("mcp__kb__kb_search,mcp__kb__kb_read", ValueOf(args, "--allowedTools"));
        Assert.Equal(string.Empty, ValueOf(args, "--tools"));
        var denied = ValueOf(args, "--disallowedTools")!.Split(',');
        Assert.Contains("WebFetch", denied);
        Assert.Contains("WebSearch", denied);
        Assert.Equal("dontAsk", ValueOf(args, "--permission-mode"));
        Assert.Equal("20", ValueOf(args, "--max-turns"));
        Assert.DoesNotContain("--no-session-persistence", args);
        Assert.True(Guid.TryParse(ValueOf(args, "--session-id"), out _));
        Assert.Contains("--strict-mcp-config", args);
    }

    [Theory]
    [InlineData("mcp__kb__kb_search", true)]
    [InlineData("mcp__kb__kb_read", true)]
    [InlineData("mcp__kb__kb_list", false)]
    [InlineData("mcp__kb__kb_propose", false)]
    [InlineData("mcp__other__anything", false)]
    [InlineData("Read", false)]
    [InlineData("Grep", false)]
    [InlineData("Glob", false)]
    [InlineData("Edit", false)]
    [InlineData("Write", false)]
    [InlineData("Bash", false)]
    [InlineData("WebFetch", false)]
    [InlineData("WebSearch", false)]
    public void The_policy_hook_allows_only_the_two_kb_tools(string tool, bool allowed)
    {
        var policy = ClaudeRunFileWriter.BuildPolicy(Request(), Files);
        var call = new ToolCall(tool, JsonDocument.Parse("""{"query":"gate","path":"docs/adr/0001.md","file_path":"x.md","command":"ls"}""").RootElement.Clone());

        Assert.Equal(allowed, ToolPolicyEvaluator.Evaluate(call, policy, 1).Allowed);
    }

    private sealed class NoRunner : IAgentRunner
    {
        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct) => throw new InvalidOperationException("no run in this test");
    }
}
