using Autopilot.Core.Mcp;

namespace Autopilot.Core.Tests.Mcp;

public class McpEnvironmentTests
{
    [Theory]
    [InlineData("${DB_URL}", "value")]
    [InlineData("${AUTOPILOT_TOKEN}", "")]
    [InlineData("${ANTHROPIC_API_KEY}", "")]
    [InlineData("${anthropic_api_key}", "")]
    [InlineData("x-${AUTOPILOT_TOKEN:-none}-${DB_URL}", "x-none-value")]
    public void A_name_that_is_never_passed_to_a_child_counts_as_unset(string text, string expected) =>
        Assert.Equal(expected, McpEnvironment.Expand(text, _ => "value"));

    [Fact]
    public void Such_a_name_is_reported_as_unset() =>
        Assert.Equal(["AUTOPILOT_TOKEN"], McpEnvironment.Unset("${DB_URL} ${AUTOPILOT_TOKEN} ${ANTHROPIC_X:-d}", _ => "value"));
}
