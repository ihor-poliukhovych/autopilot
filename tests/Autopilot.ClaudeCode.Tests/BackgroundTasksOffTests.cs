namespace Autopilot.ClaudeCode.Tests;

public class BackgroundTasksOffTests
{
    [Fact]
    public void An_agent_run_has_background_tasks_off()
    {
        var environment = new Dictionary<string, string?>();

        ClaudeEnvironment.ApplyForRun(environment);

        Assert.Equal("1", environment["CLAUDE_CODE_DISABLE_BACKGROUND_TASKS"]);
    }

    [Fact]
    public void An_agent_run_has_auto_memory_off_also_with_pass_environment_and_a_set_value()
    {
        var environment = new Dictionary<string, string?> { ["CLAUDE_CODE_DISABLE_AUTO_MEMORY"] = "0" };

        ClaudeEnvironment.ApplyForRun(environment, ["CLAUDE_CODE_DISABLE_AUTO_MEMORY"], new Autopilot.Core.AgentEnvironment("/tmp/bin", "/tmp/autopilot"));

        Assert.Equal("1", environment["CLAUDE_CODE_DISABLE_AUTO_MEMORY"]);
    }

    [Fact]
    public void An_agent_run_has_msbuild_node_reuse_off()
    {
        var environment = new Dictionary<string, string?>();

        ClaudeEnvironment.ApplyForRun(environment);

        Assert.Equal("1", environment["MSBUILDDISABLENODEREUSE"]);
        Assert.Equal("0", environment["DOTNET_CLI_USE_MSBUILD_SERVER"]);
    }
}
