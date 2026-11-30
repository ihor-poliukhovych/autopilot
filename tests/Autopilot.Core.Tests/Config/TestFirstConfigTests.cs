using Autopilot.Core.Config;

namespace Autopilot.Core.Tests.Config;

public sealed class TestFirstConfigTests
{
    [Fact]
    public void Default_is_on_with_a_test_command_and_a_test_path()
    {
        var config = new AutopilotConfig();

        Assert.Null(config.PipelineTestFirst);
        Assert.True(config.TestFirst);
    }

    [Fact]
    public void Default_is_off_without_a_test_command()
    {
        var config = new AutopilotConfig { Commands = new CommandsConfig { Test = "" } };

        Assert.False(config.TestFirst);
    }

    [Fact]
    public void Default_is_off_without_a_test_path()
    {
        var config = new AutopilotConfig { Gate = new GateConfig { TestPaths = [] } };

        Assert.False(config.TestFirst);
    }

    [Fact]
    public void Explicit_value_overrides_the_default_both_ways()
    {
        Assert.False(new AutopilotConfig { PipelineTestFirst = false }.TestFirst);
        Assert.True(new AutopilotConfig
        {
            PipelineTestFirst = true,
            Commands = new CommandsConfig { Test = "" },
            Gate = new GateConfig { TestPaths = [] },
        }.TestFirst);
    }

    [Fact]
    public void Reads_from_the_json_key()
    {
        Assert.False(ConfigLoader.Parse("""{ "pipeline.testFirst": false }""").TestFirst);
        Assert.True(ConfigLoader.Parse("""{ "pipeline.testFirst": true, "gate": { "testPaths": [] } }""").TestFirst);
        Assert.True(ConfigLoader.Parse("{}").TestFirst);
    }
}
