using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>The one-line tree row with the status ring (task 586, slice 1): the narrow Tasks list.</summary>
public sealed class TaskRowTests
{
    private static JsonElement? Run(string body) => PipelineLiveStepsTests.RunNode(body);

    private const string Setup = """
        const { renderTable, treeRows } = await import('./tasks-table.js');
        const dots = (...states) => ['intake', 'triage', 'spec', 'build', 'review', 'approve', 'merge', 'verify', 'done']
          .map((id, i) => ({ step: id[0].toUpperCase() + id.slice(1), id, state: states[i] || 'pending' }));

        """;

    [Fact]
    public void The_compact_list_is_a_tree_of_cards_children_inside_their_group_and_a_nested_group_one_level_deeper()
    {
        var r = Run(Setup + """
            const tree = [{ id: 1, title: 'Group', counts: { done: 1, inProgress: 1, needsYou: 0, notStarted: 1 }, status: 'x', children: [
              { id: 2, title: 'Child', counts: null, status: 'x', children: [] },
              { id: 3, title: 'Inner', counts: { done: 0, inProgress: 0, needsYou: 0, notStarted: 1 }, status: 'x', children: [
                { id: 4, title: 'Deep', counts: null, status: 'x', children: [] } ] } ] }];
            const open = { get: () => true, set() {} };
            const box = document.createElement('div');
            renderTable(box, treeRows(tree, {}, open), { narrow: true, expanded: open, onSelect() {}, nodes: tree });
            const kids = find(box, e => has(e, 'cc-kids'));
            console.log(JSON.stringify({
              groups: find(box, e => has(e, 'cg')).map(e => e.attrs.class),
              cards: find(box, e => has(e, 'cc')).map(e => e.attrs['data-id']),
              kids: kids.length,
              inFirst: find(kids[0], e => has(e, 'cc')).map(e => e.attrs['data-id']),
              inInner: find(kids[1], e => has(e, 'cc')).map(e => e.attrs['data-id']),
              bar: find(find(box, e => has(e, 'cg'))[0], e => has(e, 'tt-prog')).map(e => e.attrs['aria-valuenow'] + '/' + e.attrs['aria-valuemax']).join(),
              sum: text(find(box, e => has(e, 'cg-sum'))[0]),
              tip: find(find(box, e => has(e, 'cg'))[0], e => has(e, 'tt-prog')).map(e => e.attrs.title + '|' + e.attrs['aria-valuetext']).join(),
            }));
            """);
        if (r is not { } v) return;
        var groups = v.GetProperty("groups").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.DoesNotContain("sub", groups[0].Split(' '));
        Assert.Contains("sub", groups[1].Split(' '));
        Assert.Equal(["2", "4"], v.GetProperty("cards").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(2, v.GetProperty("kids").GetInt32());
        Assert.Contains("2", v.GetProperty("inFirst").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["4"], v.GetProperty("inInner").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("1/3", v.GetProperty("bar").GetString());
        // Task 838: no "1/3" beside the bar on the phone either; the words are its tooltip and aria-valuetext.
        Assert.Equal("", v.GetProperty("sum").GetString());
        Assert.Equal("1 of 3 done|1 of 3 done", v.GetProperty("tip").GetString());
    }

    [Fact]
    public void A_group_collapses_and_expands_from_its_chevron_and_hides_its_tasks()
    {
        var r = Run(Setup + """
            const tree = [{ id: 1, title: 'Group', counts: { done: 0, inProgress: 1, needsYou: 0, notStarted: 1 }, status: 'x', children: [
              { id: 2, title: 'Child', counts: null, status: 'x', children: [] } ] }];
            const state = new Map([[1, true]]);
            let repaints = 0;
            const draw = () => { const box = document.createElement('div');
              renderTable(box, treeRows(tree, {}, state), { narrow: true, expanded: state, onSelect() {}, nodes: tree, onRepaint: () => { repaints++; } });
              return box; };
            const before = draw();
            const twist = find(before, e => has(e, 'tt-twist'))[0];
            const openAttr = twist.attrs['aria-expanded'];
            twist.listeners.click({ stopPropagation() {} });
            const after = draw();
            console.log(JSON.stringify({
              openAttr, rowsBefore: find(before, e => has(e, 'tt-item')).length, collapsed: state.get(1), repaints,
              rowsAfter: find(after, e => has(e, 'tt-item')).length,
              closedAttr: find(after, e => has(e, 'tt-twist'))[0].attrs['aria-expanded'],
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal("true", v.GetProperty("openAttr").GetString());
        Assert.Equal(2, v.GetProperty("rowsBefore").GetInt32());
        Assert.False(v.GetProperty("collapsed").GetBoolean());
        Assert.Equal(1, v.GetProperty("repaints").GetInt32());
        Assert.Equal(1, v.GetProperty("rowsAfter").GetInt32());
        Assert.Equal("false", v.GetProperty("closedAttr").GetString());
    }

    [Fact]
    public void A_group_that_needs_a_person_shows_a_small_red_chip_on_the_same_row()
    {
        var r = Run(Setup + """
            const tree = [
              { id: 1, title: 'Hot', counts: { done: 0, inProgress: 0, needsYou: 2, notStarted: 1 }, status: 'needs you', children: [] },
              { id: 2, title: 'Calm', counts: { done: 0, inProgress: 1, needsYou: 0, notStarted: 0 }, status: 'x', children: [] }];
            const box = document.createElement('div');
            renderTable(box, treeRows(tree, {}, null), { narrow: true, onSelect() {}, nodes: tree });
            const rows = find(box, e => has(e, 'tt-item'));
            console.log(JSON.stringify({ rows: rows.length, chips: rows.map(e => find(e, x => has(x, 'tt-need')).map(text)) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(2, v.GetProperty("rows").GetInt32());
        Assert.Equal(["needs you"], v.GetProperty("chips")[0].EnumerateArray().Select(x => x.GetString()));
        Assert.Empty(v.GetProperty("chips")[1].EnumerateArray());
        var css = WwwrootFiles.Read("app.css");
        var rule = Regex.Match(css, @"^\.tt-need \{[^}]*\}", RegexOptions.Multiline).Value;
        Assert.Contains("var(--red)", rule);
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b|rgba?\(", rule);
    }

    [Fact]
    public void The_step_dots_take_their_colour_from_the_step_state()
    {
        var r = Run(Setup + """
            const { dotStates } = await import('./stepdots.js');
            const states = (card, job, waits) => dotStates(card, job, waits).dots.map(d => d.cls || '-').join(',');
            console.log(JSON.stringify({
              done: states({ dots: dots('done', 'done', 'done', 'done', 'done', 'done', 'done', 'done', 'done') }),
              running: states({ dots: dots('done', 'done', 'done', 'current') }, { id: 1 }),
              waits: states({ dots: dots('done', 'done', 'done', 'current'), actionDue: true }),
              failed: states({ dots: dots('done', 'done', 'done', 'problem') }),
              turn: states({ dots: dots('done', 'done', 'done', 'current') }),
              parked: dotStates({ dots: dots('done', 'done', 'done', 'current'), status: { text: 'Parked: waits for #568' } }, null, null),
              dep: dotStates({ dots: dots('done', 'done', 'done', 'current') }, null, 'Waits for #9').dots[3].title,
              notStarted: states({ dots: dots('current') }),
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal("done,done,done,done,done,done,done,done,done", v.GetProperty("done").GetString());
        Assert.Equal("done,done,done,run,-,-,-,-,-", v.GetProperty("running").GetString());
        Assert.Equal("done,done,done,wait,-,-,-,-,-", v.GetProperty("waits").GetString());
        Assert.Equal("done,done,done,bad,-,-,-,-,-", v.GetProperty("failed").GetString());
        Assert.Equal("done,done,done,turn,-,-,-,-,-", v.GetProperty("turn").GetString());
        Assert.Equal("wait", v.GetProperty("parked").GetProperty("dots")[3].GetProperty("cls").GetString());
        Assert.Equal("Parked: waits for #568", v.GetProperty("parked").GetProperty("note").GetString());
        Assert.Equal("Build · Waits for #9", v.GetProperty("dep").GetString());
        Assert.Equal("-,-,-,-,-,-,-,-,-", v.GetProperty("notStarted").GetString());
    }

    [Fact]
    public void The_compact_card_has_the_id_and_age_the_title_the_dots_and_the_next_action()
    {
        var r = Run(Setup + """
            const tree = [{ id: 7, title: 'Task seven', counts: null, status: 'x', children: [] }];
            const byId = { 7: { id: '7', title: 'Task seven', labels: [], inPool: true, lastRun: { finishedAt: '2026-11-20T10:00:00Z' } } };
            const box = document.createElement('div');
            renderTable(box, treeRows(tree, byId, null), { narrow: true, cards: { 7: { dots: dots('done', 'done', 'current'), actionDue: true, actionLabel: 'Review draft' } }, onSelect() {}, nodes: tree });
            const card = find(box, e => has(e, 'cc'))[0];
            console.log(JSON.stringify({
              parts: card.kids.filter(k => k && k.tag).map(k => [...k.set].join(' ')),
              id: text(find(card, e => has(e, 'cc-n'))[0]), tag: text(find(card, e => has(e, 'cc-tag'))[0]),
              dots: find(card, e => has(e, 'sd-d')).length, act: text(find(card, e => has(e, 'cc-act'))[0]),
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["cc-meta", "cc-when", "cc-title", "cc-steps", "cc-act"], v.GetProperty("parts").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("#7", v.GetProperty("id").GetString());
        Assert.Equal("needs you", v.GetProperty("tag").GetString());
        Assert.Equal(9, v.GetProperty("dots").GetInt32());
        Assert.Equal("Review the draft", v.GetProperty("act").GetString());
    }

    [Fact]
    public void The_compact_card_says_Review_the_pull_request_when_the_pull_request_is_not_a_draft()
    {
        var r = Run(Setup + """
            const tree = [{ id: 7, title: 'Task seven', counts: null, status: 'x', children: [] }];
            const byId = { 7: { id: '7', title: 'Task seven', labels: [], inPool: true, lastRun: { finishedAt: '2026-11-20T10:00:00Z' } } };
            const box = document.createElement('div');
            renderTable(box, treeRows(tree, byId, null), { narrow: true, cards: { 7: { dots: dots('done', 'done', 'current'), actionDue: true, actionLabel: 'Review PR' } }, onSelect() {}, nodes: tree });
            const card = find(box, e => has(e, 'cc'))[0];
            console.log(JSON.stringify({ act: text(find(card, e => has(e, 'cc-act'))[0]) }));
            """);
        if (r is not { } v) return;
        Assert.Equal("Review the pull request", v.GetProperty("act").GetString());
    }

    [Fact]
    public void The_wide_row_has_the_step_dots_and_the_updated_time_and_the_compact_card_has_no_column()
    {
        var r = Run(Setup + """
            const tree = [{ id: 7, title: 'Task seven', counts: null, status: 'x', children: [] }];
            const byId = { 7: { id: '7', title: 'Task seven', labels: [], lastRun: { finishedAt: '2026-11-20T10:00:00Z' } } };
            const draw = narrow => { const box = document.createElement('div');
              renderTable(box, treeRows(tree, byId, null), { narrow, cards: { 7: { dots: dots('done', 'done', 'done', 'problem') } }, onSelect() {}, nodes: tree });
              return find(box, e => has(e, 'tt-item'))[0]; };
            const full = draw(false), narrow = draw(true);
            console.log(JSON.stringify({
              cols: full.kids.filter(k => k && k.tag).map(k => [...k.set].join(' ')),
              dots: find(full, e => has(e, 'sd-d')).map(e => e.attrs.title),
              numbers: find(full, e => has(e, 'sd-d')).map(e => text(e)).join(''),
              lastFull: text(find(full, e => has(e, 'tt-last'))[0]),
              lastNarrow: find(narrow, e => has(e, 'tt-last')).length,
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["tt-col tt-c0 tt-task", "tt-col tt-c1", "tt-col tt-c2", "tt-col tt-c4 tt-last"], v.GetProperty("cols").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["Intake · passed", "Triage · passed", "Spec · passed", "Build · failed"], v.GetProperty("dots").EnumerateArray().Select(x => x.GetString()).Take(4));
        Assert.Equal("", v.GetProperty("numbers").GetString());
        Assert.NotEqual("", v.GetProperty("lastFull").GetString());
        Assert.Equal(0, v.GetProperty("lastNarrow").GetInt32());
    }

    [Fact]
    public void A_group_row_in_the_full_table_has_the_chevron_the_progress_bar_and_the_needs_you_chip()
    {
        var r = Run(Setup + """
            const tree = [
              { id: 1, title: 'Hot', counts: { done: 1, inProgress: 1, needsYou: 2, notStarted: 1 }, status: 'needs you', children: [] },
              { id: 2, title: 'Calm', counts: { done: 0, inProgress: 1, needsYou: 0, notStarted: 0 }, status: 'in progress', children: [] }];
            const box = document.createElement('div');
            renderTable(box, treeRows(tree, {}, null), { narrow: false, expanded: new Map([[1, true], [2, true]]), onSelect() {}, nodes: tree });
            const rows = find(box, e => has(e, 'tt-item'));
            console.log(JSON.stringify({
              chev: rows.map(e => find(e, x => has(x, 'tt-twist')).length),
              open: rows.map(e => find(e, x => has(x, 'tt-prog')).map(x => x.attrs['aria-valuenow'] + '/' + x.attrs['aria-valuemax'])),
              chips: rows.map(e => find(e, x => has(x, 'tt-need')).map(text)),
              stage: rows.map(e => find(e, x => has(x, 'tt-stage')).map(text)),
              chipInTitle: find(rows[0], x => has(x, 'tt-title'))[0].kids.some(k => k.attrs && /tt-need/.test(k.attrs.class)),
            }));
            """);
        if (r is not { } v) return;
        string[][] Arr(string k) => v.GetProperty(k).EnumerateArray().Select(a => a.ValueKind == JsonValueKind.Array ? a.EnumerateArray().Select(x => x.GetString()!).ToArray() : [a.GetInt32().ToString()]).ToArray();
        Assert.Equal(["1", "1"], Arr("chev").Select(a => a[0]));
        Assert.Equal(["1/5"], Arr("open")[0]);
        Assert.Equal(["0/1"], Arr("open")[1]);
        Assert.Equal(["needs you"], Arr("chips")[0]);
        Assert.Empty(Arr("chips")[1]);
        Assert.Empty(Arr("stage")[0]);
        Assert.True(v.GetProperty("chipInTitle").GetBoolean());
        // The steps column is wide enough for the stage text and the header; only the narrow row drops it.
        var rule = Regex.Match(WwwrootFiles.Read("app.css"), @"^\.tt-row \{[^}]*\}", RegexOptions.Multiline).Value;
        var cols = Regex.Match(rule, @"grid-template-columns:([^;]*);").Groups[1].Value.Trim().Split(' ');
        Assert.DoesNotContain("48px", cols);
        Assert.Contains("160px", cols);
    }

    [Theory]
    [InlineData(@"^\.tt \{[^}]*\}")]
    [InlineData(@"^\.pipeline-page \.plist\.panel \{[^}]*\}")]
    [InlineData(@"^\.tree \{[^}]*\}")]
    public void The_containers_that_hold_tree_rows_define_the_indent_width(string pattern)
    {
        var rule = Regex.Match(WwwrootFiles.Read("app.css"), pattern, RegexOptions.Multiline).Value;
        Assert.Matches(@"--tree-indent:\s*\d+px", rule);
        Assert.Contains("--depth: 0", rule);
    }

    [Fact]
    public void The_ring_css_reuses_the_dot_palette_and_adds_no_colour()
    {
        var css = WwwrootFiles.Read("app.css");
        var block = css[css.IndexOf(".dot.ring {", StringComparison.Ordinal)..];
        block = block[..block.IndexOf(".tt-gprog + .dot.ring", StringComparison.Ordinal)];
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b|rgba?\(", block);
        foreach (var token in new[] { "--green", "--red", "--amber", "--unlit", "--blue" }) Assert.Contains($"var({token})", block);
        Assert.Contains("height: var(--h-control)", Regex.Match(css, @"^\.tree-row \{[^}]*\}", RegexOptions.Multiline).Value);
    }
}
