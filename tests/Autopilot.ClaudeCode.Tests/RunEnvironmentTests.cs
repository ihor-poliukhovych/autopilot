using Autopilot.Core;

namespace Autopilot.ClaudeCode.Tests;

/// <summary>The environment a run adds to its child: the build folder first on PATH and the AUTOPILOT variable.</summary>
public sealed class RunEnvironmentTests
{
    [Fact]
    public void The_build_folder_goes_first_on_path_and_autopilot_holds_the_full_path()
    {
        var env = new Dictionary<string, string?> { ["Path"] = "old" };

        ClaudeEnvironment.AddRunEnvironment(env, new AgentEnvironment("build", "build/autopilot"));

        Assert.Equal("build" + Path.PathSeparator + "old", env["Path"]);
        Assert.Equal("build/autopilot", env["AUTOPILOT"]);
    }

    [Fact]
    public void The_workspace_root_is_passed_as_autopilot_workspace()
    {
        var env = new Dictionary<string, string?> { ["PATH"] = "old" };

        ClaudeEnvironment.AddRunEnvironment(env, new AgentEnvironment("build", "build/autopilot", "/ws"));

        Assert.Equal("/ws", env["AUTOPILOT_WORKSPACE"]);
    }

    [Fact]
    public void No_environment_changes_nothing()
    {
        var env = new Dictionary<string, string?> { ["PATH"] = "old" };

        ClaudeEnvironment.AddRunEnvironment(env, null);

        Assert.Equal(["PATH"], env.Keys);
        Assert.Equal("old", env["PATH"]);
    }
}
