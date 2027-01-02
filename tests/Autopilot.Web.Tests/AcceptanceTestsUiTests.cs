using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>Acceptance tests (AT) on the task page and in the new task and edit task forms (task 601). No status is shown yet.</summary>
public sealed class AcceptanceTestsUiTests
{
    private static string[] Strings(JsonElement e) => [.. e.EnumerateArray().Select(x => x.GetString()!)];

    [Fact]
    public void The_task_page_shows_the_story_then_one_row_per_AT_and_the_triage_criteria_in_their_own_list_marked_from_triage()
    {
        if (TasksHarness.Run("at-page") is not { } r) return;
        Assert.Equal("As a user I want X.", r.GetProperty("story").GetString());
        Assert.Equal(["1given a, when b, then cnot checked yet", "2given d, when e, then fnot checked yet"], Strings(r.GetProperty("at")));
        Assert.Equal(["1It builds", "2It has tests"], Strings(r.GetProperty("triage")));
        Assert.Equal(["from triage"], Strings(r.GetProperty("tags"))); // said once, in the title
        Assert.Equal(0, r.GetProperty("empty").GetInt32());
    }

    [Fact]
    public void A_task_without_AT_shows_an_empty_state_and_no_list()
    {
        if (TasksHarness.Run("at-empty") is not { } r) return;
        Assert.Single(Strings(r.GetProperty("empty")));
        Assert.Contains("No acceptance tests", Strings(r.GetProperty("empty"))[0]);
        Assert.Equal(0, r.GetProperty("lists").GetInt32());
        Assert.Equal(0, r.GetProperty("triage").GetInt32());
        Assert.Equal("Split of 178, part 3.", r.GetProperty("story").GetString());
    }

    [Fact]
    public void The_edit_form_loads_the_AT_into_its_field_and_the_story_field_has_no_section_and_saving_writes_the_lines()
    {
        if (TasksHarness.Run("at-edit") is not { } r) return;
        var loaded = r.GetProperty("loaded");
        Assert.Equal("Story text.", loaded.GetProperty("story").GetString());
        Assert.Equal("given a, when b, then c", loaded.GetProperty("at").GetString());
        Assert.Contains("Acceptance tests (optional)", loaded.GetProperty("label").GetString());
        Assert.Equal("given X, when Y, then Z", loaded.GetProperty("hint").GetString());
        Assert.Equal("Story text.\n\n## Acceptance tests\n\n- given 1, when 2, then 3\n- given 4, when 5, then 6", r.GetProperty("withAt").GetString());
        Assert.Equal("Story text.", r.GetProperty("without").GetString());
    }

    [Fact]
    public void The_new_task_form_has_the_optional_field_and_an_empty_field_gives_a_body_without_the_section()
    {
        if (TasksHarness.Run("at-new") is not { } r) return;
        Assert.Contains("Acceptance tests (optional)", r.GetProperty("fields").GetProperty("label").GetString());
        Assert.Equal("given X, when Y, then Z", r.GetProperty("fields").GetProperty("hint").GetString());
        Assert.Equal("The story\n\n## Acceptance tests\n\n- given a, when b, then c\n- given d, when e, then f", r.GetProperty("withAt").GetString());
        Assert.Equal("The story", r.GetProperty("without").GetString());
    }

    [Fact]
    public void The_acceptance_helpers_parse_and_compose_like_the_Core_section()
    {
        if (PipelineLiveStepsTests.RunNode("""
            const { parseAcceptance, composeBody, linesToItems } = await import('./acceptance.js');
            const p = parseAcceptance('Intro\n\n## Acceptance tests\n\n- one\n  more\n* two\n\n## Notes\n\nTail');
            const num = parseAcceptance('Story\n\n## Acceptance tests\n\n1. first\n2) second\n+ third');
            const hash = parseAcceptance('Story\n\n## Acceptance tests ##\n\n- a\n- b');
            const crlf = parseAcceptance('Story\r\n\r\n## Acceptance tests\r\n\r\n- a\r\n  cont\r\n- b\r\n\r\n## Tail\r\n\r\nEnd');
            const atEnd = parseAcceptance('## Acceptance tests\n- only');
            const upper = parseAcceptance('Story\n### not it\n## ACCEPTANCE TESTS\n- x');
            console.log(JSON.stringify({ p, num, hash, crlf, atEnd, upper, none: parseAcceptance('Just text'), blank: linesToItems(' a \n\n b\r\n'), empty: composeBody('Story', ''), only: composeBody('', 'x') }));
            """) is not { } v) return;
        Assert.Equal(["first", "second", "third"], Strings(v.GetProperty("num").GetProperty("items")));
        Assert.Equal("Story", v.GetProperty("num").GetProperty("story").GetString());
        Assert.Equal(["a", "b"], Strings(v.GetProperty("hash").GetProperty("items")));
        Assert.Equal("Story", v.GetProperty("hash").GetProperty("story").GetString());
        Assert.Equal(["a cont", "b"], Strings(v.GetProperty("crlf").GetProperty("items")));
        Assert.Equal("Story\n\n## Tail\n\nEnd", v.GetProperty("crlf").GetProperty("story").GetString());
        Assert.Equal(["only"], Strings(v.GetProperty("atEnd").GetProperty("items")));
        Assert.Equal("", v.GetProperty("atEnd").GetProperty("story").GetString());
        Assert.Equal(["x"], Strings(v.GetProperty("upper").GetProperty("items")));
        Assert.Equal("Story\n### not it", v.GetProperty("upper").GetProperty("story").GetString());
        Assert.Equal("Intro\n\n## Notes\n\nTail", v.GetProperty("p").GetProperty("story").GetString());
        Assert.Equal(["one more", "two"], Strings(v.GetProperty("p").GetProperty("items")));
        Assert.Equal(0, v.GetProperty("none").GetProperty("items").GetArrayLength());
        Assert.Equal(["a", "b"], Strings(v.GetProperty("blank")));
        Assert.Equal("Story", v.GetProperty("empty").GetString());
        Assert.Equal("## Acceptance tests\n\n- x", v.GetProperty("only").GetString());
    }

