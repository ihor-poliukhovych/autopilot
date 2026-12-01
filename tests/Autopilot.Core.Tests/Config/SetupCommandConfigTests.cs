using Autopilot.Core.Config;

namespace Autopilot.Core.Tests.Config;

public sealed class SetupCommandConfigTests
{
    [Fact]
    public void Config_with_commands_setup_parses_and_validates()
    {
        var config = ConfigLoader.Parse("""{ "commands": { "setup": "npm ci", "build": "npm run build", "test": "npm test" } }""");

        Assert.Equal("npm ci", config.Commands.Setup);
        Assert.Empty(ConfigLoader.Validate(config));
    }

    [Fact]
    public void Config_without_commands_setup_parses_with_a_null_setup()
    {
        var config = ConfigLoader.Parse("""{ "commands": { "build": "dotnet build", "test": "dotnet test" } }""");

        Assert.Null(config.Commands.Setup);
        Assert.Empty(ConfigLoader.Validate(config));
    }
}
