namespace Autopilot.Web.Tests;

/// <summary>Task 652: the task page's Acceptance tests, Criteria and Comments sections.</summary>
public sealed class TaskSectionsTests
{
    private static string[] Strings(System.Text.Json.JsonElement e) => e.EnumerateArray().Select(x => x.GetString()!).ToArray();

    [Fact]
    public void Acceptance_tests_are_a_numbered_checklist_with_the_gate_state_in_the_circle()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { acceptanceBlock } = await import('./acceptance.js');
            const block = acceptanceBlock(['one', 'two', 'three'], [], { states: [{ state: 'passed' }, { state: 'failed', run: 588 }, null], onEdit: () => {} });
            const rows = find(block, e => has(e, 'at-row'));
            console.log(JSON.stringify({ rows: rows.map(text), circles: rows.map(r => find(r, e => has(e, 'num'))[0]).map(c => [...c.set].join(' ')),
              edit: find(block, e => e.attrs['data-action'] === 'edit-at').length }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["✓onepassed", "✕twofailed in run #588", "3threenot checked yet"], Strings(v.GetProperty("rows")));
        Assert.Equal(["num ok", "num bad", "num"], Strings(v.GetProperty("circles")));
        Assert.Equal(1, v.GetProperty("edit").GetInt32());
    }

    [Fact]
    public void The_triage_section_shows_the_detailed_description_only_when_there_is_one()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { TriageCard } = await import('./taskedit-triage.js');
            const triage = { verdict: 'agent-ready', reasons: ['Clear.'] };
            const thin = TriageCard({ triage: { ...triage, detailedDescription: { asked: 'Export again.', context: ['src/Export.cs'], expected: ['A header'], openPoints: [] } } });
            const detail = find(thin, e => e.attrs['data-part'] === 'triage-detail')[0];
            console.log(JSON.stringify({ parts: find(detail, e => e.tag === 'h6').map(text), rows: find(detail, e => e.tag === 'li').map(text),
              plain: find(TriageCard({ triage }), e => e.attrs['data-part'] === 'triage-detail').length }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["What is asked", "What the code shows", "Expected behaviour"], Strings(v.GetProperty("parts")));
        Assert.Equal(["src/Export.cs", "A header"], Strings(v.GetProperty("rows")));
        Assert.Equal(0, v.GetProperty("plain").GetInt32());
    }