    [Fact]
    public void A_note_or_an_assumed_block_is_story_not_tests_and_the_summary_names_the_run_of_the_results()
    {
        if (PipelineLiveStepsTests.RunNode("""
            const { parseAcceptance, composeBody, resultsSource } = await import('./acceptance.js');
            const note = parseAcceptance('Story\n\n## Acceptance tests\n\n- one\n- two\n\nNotes for the next attempt (pool master):\n- do this\n- and that\n\nMore');
            const assumed = parseAcceptance('Story\n\n## Acceptance tests\n\n- one\n\nAssumed (pool master): option 1\nReason: because\n');
            const saved = composeBody(note.story, note.items);
            console.log(JSON.stringify({ note, assumed, again: parseAcceptance(saved), saved, refused: resultsSource({ at: '2027-01-02T10:30:00Z', published: false }), published: resultsSource({ at: '2027-01-02T10:30:00Z', published: true }), notPublished: resultsSource({ at: '2027-01-02T10:30:00Z', published: false, notPublished: true }) }));
            """) is not { } v) return;
        Assert.Equal(["one", "two"], Strings(v.GetProperty("note").GetProperty("items")));
        Assert.Contains("Notes for the next attempt (pool master):\n- do this\n- and that", v.GetProperty("note").GetProperty("story").GetString());
        Assert.Equal(["one"], Strings(v.GetProperty("assumed").GetProperty("items")));
        Assert.Contains("Assumed (pool master): option 1\nReason: because", v.GetProperty("assumed").GetProperty("story").GetString());
        Assert.Contains("- and that", v.GetProperty("saved").GetString());
        Assert.Equal(["one", "two"], Strings(v.GetProperty("again").GetProperty("items")));
        var refused = v.GetProperty("refused");
        Assert.Contains("refused", refused.GetProperty("title").GetString());
        Assert.Contains("2027-01-02 10:30", refused.GetProperty("title").GetString());
        Assert.Contains("refused", refused.GetProperty("suffix").GetString());
        Assert.Contains("published 2027-01-02 10:30", v.GetProperty("published").GetProperty("title").GetString());
        Assert.Equal("", v.GetProperty("published").GetProperty("suffix").GetString());
        var notPublished = v.GetProperty("notPublished");
        Assert.Equal(" (last run, not published)", notPublished.GetProperty("suffix").GetString());
        Assert.DoesNotContain("refused", notPublished.GetProperty("title").GetString());
        Assert.Contains("not published", notPublished.GetProperty("title").GetString());
    }

    [Fact]
    public void No_status_badge_count_or_result_type_is_added()
    {
        if (TasksHarness.Run("at-page") is not { } r) return;
        var rendered = r.GetProperty("block").GetString()!;
        Assert.Contains("given a, when b, then c", rendered);
        Assert.DoesNotMatch(@"(?i)passed|failed|manual|not covered|AT \d+/\d+", rendered);
        Assert.Equal(0, r.GetProperty("badges").GetInt32());
    }

    [Fact]
    public void The_AT_css_uses_tokens_only_works_in_light_and_dark_and_wraps_on_a_phone()
    {
        var css = WwwrootFiles.Read("app.css");
        var start = css.IndexOf("/* Acceptance tests (task 601)", StringComparison.Ordinal);
        Assert.True(start > 0);
        var block = css[start..css.IndexOf(".task-edit {", start, StringComparison.Ordinal)];
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b|rgba?\(|hsla?\(", block);
        Assert.Contains("var(--raised)", block);
        Assert.Contains("var(--line-soft)", block);
        Assert.Contains("overflow-wrap: anywhere", block);
        Assert.Contains("@media (max-width: 640px)", block);
        foreach (var name in Regex.Matches(block, @"var\((--[\w-]+)").Select(m => m.Groups[1].Value).Distinct())
            Assert.Contains(name + ":", css);
    }
}
