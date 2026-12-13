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
    public void The_deployed_commit_command_is_an_optional_map_and_bad_keys_or_empty_lists_are_reported()
    {
        Assert.Empty(ConfigLoader.Parse("{}").Verify.DeployedCommitCommand);
        var good = ConfigLoader.Parse("""{ "verify": { "environments": ["dev"], "deployedCommitCommand": { "dev": ["scripts/version.sh", "--short"] } } }""");
        Assert.Equal(["scripts/version.sh", "--short"], good.Verify.DeployedCommitCommand["dev"]);
        Assert.Empty(ConfigLoader.Validate(good));

        var bad = ConfigLoader.Validate(ConfigLoader.Parse("""{ "verify": { "deployedCommitCommand": { "staging": ["x"], "prod": [] } } }"""));
        Assert.Equal(2, bad.Count);
        Assert.Contains(bad, p => p.Contains("\"staging\"", StringComparison.Ordinal));
        Assert.Contains(bad, p => p.Contains("verify.deployedCommitCommand.prod", StringComparison.Ordinal));
    }

    [Fact]
    public void An_unknown_environment_is_refused_with_the_valid_ones_named()
    {
        var problems = ConfigLoader.Validate(ConfigLoader.Parse("""{ "verify": { "environments": ["dev", "staging"] } }"""));

        Assert.Equal("verify.environments has \"staging\". Use \"dev\" or \"prod\".", Assert.Single(problems));
    }
}
