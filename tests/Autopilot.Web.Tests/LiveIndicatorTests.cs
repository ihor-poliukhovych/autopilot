namespace Autopilot.Web.Tests;

/// <summary>
/// The shared live indicator (D-047): "Updated hh:mm:ss · every 10 s", a dot that beats on each read, a tick bar toward the
/// next one and a refresh icon that spins while it loads. It reads again by itself, not while the tab is hidden.
/// </summary>
public sealed class LiveIndicatorTests
{
    private const string Timers = """
        const intervals = [];
        globalThis.setInterval = (fn, ms) => { const t = { fn, ms, live: true }; intervals.push(t); return t; };
        globalThis.clearInterval = t => { if (t) t.live = false; };
        globalThis.document.hidden = false;

        """;

    [Fact]
    public void The_indicator_shows_the_read_time_beats_and_spins_while_it_loads()
    {
        var r = PipelineLiveStepsTests.RunNode(Timers + """
            const { liveIndicator } = await import('./dom.js');
            let calls = 0; let release = () => {};
            const li = liveIndicator({ every: 10, onRefresh: () => { calls++; return new Promise(r => { release = r; }); } });
            li.beat(true, new Date('2026-11-29T16:52:00'));
            const shown = { text: text(li), state: li.attrs['data-state'], beat: has(li, 'beat'), part: li.attrs['data-part'] };
            const button = find(li, e => e.tag === 'button')[0];
            const click = button.listeners.click();
            const loading = { spin: has(button, 'loading'), disabled: button.disabled === true, label: text(button) };
            release(); await click;
            const done = { spin: has(button, 'loading'), disabled: button.disabled === true };
            li.beat(false);
            console.log(JSON.stringify({ shown, loading, done, failed: li.attrs['data-state'], calls }));
            """);
        if (r is not { } v) return;
        var shown = v.GetProperty("shown");
        Assert.Equal("Updated 16:52:00 · every 10 s Refresh", System.Text.RegularExpressions.Regex.Replace(shown.GetProperty("text").GetString()!, @"\s+", " ").Trim());
        Assert.Equal("ok", shown.GetProperty("state").GetString());
        Assert.True(shown.GetProperty("beat").GetBoolean());
        Assert.Equal("live", shown.GetProperty("part").GetString());
        Assert.True(v.GetProperty("loading").GetProperty("spin").GetBoolean());
        Assert.True(v.GetProperty("loading").GetProperty("disabled").GetBoolean());
        Assert.Equal("Refresh", v.GetProperty("loading").GetProperty("label").GetString());
        Assert.False(v.GetProperty("done").GetProperty("spin").GetBoolean());
        Assert.False(v.GetProperty("done").GetProperty("disabled").GetBoolean());
        Assert.Equal("error", v.GetProperty("failed").GetString());
        Assert.Equal(1, v.GetProperty("calls").GetInt32());
    }

    [Fact]
    public void A_read_that_never_answers_is_given_up_and_the_next_tick_reads_again()
    {
        var r = PipelineLiveStepsTests.RunNode(Timers + """
            const limits = [];
            globalThis.setTimeout = fn => { limits.push(fn); return {}; };
            globalThis.clearTimeout = () => {};
            const { liveIndicator } = await import('./dom.js');
            let calls = 0;
            const li = liveIndicator({ every: 10, onRefresh: () => (++calls === 1 ? new Promise(() => {}) : Promise.resolve()) });
            li.start();
            const timer = intervals.find(t => t.live);
            timer.fn();
            timer.fn();
            const whileHung = calls;
            limits[0]();
            await new Promise(r => setImmediate(r));
            const afterLimit = li.attrs['data-state'];
            await timer.fn();
            console.log(JSON.stringify({ whileHung, afterLimit, calls }));
            """);
        if (r is not { } v) return;
        Assert.Equal(1, v.GetProperty("whileHung").GetInt32());
        Assert.Equal("error", v.GetProperty("afterLimit").GetString());
        Assert.Equal(2, v.GetProperty("calls").GetInt32());
    }

