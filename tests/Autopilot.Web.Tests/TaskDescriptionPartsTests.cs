using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Local;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>
/// The Task tab shows the description in parts: what is open, what is folded, and the results of the acceptance tests from
/// the last published run. The splitting itself is in <see cref="TaskSectionsTests"/>.
/// </summary>
public sealed class TaskDescriptionPartsTests
{
    private const string Touch = "(pointer: coarse), (max-width: 640px)";

    private static string[] Strings(JsonElement e) => [.. e.EnumerateArray().Select(x => x.GetString()!)];

    [Fact]
    public void A_row_a_person_opened_stays_open_after_a_refresh_and_the_comments_stay_last()
    {
        if (TasksHarness.Run("desc-parts") is not { } r) return;
        string[] order = ["task-body", "at-block", "desc-fold"];
        var first = r.GetProperty("first");
        Assert.Equal(["›Build2 items false until-found", "›Limits false until-found", "›Criteria from triage1 item false until-found"], Strings(first.GetProperty("rows")));
        Assert.Equal(order, Strings(first.GetProperty("order"))[..3]);
        Assert.Equal(4, first.GetProperty("order").GetArrayLength());
        Assert.StartsWith("Intro.Mockup", first.GetProperty("body").GetString());

        var after = r.GetProperty("after");
        Assert.True(after.GetProperty("refreshed").GetBoolean());
        Assert.Equal(1, after.GetProperty("reads").GetInt32());
        Assert.True(after.GetProperty("redrawn").GetBoolean());
        Assert.Equal(["›Build2 items false until-found", "›Limits true shown", "›Criteria from triage1 item false until-found"], Strings(after.GetProperty("rows")));
        Assert.Equal(Strings(first.GetProperty("order")), Strings(after.GetProperty("order")));
    }

    [Fact]
    public void The_page_shows_each_stored_result_on_the_test_with_the_same_text_and_none_on_a_changed_test()
    {
        if (TasksHarness.Run("desc-parts") is not { } r) return;
        Assert.Equal(["✓onepassed", "✕twofailed", "3threecheck by hand", "4fournot covered by a test", "5fivenot checked yet"], Strings(r.GetProperty("tests")));
        Assert.Equal("1 of 5 passed, 1 failed (test 2), 1 to check by hand, 1 not covered by a test, 1 not checked yet", r.GetProperty("summary").GetString());
        Assert.Equal(["T.One", "T.Two", "Look at it.", null, null], r.GetProperty("reasons").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void Results_are_matched_by_text_and_two_tests_with_one_text_take_one_result_each()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { statesOf, testsSummary } = await import('./descsections.js');
            const of = (items, results) => statesOf(items, results).map(s => s && s.state);
            console.log(JSON.stringify({ spaces: of(['a  b'], [{ text: 'a b', status: 'passed' }]), twice: of(['a', 'a', 'a'], [{ text: 'a', status: 'passed' }, { text: 'a', status: 'failed' }]),
              changed: of(['A new'], [{ text: 'A', status: 'passed' }]), none: of(['a'], undefined), manual: testsSummary(2, [{ state: 'manual' }, { state: 'not-covered' }]) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["passed"], Strings(v.GetProperty("spaces")));
        Assert.Equal(["passed", "failed", null], v.GetProperty("twice").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(JsonValueKind.Null, v.GetProperty("changed")[0].ValueKind);
        Assert.Equal(JsonValueKind.Null, v.GetProperty("none")[0].ValueKind);
        Assert.Equal("0 of 2 passed, 1 to check by hand, 1 not covered by a test", v.GetProperty("manual").GetString());
    }

    [Fact]
    public async Task The_task_detail_returns_the_results_of_the_last_published_run_with_the_text_of_each_test()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "Export", body = "Story\n\n## Acceptance tests\n\n- one\n- two" });
        var (_, before) = await ui.GetAsync("/api/projects/demo/tasks/1");
        Assert.Equal(0, before.GetProperty("acceptanceResults").GetArrayLength());

        var item = LocalTaskWorkItemSource.ToItem(new LocalTaskService(ui.Workspace, "demo").Get(1)!);
        var evidence = new Evidence("1", null, new SelfReview("Done.", ["T.One"], []), new ReviewResult(ReviewVerdict.Approve, []),
            [new AtResult("one", AtStatus.Passed, "T.One"), new AtResult("two", AtStatus.Manual, "Look at it."), new AtResult("three", AtStatus.NotCovered)]);
        var folder = ProjectPaths.RunFolder(ui.RepoFolder, item.Id, ui.Workspace.ProjectFolder("demo"));
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "evidence.json"), JsonSerializer.Serialize(evidence, Autopilot.Core.Config.ConfigLoader.JsonOptions));

