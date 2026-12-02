using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>The one-line tree row with the status ring (task 586, slice 1): the narrow Tasks list.</summary>
public sealed class TaskRowTests
{
    private static JsonElement? Run(string body) => PipelineLiveStepsTests.RunNode(body);

    private const string Setup = """
        const { renderTable, treeRows } = await import('./tasks-table.js');
        const { ringOf } = await import('./task-row.js');
        const dots = (...states) => ['Start', 'Qualify', 'Implement', 'Gate', 'Merge', 'Verify dev', 'Verify prod', 'Done'].map((step, i) => ({ step, state: states[i] || 'pending' }));

        """;

    [Fact]
    public void A_child_task_is_indented_one_level_under_its_group_and_a_nested_group_one_more()
    {
        var r = Run(Setup + """
            const tree = [{ id: 1, title: 'Group', counts: { done: 1, inProgress: 1, needsYou: 0, notStarted: 1 }, status: 'x', children: [
              { id: 2, title: 'Child', counts: null, status: 'x', children: [] },
              { id: 3, title: 'Inner', counts: { done: 0, inProgress: 0, needsYou: 0, notStarted: 1 }, status: 'x', children: [
                { id: 4, title: 'Deep', counts: null, status: 'x', children: [] } ] } ] }];
            const open = { get: () => true, set() {} };
            const box = document.createElement('div');
            renderTable(box, treeRows(tree, {}, open), { narrow: true, expanded: open, onSelect() {}, nodes: tree });
            const rows = find(box, e => has(e, 'tt-item'));
            console.log(JSON.stringify({
              classes: rows.map(e => e.attrs.class), styles: rows.map(e => e.style.cssText),
              twist: rows.map(e => find(e, x => has(x, 'tt-twist')).length),
              bar: find(rows[0], e => has(e, 'tt-gprog')).map(e => e.attrs['aria-valuenow'] + '/' + e.attrs['aria-valuemax']).join(), openCount: find(rows[0], e => has(e, 'tt-open')).length,
            }));
            """);
        if (r is not { } v) return;
        var classes = v.GetProperty("classes").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.All(classes, c => Assert.Contains("tree-row", c));
        Assert.DoesNotContain("tt-kid", classes[0]);
        Assert.Contains("tt-kid", classes[1]);
        Assert.Equal(["--depth:0", "--depth:1", "--depth:1", "--depth:2"], v.GetProperty("styles").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal([1, 0, 1, 0], v.GetProperty("twist").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal("1/3", v.GetProperty("bar").GetString());
        Assert.Equal(0, v.GetProperty("openCount").GetInt32());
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
    public void The_ring_takes_its_colour_from_the_step_state_and_fills_by_steps_done()
    {
        var r = Run(Setup + """
            const o = (c, j) => ringOf(c, j);
            console.log(JSON.stringify({
              failed: o({ dots: dots('done', 'done', 'done', 'problem') }),
              running: o({ dots: dots('done', 'done', 'current') }, { step: 'Gate' }),
              person: o({ dots: dots('done', 'done', 'current'), actionDue: true }),
              waiting: o({ dots: dots('done', 'done', 'current') }),
              done: o({ dots: dots('done', 'done', 'done', 'done', 'done', 'done', 'done', 'done') }),
              skipped: o({ dots: dots('done', 'skipped') }),
              fresh: o(undefined),
            }));
            """);
        if (r is not { } v) return;
        string S(string k) => v.GetProperty(k).GetProperty("state").GetString()!;
        Assert.Equal("wait", S("failed"));
        Assert.Equal("Step 4 of 8: Gate · failed", v.GetProperty("failed").GetProperty("title").GetString());
        Assert.Equal(38, v.GetProperty("failed").GetProperty("fill").GetInt32());
        Assert.Equal("now", S("running"));
        Assert.Equal("human", S("person"));
        Assert.Equal("", S("waiting"));
        Assert.True(v.GetProperty("waiting").GetProperty("blue").GetBoolean());
        Assert.Equal("skip", S("skipped"));
        Assert.Equal("Step 2 of 8: Qualify · skipped", v.GetProperty("skipped").GetProperty("title").GetString());
        Assert.Equal("ok", S("done"));
        Assert.Equal(100, v.GetProperty("done").GetProperty("fill").GetInt32());
        Assert.Equal("", S("fresh"));
        Assert.Equal("Not started", v.GetProperty("fresh").GetProperty("title").GetString());
    }

    [Fact]
    public void The_narrow_row_is_one_line_with_the_ring_before_the_number_and_no_trailing_circle_cell()
    {
        var r = Run(Setup + """
            const tree = [{ id: 7, title: 'A long title that must stay on one line', counts: null, status: 'x', children: [] }];
            const byId = { 7: { id: '7', title: 'A long title that must stay on one line' } };
            const box = document.createElement('div');
            renderTable(box, treeRows(tree, byId, null), { narrow: true, cards: { 7: { dots: dots('done', 'done', 'problem') } }, onSelect() {}, nodes: tree });
            const row = find(box, e => has(e, 'tt-item'))[0];
            console.log(JSON.stringify({
              dots: find(row, e => has(e, 'tt-dots') || has(e, 'tt-step') || has(e, 'tt-stage')).length,
              kids: row.kids.map(k => k.attrs ? k.attrs.class : 'text'),
              slotRing: find(row.kids[0], e => has(e, 'ring')).length,
              ttl: find(row, e => has(e, 'tt-ttl')).map(e => e.attrs.title),
              id: text(find(row, e => has(e, 'tt-id'))[0]),
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("dots").GetInt32());
        Assert.EndsWith("tt-sub", v.GetProperty("kids").EnumerateArray().Last().GetString()!);
        // The circle sits in the first slot, before the #number; the row has no circle cell at its end.
        var kids = v.GetProperty("kids").EnumerateArray().Select(k => k.GetString()!).ToArray();
        Assert.Equal("tt-ring-slot", kids[0]);
        Assert.Equal(1, v.GetProperty("slotRing").GetInt32());
        Assert.Equal("tt-id", kids[1]);
        Assert.DoesNotContain(kids, k => k.StartsWith("dot ring"));
        Assert.Equal("#7", v.GetProperty("id").GetString());
        Assert.Equal(["A long title that must stay on one line"], v.GetProperty("ttl").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void The_full_table_row_has_the_step_strip_and_no_ring_and_the_updated_time_only_there()
    {
        var r = Run(Setup + """
            const tree = [{ id: 7, title: 'Task seven', counts: null, status: 'x', children: [] }];
            const byId = { 7: { id: '7', title: 'Task seven', labels: [], lastRun: { finishedAt: '2026-11-20T10:00:00Z' } } };
            const draw = narrow => { const box = document.createElement('div');
              renderTable(box, treeRows(tree, byId, null), { narrow, cards: { 7: { dots: dots('done', 'done', 'problem') } }, onSelect() {}, nodes: tree });
              return find(box, e => has(e, 'tt-item'))[0]; };
            const full = draw(false), narrow = draw(true);
            console.log(JSON.stringify({
              dots: find(full, e => has(e, 'tt-dots') || has(e, 'tt-step') || has(e, 'tt-stage')).length,
              ring: find(full, e => has(e, 'ring')).map(e => e.attrs.class + '|' + e.attrs.title),
              strip: find(full, e => e.attrs.role === 'listitem' && e.attrs['data-step']).map(e => e.attrs['data-step']),
              lastFull: text(find(full, e => has(e, 'tt-last'))[0]),
              lastNarrow: find(narrow, e => has(e, 'tt-last')).length,
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("dots").GetInt32());
        Assert.Empty(v.GetProperty("ring").EnumerateArray());
        Assert.Equal(["Start", "Qualify", "Implement"], v.GetProperty("strip").EnumerateArray().Select(x => x.GetString()));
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
