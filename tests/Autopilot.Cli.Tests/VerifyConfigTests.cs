using Autopilot.Core.Config;

namespace Autopilot.Cli.Tests;

public sealed class VerifyConfigTests
{
    [Fact]
    public void A_project_verifies_nothing_by_default()
    {
        var config = ConfigLoader.Parse("{}");

        Assert.Empty(config.Verify.Environments);
        Assert.False(config.Verify.Checks("dev"));
    }

    [Fact]
    public void Environments_are_read_and_matched_without_regard_to_case()
    {
        var config = ConfigLoader.Parse("""{ "verify": { "environments": ["Dev"] } }""");

        Assert.True(config.Verify.Checks("dev"));
        Assert.False(config.Verify.Checks("prod"));
    }

    [Fact]
    public void An_unknown_environment_is_refused_with_the_valid_ones_named()
    {
        var problems = ConfigLoader.Validate(ConfigLoader.Parse("""{ "verify": { "environments": ["dev", "staging"] } }"""));

        Assert.Equal("verify.environments has \"staging\". Use \"dev\" or \"prod\".", Assert.Single(problems));
    }
}
