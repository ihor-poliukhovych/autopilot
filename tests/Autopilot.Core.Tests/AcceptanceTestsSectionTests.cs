using Autopilot.Core.Tasks;

namespace Autopilot.Core.Tests;

public sealed class AcceptanceTestsSectionTests
{
    [Fact]
    public void Parse_returns_the_bullets_in_order_and_the_story_without_the_section()
    {
        var body = "As a user I want X.\n\n## Acceptance tests\n\n- given A, when B, then C\n- second one\n* third one\n";

        var (story, items) = AcceptanceTestsSection.Parse(body);

        Assert.Equal("As a user I want X.", story);
        Assert.Equal(["given A, when B, then C", "second one", "third one"], items);
    }

    [Fact]
    public void Parse_keeps_text_after_the_section()
    {
        var (story, items) = AcceptanceTestsSection.Parse("Story\n\n## Acceptance tests\n- one\n\n## Notes\nSome notes");

        Assert.Equal(["one"], items);
        Assert.Equal("Story\n\n## Notes\nSome notes", story);
    }

    [Fact]
    public void Body_without_the_section_gives_no_AT_and_the_same_text()
    {
        var (story, items) = AcceptanceTestsSection.Parse("Just a description\n- a bullet");

        Assert.Empty(items);
        Assert.Equal("Just a description\n- a bullet", story);
        Assert.Empty(AcceptanceTestsSection.Parse(null).Items);
    }

    [Fact]
    public void Render_and_parse_round_trip_without_losing_or_reordering_items()
    {
        IReadOnlyList<string> items = ["z last alphabetically", "a first", "given X, when Y, then Z"];

        var body = AcceptanceTestsSection.Compose("The story", items);
        var (story, parsed) = AcceptanceTestsSection.Parse(body);

        Assert.Equal("The story", story);
        Assert.Equal(items, parsed);
        Assert.Equal(AcceptanceTestsSection.Render(items), AcceptanceTestsSection.Render(parsed));
        Assert.Equal(string.Empty, AcceptanceTestsSection.Render([]));
    }
}