    [Fact]
    public void The_indicator_reads_again_every_10_s_but_not_while_the_tab_is_hidden()
    {
        var r = PipelineLiveStepsTests.RunNode(Timers + """
            const { liveIndicator } = await import('./dom.js');
            let calls = 0;
            const li = liveIndicator({ every: 10, onRefresh: async () => { calls++; } });
            li.start();
            const timer = intervals.find(t => t.live);
            document.hidden = true; await timer.fn();
            const whileHidden = calls;
            document.hidden = false; await timer.fn();
            li.stop();
            console.log(JSON.stringify({ ms: timer.ms, whileHidden, after: calls, stopped: !timer.live }));
            """);
        if (r is not { } v) return;
        Assert.Equal(10000, v.GetProperty("ms").GetInt32());
        Assert.Equal(0, v.GetProperty("whileHidden").GetInt32());
        Assert.Equal(1, v.GetProperty("after").GetInt32());
        Assert.True(v.GetProperty("stopped").GetBoolean());
    }

    private const string PageApi = """
        const items = [1, 2, 3].map(id => ({ id, title: `Task ${id}`, state: 'open', lastRun: null, triage: null }));
        const card = { dots: [], stages: [], detail: { meta: [], result: '-', note: '-' }, outsideAutopilot: false, labels: [] };
        export let reads = 0;
        export const get = async url => {
          if (url.includes('state=closed')) return { items: [], total: 0, cards: {} };
          if (url.endsWith('/tasks')) { reads++; return { items, cards: Object.fromEntries(items.map(i => [i.id, card])), localTasks: true }; }
          if (url.endsWith('/runs')) return { jobs: [], status: { busy: false } };
          return { log: [], cost: { rows: [] }, stages: [], live: false, questions: [] };
        };
        export const post = async () => ({}); export const put = async () => ({});
        """;

    [Fact]
    public void The_Pipeline_page_reads_itself_every_10_s_keeps_the_selection_and_has_no_header_links()
    {
        var r = PipelineLiveStepsTests.RunNode(Timers + """
            globalThis.requestAnimationFrame = f => { f(); return 0; };
            globalThis.location = { hash: '' };
            globalThis.history = { replaceState: (a, b, hash) => { globalThis.location.hash = hash; } };
            const api = await import('./api.js');
            const pm = await import('./pipeline.js');
            const view = document.createElement('div');
            const stop = await pm.render({ view, key: 'k', rest: [], go: () => {} });
            const rows = () => find(view, e => e.attrs['data-id'] !== undefined && (has(e, 'prow') || has(e, 'it')));
            const clicked = rows()[1].attrs['data-id'];
            rows()[1].listeners.click();
            await new Promise(r => setTimeout(r, 10));
            const readsBefore = api.reads;
            const timer = intervals.find(t => t.live && t.ms === 10000);
            await timer.fn(); await new Promise(r => setTimeout(r, 10));
            const result = {
              live: find(liveSlot, e => e.attrs['data-part'] === 'live').length,
              links: find(view, e => e.tag === 'a' && /\/(inbox|runs)$/.test(e.attrs.href || '')).map(e => e.attrs.href),
              textButtons: find(view, e => e.tag === 'button' && text(e) === 'Refresh').length,
              timer: !!timer, reads: api.reads - readsBefore,
              clicked, selected: rows().filter(e => has(e, 'cur')).map(e => e.attrs['data-id']),
            };
            stop();
            result.stopped = !timer.live;
            console.log(JSON.stringify(result));
            """, PageApi);
        if (r is not { } v) return;
        Assert.Equal(1, v.GetProperty("live").GetInt32());
        Assert.Empty(v.GetProperty("links").EnumerateArray());
        Assert.Equal(0, v.GetProperty("textButtons").GetInt32());
        Assert.True(v.GetProperty("timer").GetBoolean());
        Assert.Equal(1, v.GetProperty("reads").GetInt32());
        Assert.Equal([v.GetProperty("clicked").GetString()], v.GetProperty("selected").EnumerateArray().Select(x => x.GetString()));
        Assert.True(v.GetProperty("stopped").GetBoolean());
    }
}
