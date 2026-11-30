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
              open: text(find(rows[0], e => has(e, 'tt-open'))[0]),
            }));
            """);
        if (r is not { } v) return;
        var classes = v.GetProperty("classes").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.All(classes, c => Assert.Contains("tree-row", c));
        Assert.DoesNotContain("tt-kid", classes[0]);
        Assert.Contains("tt-kid", classes[1]);
        Assert.Equal(["--depth:0", "--depth:1", "--depth:1", "--depth:2"], v.GetProperty("styles").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal([1, 0, 1, 0], v.GetProperty("twist").EnumerateArray().Select(x => x.GetInt32()));
        Assert.Equal("2", v.GetProperty("open").GetString());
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
        Assert.Equal("ok", S("done"));
        Assert.Equal(100, v.GetProperty("done").GetProperty("fill").GetInt32());
        Assert.Equal("", S("fresh"));
        Assert.Equal("Not started", v.GetProperty("fresh").GetProperty("title").GetString());
    }

    [Fact]
    public void The_narrow_row_is_one_line_with_no_step_dot_line_and_the_ring_at_the_end()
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
              ttl: find(row, e => has(e, 'tt-ttl')).map(e => e.attrs.title),
              id: text(find(row, e => has(e, 'tt-id'))[0]),
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("dots").GetInt32());
        Assert.EndsWith("ring wait", v.GetProperty("kids").EnumerateArray().Last().GetString()!.Replace(" cur", ""));
        Assert.Equal("#7", v.GetProperty("id").GetString());
        Assert.Equal(["A long title that must stay on one line"], v.GetProperty("ttl").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void The_ring_css_reuses_the_dot_palette_and_adds_no_colour()
    {
        var css = WwwrootFiles.Read("app.css");
        var block = css[css.IndexOf(".dot.ring {", StringComparison.Ordinal)..];
        block = block[..block.IndexOf(".tt-open + .dot.ring", StringComparison.Ordinal)];
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b|rgba?\(", block);
        foreach (var token in new[] { "--green", "--red", "--amber", "--unlit", "--blue" }) Assert.Contains($"var({token})", block);
        Assert.Contains("height: var(--h-control)", Regex.Match(css, @"^\.tree-row \{[^}]*\}", RegexOptions.Multiline).Value);
    }
}
