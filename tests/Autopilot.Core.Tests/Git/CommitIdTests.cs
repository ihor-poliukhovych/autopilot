using Autopilot.Core.Git;

namespace Autopilot.Core.Tests.Git;

public sealed class CommitIdTests
{
    [Theory]
    [InlineData("0123456789abcdef0123", 12, "0123456789ab")]
    [InlineData("0123456789ab", 12, "0123456789ab")]
    [InlineData("0123456", 12, "0123456")]
    [InlineData("0123456789abcdef", 9, "012345678")]
    [InlineData("0123456789abcdef", 8, "01234567")]
    [InlineData("", 8, "")]
    public void Short_cuts_to_the_length_and_keeps_a_shorter_id_whole(string commit, int length, string expected)
        => Assert.Equal(expected, CommitId.Short(commit, length));
}
