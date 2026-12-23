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
    public void A_master_answer_after_the_list_is_story_not_a_test_and_the_triage_prompt_shows_it()
    {
        // Issue #870: the answer lines used to be dropped, so the next triage asked the same question again.
        var original = "Story\n\n## Acceptance tests\n\n- one\n- two";
        IReadOnlyList<string> options = ["first", "second"];
        var answer = Autopilot.Core.Pool.MasterGuard.AnswerLine(new Autopilot.Core.Pool.MasterAnswer(true, 2, "", "because", "other", true), "because", options);
        var body = original + "\n\n" + answer;

        var (story, items) = AcceptanceTestsSection.Parse(body);

        Assert.Equal(["one", "two"], items);
        Assert.Contains("Answer: option 2 (pool master)", story, StringComparison.Ordinal);
        Assert.Contains("Reason: because", story, StringComparison.Ordinal);
        Assert.Contains("Decided (pool master): option 2 — second", story, StringComparison.Ordinal);
        Assert.Contains("Decided (pool master): option 2 — second",
            Autopilot.Core.Prompts.PromptLibrary.TriagePrompt(new Autopilot.Core.WorkItem("1", "T", body, [])), StringComparison.Ordinal);
        Assert.Equal(original, Autopilot.Core.Pool.MasterGuard.RetractAnswers(body));
        var person = AcceptanceTestsSection.Parse("Story\n\n## Acceptance tests\n- one\n\n## Answer from a person\nok");
        Assert.Equal(["one"], person.Items);
        Assert.Equal("Story\n\n## Answer from a person\nok", person.Story);
    }

    [Fact]
    public void A_master_note_with_bullets_after_the_tests_is_story_not_tests()
    {
        var prefix = Autopilot.Core.Pool.PipelinePoolTasks.NextAttemptNotePrefix;
        var body = "Story\n\n## Acceptance tests\n\n- one\n- two\n\n" + prefix + "\n- Never delete or rewrite existing test files\n- Run the full test suite first";

        var (story, items) = AcceptanceTestsSection.Parse(body);

        Assert.Equal(["one", "two"], items);
        Assert.Equal("Story\n\n" + prefix + "\n- Never delete or rewrite existing test files\n- Run the full test suite first", story);

        var oneLine = AcceptanceTestsSection.Parse("S\n\n## Acceptance tests\n- one\n\n" + prefix + " be careful");
        Assert.Equal(["one"], oneLine.Items);
        Assert.Equal("S\n\n" + prefix + " be careful", oneLine.Story);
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
