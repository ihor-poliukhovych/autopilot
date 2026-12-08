using Autopilot.Core.Pool;

namespace Autopilot.ClaudeCode.Tests;

public sealed class HostFailureParserTests
{
    [Theory]
    [InlineData(-1073741502, true)]
    [InlineData(-1073741510, true)]
    [InlineData(1, false)]
    [InlineData(128, false)]
    public void A_claude_exit_with_no_output_is_a_host_failure_only_for_the_two_codes_and_says_so(int code, bool host)
    {
        var result = ClaudeResultParser.Parse("", "", code, TimeSpan.Zero, false);

        Assert.Equal(host, HostFailures.IsText(result.Error));
        Assert.Equal(host, result.Error!.Contains("stopped by Windows (console closed or Ctrl+C), not by the task", StringComparison.Ordinal));
    }
}