        var (_, detail) = await ui.GetAsync("/api/projects/demo/tasks/1");
        Assert.Equal(["one|passed|T.One", "two|manual|Look at it.", "three|not-covered|"],
            detail.GetProperty("acceptanceResults").EnumerateArray().Select(x => $"{x.GetProperty("text").GetString()}|{x.GetProperty("status").GetString()}|{x.GetProperty("detail").GetString()}"));
    }

    [Fact]
    public async Task The_task_detail_returns_the_results_of_a_newer_refused_run_and_says_it_was_refused()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "Export", body = "Story\n\n## Acceptance tests\n\n- one" });
        var folder = ProjectPaths.RunFolder(ui.RepoFolder, "1", ui.Workspace.ProjectFolder("demo"));
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "evidence.json"), "{\"acceptanceTestResults\":[{\"acceptanceTest\":\"one\",\"status\":\"passed\"}]}");
        var (_, published) = await ui.GetAsync("/api/projects/demo/tasks/1");
        Assert.True(published.GetProperty("acceptanceRun").GetProperty("published").GetBoolean());

        var at = new DateTimeOffset(2999, 1, 2, 10, 30, 0, TimeSpan.Zero);
        AtResultReader.WriteRefused(folder, [new AtResult("one", AtStatus.Failed, "T.One")], at);

        var (_, detail) = await ui.GetAsync("/api/projects/demo/tasks/1");
        var result = Assert.Single(detail.GetProperty("acceptanceResults").EnumerateArray());
        Assert.Equal("one|failed|T.One", $"{result.GetProperty("text").GetString()}|{result.GetProperty("status").GetString()}|{result.GetProperty("detail").GetString()}");
        Assert.False(detail.GetProperty("acceptanceRun").GetProperty("published").GetBoolean());
        Assert.Equal(at, detail.GetProperty("acceptanceRun").GetProperty("at").GetDateTimeOffset());
    }

    [Fact]
    public void The_summary_line_names_the_run_of_the_results_and_its_tooltip_has_the_local_time()
    {
        if (TasksHarness.Run("at-run") is not { } r) return;
        Assert.Equal(["1 of 1 passed (last run, refused)", "Results of the run of 3 Jan 08:30, which was refused and not published"], Strings(r.GetProperty("refused")));
        Assert.Equal(["1 of 1 passed (published run)", "Results of the run published 3 Jan 08:30"], Strings(r.GetProperty("published")));
        Assert.Equal(["none of 1 checked yet", "Results of the last run"], Strings(r.GetProperty("none")));
    }

    [Fact]
    public void A_description_with_only_folded_parts_draws_no_empty_box_and_only_an_empty_one_says_No_description()
    {
        if (TasksHarness.Run("desc-all-folded") is not { } folded || TasksHarness.Run("desc-blank") is not { } blank) return;
        Assert.Equal(0, folded.GetProperty("boxes").GetInt32());
        Assert.Empty(Strings(folded.GetProperty("none")));
        Assert.Equal(["›Build1 item"], Strings(folded.GetProperty("rows")));
        Assert.Equal(0, blank.GetProperty("boxes").GetInt32());
        Assert.Equal(["No description."], Strings(blank.GetProperty("none")));
    }

    [Fact]
    public void A_section_is_open_only_when_its_text_draws_a_picture_or_a_file_preview()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { splitSections } = await import('./descsections.js');
            const image = '![x](attachment:' + 'a'.repeat(32) + '.png)';
            const parts = { stored: image, tracker: '![x](https://dev.azure.com/org/p/_apis/wit/attachments/1?fileName=a.png)', file: '- [m](docs/mockups/a.html)',
              remote: '![x](https://example.com/a.png)', fence: '```\n' + image + '\n[m](docs/a.html)\n```', code: 'Write `' + image + '` there.', outside: '[m](../a.html)', text: '[m](docs/a.md)' };
            const s = splitSections(Object.entries(parts).map(([k, v]) => `## ${k}\n\n${v}\n`).join('\n'));
            console.log(JSON.stringify(s.sections.filter(x => x.open).map(x => x.title)));
            """);
        if (r is not { } v) return;
        Assert.Equal(["stored", "tracker", "file"], Strings(v));
    }

    [Fact]
    public void A_section_title_keeps_its_inline_code_and_has_no_link()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { descriptionParts } = await import('./descsections.js');
            const title = 'Build `web/src` [here](https://example.com)';
            const p = descriptionParts(`## ${title}\n\ntext\n\n## ${title}\n\n![x](attachment:${'a'.repeat(32)}.png)`, { render: () => [] });
            const look = e => ({ text: text(e), code: find(e, x => x.tag === 'code').map(text), links: find(e, x => x.tag === 'a').length });
            console.log(JSON.stringify([look(find(p.fold, e => has(e, 'desc-fold-title'))[0]), look(find(p.open[0], e => e.tag === 'h3')[0])]));
            """);
        if (r is not { } v) return;
        foreach (var title in v.EnumerateArray())
        {
            Assert.Equal("Build web/src here", title.GetProperty("text").GetString());
            Assert.Equal(["web/src"], Strings(title.GetProperty("code")));
            Assert.Equal(0, title.GetProperty("links").GetInt32());
        }
    }

    [Fact]
    public void Folded_text_is_left_to_the_browsers_search_and_its_padding_is_on_the_inner_element()
    {
        var css = CssSheet.Load();
        Assert.Equal("none !important", css.Value("[hidden]:not([hidden=\"until-found\"])", "display"));
        Assert.False(css.Has("[hidden]"));
        Assert.Empty(css.Where(s => s.EndsWith(".desc-fold-body", StringComparison.Ordinal)));
        Assert.NotNull(css.Value(".desc-fold-in", "padding"));
    }

    [Fact]
    public void A_folded_row_has_the_touch_height_on_a_touch_screen()
    {
        var css = CssSheet.Load();
        Assert.Equal("36px", css.Value(".bt.desc-fold-head", "min-height"));
        Assert.Equal("var(--h-touch)", css.Value(":root .bt.desc-fold-head", "min-height", Touch));
        // A rule for the open row would weigh as much as the touch rule and, being later in the file, would win over it.
        Assert.Empty(css.Where(s => s.Contains(".bt.desc-fold-head[", StringComparison.Ordinal)));
    }

    [Fact]
    public void Only_text_has_the_reading_width_and_not_the_box_around_mockups_and_tables()
    {
        var limited = CssSheet.Load().Rules.Where(r => r.Get("max-width") == "75ch").SelectMany(r => r.Selectors).ToList();
        Assert.Equal([":is(.task-body, .desc-fold) .desc-md :is(p, li, h1, h2, h3, h4, h5, h6):not(:has(.desc-mockup))", ".at-list.ol .at-row > :nth-child(2)"], limited);
    }
}
