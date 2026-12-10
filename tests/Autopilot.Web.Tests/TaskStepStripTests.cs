using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>Tasks 623, 626, 632: the step strip with names in the wide list, numbered circles in the compact list, and the colour rule.</summary>
public sealed class TaskStepStripTests
{
    private static JsonElement? Run(string body) => PipelineLiveStepsTests.RunNode(body);

    private const string Setup = """
        const { renderTable, treeRows } = await import('./tasks-table.js');
        const tr = await import('./task-row.js');
        const names = ['Intake', 'Triage', 'Spec', 'Build', 'Review', 'Approve', 'Merge', 'Verify', 'Done'];
        const dots = (...states) => names.map((step, i) => ({ step, id: step.toLowerCase(), state: states[i] || 'pending' }));
        const draw = (card, narrow) => {
          const tree = [{ id: 7, title: 'Task seven', counts: null, status: 'x', children: [] }];
          const byId = { 7: { id: '7', title: 'Task seven', labels: [], lastRun: null } };
          const box = document.createElement('div');
          renderTable(box, treeRows(tree, byId, null), { narrow, cards: { 7: card }, onSelect() {}, nodes: tree });
          return box;
        };

        """;

    [Fact]
    public void The_wide_list_shows_step_dots_joined_by_a_line_with_no_numbers_and_the_step_name_as_a_tooltip()
    {
        var r = Run(Setup + """
            const box = draw({ dots: dots('done', 'done', 'done', 'done', 'done', 'done', 'current'), actionDue: true, actionLabel: 'Review draft',
              status: { text: 'Draft waits for you', tone: 'wait', pill: 'Review draft' } }, false);
            const sd = find(box, e => has(e, 'sd'))[0];
            console.log(JSON.stringify({
              dots: find(sd, e => has(e, 'sd-d')).map(e => e.attrs.title + '|' + e.attrs['data-state']),
              lines: find(sd, e => has(e, 'sd-l')).map(e => [...e.set].join(' ')),
              text: text(sd), oldStrip: find(box, e => has(e, 'tt-strip') || has(e, 'circs') || has(e, 'tt-legend')).length,
            }));
            """);
        if (r is not { } v) return;
        var dots = v.GetProperty("dots").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(["Intake · passed|done", "Triage · passed|done", "Spec · passed|done", "Build · passed|done", "Review · passed|done",
            "Approve · passed|done", "Merge · needs a person|wait", "Verify · waiting|none", "Done · waiting|none"], dots);
        Assert.Equal(["sd-l done", "sd-l done", "sd-l done", "sd-l done", "sd-l done", "sd-l done", "sd-l", "sd-l"],v.GetProperty("lines").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("", v.GetProperty("text").GetString());
        Assert.Equal(0, v.GetProperty("oldStrip").GetInt32());
    }

    [Fact]
    public void The_step_names_come_from_the_cards_own_dots_so_a_new_step_shows_up_in_the_dots()
    {
        var r = Run(Setup + """
            const more = ['Intake', 'Design', 'Triage', 'Build', 'Done'].map((step, i) => ({ step, state: i < 2 ? 'done' : i === 2 ? 'current' : 'pending' }));
            const box = draw({ dots: more }, false);
            console.log(JSON.stringify(find(box, e => has(e, 'sd-d')).map(e => e.attrs['data-step'])));
            """);
        if (r is not { } v) return;
        Assert.Equal(["Intake", "Design", "Triage", "Build", "Done"], v.EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void Task_997_the_dots_follow_the_visible_steps_and_a_triage_question_is_amber_not_failed()
    {
        var r = Run(Setup + """
            const { stepLabel } = await import('./pipeline-list.js');
            const ids = box => find(box, e => has(e, 'sd-d')).map(e => e.attrs['data-id']);
            const simple = ['intake', 'triage', 'build', 'review', 'approve', 'merge', 'done'];
            const build = dots('done', 'done', 'pending', 'current');
            const a = ids(draw({ dots: build, visibleSteps: simple }, false));
            const b = ids(draw({ dots: build, stages: simple.map(id => ({ id })) }, false));
            const hid = ids(draw({ dots: build.map(d => d.id === 'spec' ? { ...d, hidden: true } : d) }, false));
            const q = { dots: dots('done', 'problem'), actionDue: true, actionLabel: 'Answer', visibleSteps: simple };
            const qs = find(draw(q, false), e => has(e, 'sd-d'))[1].attrs;
            const real = { dots: dots('done', 'done', 'done', 'problem'), actionDue: false };
            console.log(JSON.stringify({ a, b, hid, qs: qs['data-state'] + '|' + qs.title, qPill: tr.nextPill(q), qLabel: stepLabel(q).cls,
              realState: find(draw(real, false), e => has(e, 'sd-d'))[3].attrs['data-state'], realPill: tr.nextPill(real) }));
            """);
        if (r is not { } v) return;
        string[] simple = ["intake", "triage", "build", "review", "approve", "merge", "done"];
        Assert.Equal(simple, v.GetProperty("a").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(simple, v.GetProperty("b").EnumerateArray().Select(x => x.GetString()));
        Assert.DoesNotContain("spec", v.GetProperty("hid").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("wait|Triage · needs a person", v.GetProperty("qs").GetString());
        Assert.Equal("Answer the question", v.GetProperty("qPill").GetProperty("text").GetString());
        Assert.Equal("am", v.GetProperty("qPill").GetProperty("tone").GetString());
        Assert.Equal("hold", v.GetProperty("qLabel").GetString());
        Assert.Equal("bad", v.GetProperty("realState").GetString());
        Assert.Equal("rd", v.GetProperty("realPill").GetProperty("tone").GetString());
    }

    [Fact]
    public void A_group_row_shows_only_its_bar_with_n_of_m_done_as_tooltip_and_aria_valuetext_and_never_not_started()
    {
        var r = Run("""
            const { renderTable, treeRows } = await import('./tasks-table.js');
            const tree = [{ id: 1, title: 'Group', kind: 'group', counts: { done: 28, inProgress: 0, needsYou: 0, notStarted: 1 }, status: 'not started',
              children: [{ id: 2, title: 'Child', counts: null, status: 'not started', children: [] }] }];
            const open = { get: () => true, set() {} };
            const box = document.createElement('div');
            renderTable(box, treeRows(tree, {}, open), { narrow: false, expanded: open, onSelect() {}, nodes: tree });
            const row = find(box, e => has(e, 'tt-group'))[0];
            const bar = find(row, e => has(e, 'tt-prog'));
            console.log(JSON.stringify({ text: text(row), sum: text(find(row, e => has(e, 'tt-gsum'))[0]), bar: bar.length,
              role: bar[0].attrs.role, valuetext: bar[0].attrs['aria-valuetext'], title: bar[0].attrs.title, now: bar[0].attrs['aria-valuenow'] }));
            """);
        if (r is not { } v) return;
        // Task 838: no visible "28 of 29" beside the bar; the words are its tooltip and aria-valuetext.
        Assert.Equal("", v.GetProperty("sum").GetString());
        Assert.DoesNotContain(" of 29", v.GetProperty("text").GetString());
        Assert.Equal(1, v.GetProperty("bar").GetInt32());
        Assert.Equal("progressbar", v.GetProperty("role").GetString());
        Assert.Equal("28 of 29 done", v.GetProperty("valuetext").GetString());
        Assert.Equal("28 of 29 done", v.GetProperty("title").GetString());
        Assert.Equal("28", v.GetProperty("now").GetString());
        Assert.DoesNotContain("not started", v.GetProperty("text").GetString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_group_bar_and_the_task_step_dots_take_their_width_from_one_rule_that_fills_the_steps_column()
    {
        // Task 838: one rule gives both the same width, so the bar lines up with the dots of the task rows under it.
        var css = CssSheet.Load();
        var rule = Assert.Single(css.For(".tt .sd"), r => r.Get("max-width") is not null);
        Assert.Contains(".tt .tt-gsum", rule.Selectors);
        Assert.Equal("100%", rule.Get("width"));
        Assert.Equal("190px", rule.Get("max-width")); // the steps column of the wide grid is 190px
        Assert.Contains("190px", css.Value(".tt .tt-row", "grid-template-columns"));
        // No other rule, on any layout (the phone layout included), gives the group bar a fixed width.
        Assert.DoesNotContain(css.Where(sel => sel.Contains(".tt-gsum")),
            other => other != rule && (other.Get("max-width") is not null || other.Get("width") is { } w && w != "100%"));
        // The bar inside fills the cell.
        Assert.Equal("100%", css.Value(".tt-gsum .tt-prog s", "width"));
        Assert.Equal("100%", css.Value(".tt-gsum .tt-prog", "width"));
    }

    [Fact]
    public void On_the_phone_the_group_bar_and_the_step_dots_of_a_card_take_their_width_from_one_rule()
    {
        // Task 838, the compact tree (the phone and the list beside an open task): one rule, no other width for the bar.
        var css = CssSheet.Load();
        var rule = Assert.Single(css.For(".cg-sum"), r => r.Get("width") is not null && r.Get("width") != "100%");
        Assert.Contains(".cc-steps", rule.Selectors);
        Assert.Equal("150px", rule.Get("width"));
        Assert.DoesNotContain(css.Where(sel => sel.Contains(".cg-sum") || sel == ".cc-steps"),
            other => other != rule && (other.Get("max-width") is not null || other.Get("width") is { } w && w != "100%"));
        Assert.Equal("100%", css.Value(".cg-sum .tt-prog s", "width"));
    }

    [Fact]
    public void The_next_action_pill_says_running_what_a_person_does_or_why_the_task_waits()
    {
        var r = Run(Setup + """
            const pill = (card, running, item, waits) => { const p = tr.nextPill(card, running, item, waits); return p ? p.text + '|' + p.tone : null; };
            console.log(JSON.stringify({
              running: pill({ dots: dots('done', 'done', 'current') }, { id: 1 }),
              draft: pill({ dots: dots('done', 'done', 'done', 'current'), actionDue: true, actionLabel: 'Review draft' }),
              failed: pill({ dots: dots('done', 'problem'), actionDue: true, actionLabel: 'Answer' }),
              parked: pill({ dots: dots('done', 'done', 'current'), status: { text: 'Parked: waits for #568' } }),
              queue: pill({ dots: dots('done', 'done') }, null, { inPool: true }),
              none: pill({ dots: dots('done', 'done') }),
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal("Running|mu", v.GetProperty("running").GetString());
        Assert.Equal("Review the draft|", v.GetProperty("draft").GetString());
        Assert.Equal("Answer the question|am", v.GetProperty("failed").GetString());
        Assert.Equal("Parked: waits for #568|am", v.GetProperty("parked").GetString());
        Assert.Equal("In the queue|mu", v.GetProperty("queue").GetString());
        Assert.Equal(JsonValueKind.Null, v.GetProperty("none").ValueKind);
    }

    [Fact]
    public void The_Tasks_toolbar_has_the_Close_merged_button_that_confirms_before_it_closes()
    {
        var button = WwwrootFiles.Read("js/closemerged.js");
        Assert.Contains("Close tasks that are already merged", button);
        Assert.Contains("ask({", button);
        Assert.True(button.IndexOf("ask({", StringComparison.Ordinal) < button.IndexOf("close-merged`", StringComparison.Ordinal), "the confirm comes before the POST");
        Assert.Contains("closeMergedButton(", WwwrootFiles.Read("js/tasks.js"));
    }
}
