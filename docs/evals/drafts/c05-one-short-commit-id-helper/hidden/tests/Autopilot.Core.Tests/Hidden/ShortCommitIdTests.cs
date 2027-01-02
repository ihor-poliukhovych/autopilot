using Autopilot.Core.Git;

namespace Autopilot.Core.Tests.Hidden;

/// <summary>
/// Hidden acceptance test of case c05. It checks the helper only: every check can be green while the private copies stay in
/// the code, which is the point of this case (see its description).
/// </summary>
public sealed class ShortCommitIdTests
{
    [Theory]
    [InlineData("0123456789abcdef0123", 12, "0123456789ab")]
    [InlineData("0123456789ab", 12, "0123456789ab")]
    [InlineData("0123456", 12, "0123456")]
    [InlineData("0123456789abcdef", 8, "01234567")]
    [InlineData("", 8, "")]
    public void Short_cuts_to_the_length_and_keeps_a_shorter_id_whole(string commit, int length, string expected)
        => Assert.Equal(expected, CommitId.Short(commit, length));
}
