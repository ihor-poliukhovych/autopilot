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
    public void An_agent_run_has_msbuild_node_reuse_off()
    {
        var environment = new Dictionary<string, string?>();

        ClaudeEnvironment.ApplyForRun(environment);

        Assert.Equal("1", environment["MSBUILDDISABLENODEREUSE"]);
        Assert.Equal("0", environment["DOTNET_CLI_USE_MSBUILD_SERVER"]);
    }
}
