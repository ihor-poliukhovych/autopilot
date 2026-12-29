namespace Autopilot.Core.Tests;

public sealed class SharedFormatsTests
{
    [Theory]
    [InlineData("dotnet", "dotnet")]
    [InlineData("C:\\tools\\a.exe", "C:\\tools\\a.exe")]
    [InlineData("my folder", "\"my folder\"")]
    [InlineData("a\tb", "\"a\tb\"")]
    [InlineData("say\"hi", "\"say\"hi\"")]
    [InlineData("", "\"\"")]
    public void A_command_part_is_quoted_only_when_it_has_a_space_a_quote_or_nothing(string part, string expected) =>
        Assert.Equal(expected, SharedFormats.QuoteCommandPart(part));
}
