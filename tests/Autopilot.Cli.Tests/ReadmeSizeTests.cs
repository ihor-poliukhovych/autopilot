namespace Autopilot.Cli.Tests;

/// <summary>
/// The README is the front page: it must fit about one screen. Detail belongs in docs/, linked from the README.
/// </summary>
public sealed class ReadmeSizeTests
{
    private const int MaxLines = 120;

    [Fact]
    public void Readme_has_at_most_120_lines()
    {
        var lines = ReadmeAgentSectionTests.ReadmeText().TrimEnd().Split('\n').Length;
        Assert.True(lines <= MaxLines,
            $"README.md has {lines} lines; the limit is {MaxLines}. Move detail to a file in docs/ and link to it from the README.");
    }
}
