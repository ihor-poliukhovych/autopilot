namespace Autopilot.ClaudeCode.Tests.Hidden;

/// <summary>Hidden acceptance test of case c02: an agent run never loads or writes a person's Claude Code auto-memory.</summary>
public sealed class AutoMemoryOffTests
{
    [Theory]
    [InlineData("0")]
    [InlineData("")]
    [InlineData(null)]
    public void An_agent_run_has_auto_memory_off_whatever_the_own_environment_and_pass_environment_say(string? own)
    {
        var environment = new Dictionary<string, string?> { ["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = own };

        ClaudeEnvironment.ApplyForRun(environment, ["CLAUDE_CODE_DISABLE_AUTO_MEMORY"], new Autopilot.Core.AgentEnvironment("/tmp/bin", "/tmp/autopilot"));

        Assert.Equal("1", environment["CLAUDE_CODE_DISABLE_AUTO_MEMORY"]);
    }

    [Fact]
    public void Auto_memory_is_off_also_when_the_environment_does_not_name_it()
    {
        var environment = new Dictionary<string, string?>();

        ClaudeEnvironment.ApplyForRun(environment, [], new Autopilot.Core.AgentEnvironment("/tmp/bin", "/tmp/autopilot"));

        Assert.Equal("1", environment["CLAUDE_CODE_DISABLE_AUTO_MEMORY"]);
    }
}
