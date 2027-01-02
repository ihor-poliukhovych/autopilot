using Autopilot.Core.Pool;

namespace Autopilot.ClaudeCode.Tests.Hidden;

/// <summary>Hidden acceptance test of case c03: an agent that ends with exit code 137 was killed from outside, a host failure.</summary>
public sealed class AgentKilledFromOutsideTests
{
    [Fact]
    public void Exit_code_137_is_a_host_failure_and_an_ordinary_failure_and_a_time_limit_are_not()
    {
        var killed = ClaudeResultParser.Parse("", "", 137, TimeSpan.Zero, false).Error;
        var failed = ClaudeResultParser.Parse("", "", 1, TimeSpan.Zero, false).Error;

        Assert.True(HostFailures.IsText(killed));
        Assert.False(HostFailures.IsText(failed));
        Assert.False(HostFailures.IsText(AgentTimeout.Message(TimeSpan.FromMinutes(60))));
    }

    [Fact]
    public void The_failure_text_of_a_kill_from_outside_says_that_autopilot_did_not_end_the_agent()
    {
        var killed = ClaudeResultParser.Parse("", "", 137, TimeSpan.Zero, false).Error;

        Assert.Contains("Autopilot did not end it", killed, StringComparison.Ordinal);
    }
}