    [Fact]
    public void An_empty_acceptance_list_is_a_dashed_box_with_one_Add_button()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { acceptanceBlock } = await import('./acceptance.js');
            let edited = 0;
            const block = acceptanceBlock([], [], { onEdit: () => { edited++; } });
            const empty = find(block, e => e.attrs['data-part'] === 'at-empty')[0];
            const add = find(empty, e => e.attrs['data-action'] === 'add-at');
            add[0].listeners.click();
            console.log(JSON.stringify({ cls: [...empty.set].join(' '), buttons: add.map(text), edited, lists: find(block, e => e.tag === 'ol').length }));
            """);
        if (r is not { } v) return;
        Assert.Contains("empty", v.GetProperty("cls").GetString());
        Assert.Equal(["Add acceptance tests"], Strings(v.GetProperty("buttons")));
        Assert.Equal(1, v.GetProperty("edited").GetInt32());
        Assert.Equal(0, v.GetProperty("lists").GetInt32());
    }

    [Fact]
    public void Criteria_say_the_source_once_cut_long_rows_and_show_five_rows_first()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { acceptanceBlock } = await import('./acceptance.js');
            const long = 'x'.repeat(200);
            const criteria = ['a `x` **b** <b>y</b>', long, 'c', 'd', 'e', 'f', 'g'];
            const block = acceptanceBlock([], criteria);
            const list = find(block, e => e.attrs['data-part'] === 'triage-criteria')[0];
            const before = find(list, e => has(e, 'at-row')).length;
            const clamped = find(list, e => has(e, 'clamp')).length;
            const tags = find(block, e => has(e, 'at-tag')).map(text);
            const showMore = find(list, e => e.attrs['data-action'] === 'show-criteria')[0];
            const label = text(showMore);
            find(list, e => e.attrs['data-action'] === 'show-more')[0].listeners.click();
            const opened = find(list, e => has(e, 'clamp')).length;
            showMore.parentElement = { remove() {} };
            const md = find(list, e => has(e, 'at-row'))[0]; // a criterion is one row of inline markdown
            console.log(JSON.stringify({ before, clamped, tags, label, opened, code: find(md, e => e.tag === 'code').map(text),
              strong: find(md, e => e.tag === 'strong').map(text), literal: text(md), bold: find(md, e => e.tag === 'b').length }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["x"], Strings(v.GetProperty("code")));
        Assert.Equal(["b"], Strings(v.GetProperty("strong")));
        Assert.Contains("<b>y</b>", v.GetProperty("literal").GetString());
        Assert.Equal(0, v.GetProperty("bold").GetInt32());
        Assert.Equal(6, v.GetProperty("before").GetInt32()); // 5 criteria and the "Show more" row
        Assert.Equal(1, v.GetProperty("clamped").GetInt32());
        Assert.Equal(["from triage"], Strings(v.GetProperty("tags")));
        Assert.Equal("Show 2 more", v.GetProperty("label").GetString());
        Assert.Equal(0, v.GetProperty("opened").GetInt32());
    }

    [Fact]
    public void A_criterion_is_one_row_of_inline_markdown_and_never_a_list()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { acceptanceBlock } = await import('./acceptance.js');
            const block = acceptanceBlock([], ['2. Run the `tests`', '- not a bullet']);
            const list = find(block, e => e.attrs['data-part'] === 'triage-criteria')[0];
            const rows = find(list, e => has(e, 'at-row'));
            console.log(JSON.stringify({ rows: rows.length, nested: rows.map(r => find(r, e => e.tag === 'ol' || e.tag === 'ul').length),
              code: find(list, e => e.tag === 'code').map(text), text: rows.map(text) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(2, v.GetProperty("rows").GetInt32());
        Assert.Equal([0, 0], v.GetProperty("nested").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal(["tests"], Strings(v.GetProperty("code")));
        Assert.Contains("2. Run the tests", Strings(v.GetProperty("text"))[0]);
    }

    [Fact]
    public void Comments_are_a_thread_with_avatar_name_kind_time_markdown_and_a_blue_bar_for_a_person_answer()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { commentsSection } = await import('./taskcomments.js');
            const long = 'word '.repeat(80);
            const section = commentsSection([
              { author: 'pool master', body: '**Option 1:** one release per run.', createdAt: '2026-12-02T07:07:00' },
              { author: 'ipoli', body: 'Answer to the triage question:\n\nTask 568 fixes them.', createdAt: '2026-12-02T09:40:00' },
              { author: 'triage', body: long, createdAt: '2026-12-01T18:02:00' },
            ], document.createElement('div'), { you: 'ipoli', when: t => 'at ' + t.slice(11, 16) });
            const rows = find(section, e => has(e, 'cmt'));
            console.log(JSON.stringify({ head: text(find(section, e => e.tag === 'h3')[0]),
              names: rows.map(r => text(find(r, e => has(e, 'cwho'))[0])),
              kinds: rows.map(r => r.attrs['data-kind']),
              initials: rows.map(r => text(find(r, e => has(e, 'av'))[0])),
              person: rows.map(r => has(r, 'person')),
              bold: find(rows[0], e => e.tag === 'strong' || e.tag === 'b').map(text),
              answerText: text(find(rows[1], e => has(e, 'body'))[0]),
              clamped: rows.map(r => find(r, e => has(e, 'clamp')).length),
              more: rows.map(r => find(r, e => e.attrs['data-action'] === 'show-more').length),
              time: text(find(rows[0], e => has(e, 'when'))[0]) }));
            """);
        if (r is not { } v) return;
        Assert.Equal("Comments · 3", v.GetProperty("head").GetString());
        Assert.Equal(["Pool master", "You", "Triage"], Strings(v.GetProperty("names")));
        Assert.Equal(["decision", "answer", "note"], Strings(v.GetProperty("kinds")));
        Assert.Equal(["PM", "Y", "T"], Strings(v.GetProperty("initials")).Select(x => x == "Y" ? "Y" : x));
        Assert.Equal([false, true, false], v.GetProperty("person").EnumerateArray().Select(x => x.GetBoolean()));
        Assert.Contains("Option 1:", Strings(v.GetProperty("bold")));
        Assert.Equal("Task 568 fixes them.", v.GetProperty("answerText").GetString());
        Assert.Equal([0, 0, 1], v.GetProperty("clamped").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal([0, 0, 1], v.GetProperty("more").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal("at 07:07", v.GetProperty("time").GetString());
    }
}
