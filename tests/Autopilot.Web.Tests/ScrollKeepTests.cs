namespace Autopilot.Web.Tests;

/// <summary>
/// Opening a task in a long list (D-083, was D-045): the list is not rebuilt, the panel shows at the top of its column and
/// the page scrolls up to it when that top is above the screen, and the browser does not move the page when the panel
/// changes height.
/// </summary>
public sealed class ScrollKeepTests
{
    private const string Api = """
        export const calls = [];
        const items = [1, 2, 3, 4].map(id => ({ id, title: `Task ${id}`, state: 'open', lastRun: null, triage: null }));
        const card = { dots: [], stages: [], detail: { meta: [], result: '-', note: '-' }, outsideAutopilot: false, labels: [] };
        export const get = async url => {
          calls.push(url);
          if (url.endsWith('/tasks')) return { items, cards: Object.fromEntries(items.map(i => [i.id, card])), localTasks: true };
          if (url.endsWith('/runs')) return { jobs: [], status: { busy: false } };
          return { log: [], cost: { rows: [] }, stages: [], live: false };
        };
        export const post = async () => ({});
        export const put = async () => ({});
        """;

    private const string Setup = """
        globalThis.requestAnimationFrame = f => { f(); return 0; };
        globalThis.location = { hash: '' };
        globalThis.history = { replaceState: (a, b, hash) => { globalThis.location.hash = hash; } };
        globalThis.scrollY = 5000;
        const pm = await import('./pipeline.js');

        """;

    [Fact]
    public void The_panel_shows_from_its_top_and_the_page_scrolls_up_only_when_that_top_is_above_the_screen()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const moves = [];
            globalThis.scrollBy = (x, y) => moves.push(y);
            const at = top => ({ getBoundingClientRect: () => ({ top }) });
            pm.revealPanel(at(-3000));
            pm.revealPanel(at(120));
            pm.revealPanel(at(0));
            console.log(JSON.stringify(moves));
            """, Api);
        if (r is not { } v) return;
        Assert.Equal([-3016], v.EnumerateArray().Select(x => x.GetInt32()));
    }

    [Fact]
    public void Selecting_a_task_keeps_the_rows_of_the_list_and_only_marks_the_new_one()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const view = document.createElement('div');
            const stop = await pm.render({ view, key: 'k', rest: [], go: () => {} });
            const list = find(view, e => e.attrs['data-part'] === 'pipeline-list')[0];
            const rows = () => find(list, e => e.attrs['data-id'] !== undefined && has(e, 'it'));
            // The first click turns the wide table into the compact list beside the panel (D-055); later clicks keep it.
            find(list, e => e.attrs['data-id'] !== undefined && has(e, 'prow'))[0].listeners.click();
            await new Promise(r => setTimeout(r, 10));
            const before = rows();
            const clicked = before[2].attrs['data-id'];
            before[2].listeners.click();
            await new Promise(r => setTimeout(r, 10));
            const after = rows();
            const detail = find(view, e => e.attrs['data-part'] === 'pipeline-detail')[0];
            stop();
            console.log(JSON.stringify({
              count: [before.length, after.length],
              same: before.every((row, i) => row === after[i]),
              clicked, selected: after.filter(e => has(e, 'cur')).map(e => e.attrs['data-id']),
              panel: find(detail, e => has(e, 'pdetail')).length,
            }));
            """, Api);
        if (r is not { } v) return;
        Assert.Equal([4, 4], v.GetProperty("count").EnumerateArray().Select(x => x.GetInt32()));
        Assert.True(v.GetProperty("same").GetBoolean());
        Assert.Equal([v.GetProperty("clicked").GetString()], v.GetProperty("selected").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(1, v.GetProperty("panel").GetInt32());
    }

    [Fact]
    public void The_Pipeline_page_shows_the_step_legend_naming_all_seven_steps()
    {
        var r = PipelineLiveStepsTests.RunNode(Setup + """
            const view = document.createElement('div');
            const stop = await pm.render({ view, key: 'k', rest: [], go: () => {} });
            const legend = find(view, e => e.attrs['data-part'] === 'step-legend')[0];
            const flat = e => (e.text !== undefined ? e.text : (e.kids || []).map(flat).join(''));
            stop();
            console.log(JSON.stringify({ found: !!legend, text: legend ? flat(legend) : '' }));
            """, Api);
        if (r is not { } v) return;
        Assert.True(v.GetProperty("found").GetBoolean());
        var text = v.GetProperty("text").GetString()!;
        foreach (var n in new[] { "Start", "Qualify", "Implement", "Merge", "Verify dev", "Verify prod", "Done" })
            Assert.Contains(n, text);
    }

    [Fact]
    public void The_browser_does_not_move_the_page_when_a_detail_column_changes_height()
    {
        var css = File.ReadAllText(WwwrootFiles.FullPath("app.css"));
        Assert.Matches(@"\.app-right\s*\{[^}]*overflow-anchor:\s*none", css);
        var tasks = File.ReadAllText(WwwrootFiles.FullPath("js/tasks.js"));
        Assert.Contains("revealPanel(right)", tasks);
        Assert.DoesNotContain("panelOffset", tasks + File.ReadAllText(WwwrootFiles.FullPath("js/pipeline.js")));
    }
}
