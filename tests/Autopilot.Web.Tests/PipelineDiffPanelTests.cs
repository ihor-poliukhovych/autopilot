using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// The System diff tab of the Pipeline detail panel: structure, default tab, URL handling and the frame messages.
/// The panel code runs in Node with a tiny fake DOM (skipped when Node is missing).
/// </summary>
public sealed class PipelineDiffPanelTests
{
    private const string FakeApi = """
        export const get = (...a) => globalThis.fakeGet(...a);
        export const put = () => {};
        export const post = async () => ({});
        """;

    private const string Script = """
        class FakeEl {
          constructor(tag) { this.tag = tag; this.attrs = {}; this.listeners = {}; this.set = new Set(); this.kids = []; this.style = {}; this.contentWindow = null; }
          setAttribute(k, v) { this.attrs[k] = v; }
          addEventListener(t, f) { this.listeners[t] = f; }
          set className(v) { this.set = new Set(String(v).split(' ').filter(Boolean)); }
          get classList() { const s = this.set; return { toggle: (c, on) => (on ? s.add(c) : s.delete(c)), contains: c => s.has(c) }; }
          append(...k) { k.forEach(x => { if (x && typeof x === 'object') x.parent = this; }); this.kids.push(...k); }
          replaceChildren(...k) { this.kids = k; }
          replaceWith(n) { const p = this.parent; if (p) p.kids[p.kids.indexOf(this)] = n; n.parent = p; }
          remove() {}
        }
        const text = e => (typeof e === 'string' ? e : e.text !== undefined ? e.text : (e.kids || []).map(text).join(''));
        const find = (e, pred, out = []) => { if (e.attrs && pred(e)) out.push(e); (e.kids || []).forEach(k => find(k, pred, out)); return out; };
        globalThis.Node = FakeEl;
        globalThis.requestAnimationFrame = () => 0;
        const toasts = new FakeEl('div');
        const liveSlot = new FakeEl('div');
        const root = new FakeEl('html'); root.dataset = {};
        globalThis.document = { createElement: t => new FakeEl(t), createTextNode: t => ({ text: t }), getElementById: id => (id === 'header-live' ? liveSlot : toasts), documentElement: root };
        const windowListeners = [];
        globalThis.addEventListener = (t, f) => windowListeners.push([t, f]);
        let mutation = null;
        globalThis.MutationObserver = class { constructor(f) { mutation = f; } observe() {} };
        const replaced = [];
        globalThis.location = { hash: '' };
        globalThis.history = { replaceState: (a, b, hash) => { replaced.push(hash); globalThis.location.hash = hash; } };
        const m = await import('./pipeline.js');

        // The raw diff of the System diff tab: a fake endpoint with scopes, and every address it was asked for.
        const asked = [];
        const scoped = scope => ({ scope: scope || 'whole', scopes: [{ id: 'whole', label: 'Whole branch' }, { id: 'redtest', label: 'Red Test' }, { id: 'selfreview', label: 'Self-review' }],
          diff: `diff of ${scope || 'whole'}`, truncated: false });
        globalThis.fakeGet = async url => { asked.push(url); return scoped(new URL(url, 'http://x').searchParams.get('scope')); };

        const dots = merge => [{ step: 'Build', id: 'build', state: 'done' }, { step: 'Merge', id: 'merge', state: merge }];
        const mk = (hasSystemDiff, merge, run = { id: 'r9' }) => ({
          item: { id: 7, title: 't', lastRun: run },
          card: { detail: { meta: [], result: '-', note: '-' }, stages: [], dots: dots(merge), hasSystemDiff },
        });
        const panel = (x, tab) => m.detailPanel('my key', x.item, x.card, { tab }, () => {}, [], async () => {});
        const info = p => ({
          tabs: find(p, e => e.attrs['data-tab']).map(e => e.attrs['data-tab']),
          selected: find(p, e => e.attrs['aria-selected'] === 'true').map(e => e.attrs['data-tab']),
          frames: find(p, e => e.tag === 'iframe').map(e => ({ src: e.attrs.src, sandbox: e.attrs.sandbox, title: e.attrs.title })),
          newTab: find(p, e => e.attrs['data-action'] === 'diff-new-tab').map(e => ({ href: e.attrs.href, target: e.attrs.target, text: text(e) })),
          progress: find(p, e => e.attrs['data-row'] === 'result').length,
          rawDiffs: find(p, e => e.attrs['data-part'] === 'raw-diff').length,
        });

        const noDiff = info(panel(mk(false, 'current'), null));
        const withDiffWaiting = info(panel(mk(true, 'current'), null));
        const withDiffIdle = info(panel(mk(true, 'done'), null));
        const explicitProgress = info(panel(mk(true, 'current'), 'progress'));
        const explicitDiff = info(panel(mk(true, 'done'), 'diff'));
        const diffWithoutPage = info(panel(mk(false, 'current'), 'diff'));
        const noRun = info(panel(mk(true, 'current', null), null));

        // scope selection: the first read has no scope, a click on a scope button reads that scope and marks it
        const tick0 = () => new Promise(r => setTimeout(r, 0));
        const scopePanel = panel(mk(false, 'current'), 'diff');
        await tick0();
        const scopeButtons = () => find(scopePanel, e => e.attrs['data-scope']);
        const rawText = () => text(find(scopePanel, e => e.attrs['data-part'] === 'raw-diff')[0]);
        const firstScopes = { ids: scopeButtons().map(b => b.attrs['data-scope']), labels: scopeButtons().map(text), classes: scopeButtons().map(b => [...b.set].join(' ')), group: [...find(scopePanel, e => e.attrs['data-part'] === 'diff-scopes')[0].set].join(' '), text: rawText(), pressed: scopeButtons().filter(b => b.attrs['aria-pressed'] === 'true').map(b => b.attrs['data-scope']) };
        scopeButtons().find(b => b.attrs['data-scope'] === 'redtest').listeners.click();
        await tick0();
        const afterScopeClick = { text: rawText(), pressed: scopeButtons().filter(b => b.attrs['aria-pressed'] === 'true').map(b => b.attrs['data-scope']), urls: asked.slice(-2) };
        const scopeUrls = { first: m.rawDiffUrl('my key', 'r9'), red: m.rawDiffUrl('my key', 'r9', 'redtest') };

        // tab buttons write the address and ask for a repaint
        let repaints = 0;
        const state = { tab: null };
        const live = m.detailPanel('my key', mk(true, 'done').item, mk(true, 'done').card, state, () => repaints++, [], async () => {});
        find(live, e => e.attrs['data-tab'] === 'diff')[0].listeners.click();
        const afterDiffClick = { tab: state.tab, hash: replaced[replaced.length - 1], repaints };
        find(live, e => e.attrs['data-tab'] === 'progress')[0].listeners.click();
        const afterProgressClick = { tab: state.tab, hash: replaced[replaced.length - 1], repaints };

        // the frame: theme in on load and on a switch, height back
        const frame = find(panel(mk(true, 'done'), 'diff'), e => e.tag === 'iframe')[0];
        const sent = [];
        frame.contentWindow = { postMessage: (data, origin) => sent.push({ data, origin }) };
        root.dataset.theme = 'dark';
        frame.listeners.load();
        root.dataset.theme = 'light';
        mutation();
        delete root.dataset.theme;
        mutation();
        const messageHandler = windowListeners.find(([t]) => t === 'message')[1];
        messageHandler({ source: frame.contentWindow, data: { type: 'autopilot-diff-height', height: 1234.2 } });
        const heightAfterOwn = frame.style.height;
        messageHandler({ source: {}, data: { type: 'autopilot-diff-height', height: 50 } });
        messageHandler({ source: frame.contentWindow, data: { type: 'other', height: 60 } });

        const cardLinks = { rest: [m.tabFromRest(['7', 'diff']), m.tabFromRest(['7']), m.tabFromRest([]), m.tabFromRest(['running']), m.tabFromRest(['7', 'other'])],
          hashes: [m.taskHash('my key', 7, 'diff'), m.taskHash('my key', 7, 'progress')] };

        // the whole page: render, then (non-forced) refreshes, with a fake server
        const tick = () => new Promise(r => setTimeout(r, 0));
        const serve = hasSystemDiff => {
          globalThis.fakeGet = async url => url.includes('state=closed') ? { items: [], total: 0, cards: {} } : url.includes('/diff') ? scoped(null) : (url.endsWith('/tasks')
            ? { items: [{ id: 7, title: 't', lastRun: { id: 'r9' } }], cards: { 7: { detail: { meta: [], result: '-', note: '-' }, stages: [], dots: dots('done'), hasSystemDiff } } }
            : { jobs: [], status: { busy: false } });
        };
        const mount = async (hasSystemDiff, rest) => {
          serve(hasSystemDiff);
          const view = new FakeEl('div');
          await m.render({ view, key: 'my key', rest, go: () => {} });
          return view;
        };
        const refreshOf = () => find(liveSlot, e => e.tag === 'button' && text(e) === 'Refresh')[0];
        const frameOf = view => find(view, e => e.tag === 'iframe')[0];
        const cardLink = view => find(view, e => e.attrs['data-action'] === 'card-diff').map(e => e.attrs.href);

        const pageView = await mount(true, ['7', 'diff']);
        const before = frameOf(pageView);
        const pageRefresh = refreshOf();
        const cardsWith = cardLink(await mount(true, [])); // the wide table has the link; the compact list beside the panel has the tab
        pageRefresh.listeners.click(); await tick();
        pageRefresh.listeners.click(); await tick();
        const sameAfterRefresh = before !== undefined && frameOf(pageView) === before;
        find(pageView, e => e.attrs['data-tab'] === 'progress')[0].listeners.click();
        const noFrameOnProgress = frameOf(pageView) === undefined;
        find(pageView, e => e.attrs['data-tab'] === 'diff')[0].listeners.click();
        const newOnForce = frameOf(pageView) !== undefined && frameOf(pageView) !== before;
        const cardsWithout = cardLink(await mount(false, []));
        const pageResult = { sameAfterRefresh, noFrameOnProgress, newOnForce, cardsWith, cardsWithout };

        console.log(JSON.stringify({ pageResult, noDiff, withDiffWaiting, withDiffIdle, explicitProgress, explicitDiff, diffWithoutPage, noRun,
          afterDiffClick, afterProgressClick, firstScopes, afterScopeClick, scopeUrls, sent, heightAfterOwn, heightFinal: frame.style.height, cardLinks }));
        """;

    private static string Wwwroot(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot", relative);
            if (File.Exists(path)) return path;
            dir = dir.Parent;
        }

        throw new FileNotFoundException(relative);
    }

    private static JsonElement? RunNode()
    {
        var work = Path.Combine(Path.GetTempPath(), "autopilot-diffpanel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "api.js"), FakeApi);
            File.WriteAllText(Path.Combine(work, "check.mjs"), Script);
            foreach (var name in new[] { "pipeline.js", "release.js", "releasemodel.js", "dom.js", "taskdetails.js", "markdown.js","ui.js", "pipeline-list.js", "task-row.js", "stepdots.js", "stepnames.js", "taskquestions.js", "nextbar.js" })
                File.Copy(Wwwroot("js/" + name), Path.Combine(work, name));
            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, RedirectStandardError = true, WorkingDirectory = work };
            info.ArgumentList.Add(Path.Combine(work, "check.mjs"));
            Process process;
            try { process = Process.Start(info)!; }
            catch (Win32Exception) { return null; }
            using (process)
            {
                var error = process.StandardError.ReadToEndAsync();
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                Assert.True(process.ExitCode == 0, error.Result);
                return JsonDocument.Parse(output).RootElement.Clone();
            }
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
    }

    private static string[] Strings(JsonElement e) => e.EnumerateArray().Select(x => x.GetString()!).ToArray();

    [Fact]
    public void The_System_diff_tab_is_drawn_for_a_task_with_a_run_and_has_the_explainer_frame_only_when_a_page_exists()
    {
        if (RunNode() is not { } r) return;
        // The shared panel (D-036, D-123): the three tabs always show. Without an explainer page the System diff tab holds the
        // raw diff only: no frame.
        foreach (var none in new[] { "noDiff", "diffWithoutPage" })
        {
            var v = r.GetProperty(none);
            Assert.Equal(["task", "progress", "diff"], Strings(v.GetProperty("tabs")));
            Assert.Empty(v.GetProperty("frames").EnumerateArray());
        }

        Assert.Equal(1, r.GetProperty("noDiff").GetProperty("progress").GetInt32());
        Assert.Equal(["progress"], Strings(r.GetProperty("noDiff").GetProperty("selected")));
        Assert.Equal(1, r.GetProperty("diffWithoutPage").GetProperty("rawDiffs").GetInt32());
        Assert.Equal(0, r.GetProperty("diffWithoutPage").GetProperty("progress").GetInt32());

        var noRun = r.GetProperty("noRun");
        Assert.Equal(["task", "progress", "diff"], Strings(noRun.GetProperty("tabs")));
        Assert.Empty(noRun.GetProperty("frames").EnumerateArray());
        Assert.Equal(0, noRun.GetProperty("rawDiffs").GetInt32());
        Assert.Equal(["task", "progress", "diff"], Strings(r.GetProperty("withDiffIdle").GetProperty("tabs")));
    }

    [Fact]
    public void The_raw_diff_has_a_scope_selector_that_reads_the_chosen_scope()
    {
        if (RunNode() is not { } r) return;
        var first = r.GetProperty("firstScopes");
        Assert.Equal(["whole", "redtest", "selfreview"], Strings(first.GetProperty("ids")));
        Assert.Equal(["Whole branch", "Red Test", "Self-review"], Strings(first.GetProperty("labels")));
        Assert.Equal("diff of whole", first.GetProperty("text").GetString());
        Assert.Equal(["whole"], Strings(first.GetProperty("pressed")));
        // #854: one segmented filter, not separate small buttons.
        Assert.Equal("bt-seg", first.GetProperty("group").GetString());
        Assert.All(Strings(first.GetProperty("classes")), c => Assert.Equal("bt-seg-item", c));

        var after = r.GetProperty("afterScopeClick");
        Assert.Equal("diff of redtest", after.GetProperty("text").GetString());
        Assert.Equal(["redtest"], Strings(after.GetProperty("pressed")));
        Assert.Equal("/projects/my%20key/runs/r9/diff?scope=redtest", Strings(after.GetProperty("urls")).Last());

        var urls = r.GetProperty("scopeUrls");
        Assert.Equal("/projects/my%20key/runs/r9/diff", urls.GetProperty("first").GetString());
        Assert.Equal("/projects/my%20key/runs/r9/diff?scope=redtest", urls.GetProperty("red").GetString());
    }

    [Fact]
    public void The_diff_tab_holds_a_sandboxed_frame_without_same_origin_and_an_open_in_a_new_tab_link()
    {
        if (RunNode() is not { } r) return;
        var v = r.GetProperty("explicitDiff");
        var frame = Assert.Single(v.GetProperty("frames").EnumerateArray());
        Assert.Equal("/api/projects/my%20key/runs/r9/system-diff", frame.GetProperty("src").GetString());
        Assert.Equal("allow-scripts", frame.GetProperty("sandbox").GetString());
        var link = Assert.Single(v.GetProperty("newTab").EnumerateArray());
        Assert.Equal("/api/projects/my%20key/runs/r9/system-diff", link.GetProperty("href").GetString());
        Assert.Equal("_blank", link.GetProperty("target").GetString());
        Assert.Equal("Open in a new tab", link.GetProperty("text").GetString());
        Assert.Equal(0, v.GetProperty("progress").GetInt32());
    }

    [Fact]
    public void The_panel_opens_on_System_diff_when_waiting_at_merge_otherwise_on_Progress()
    {
        if (RunNode() is not { } r) return;
        Assert.Equal(["diff"], Strings(r.GetProperty("withDiffWaiting").GetProperty("selected")));
        Assert.Equal(["progress"], Strings(r.GetProperty("withDiffIdle").GetProperty("selected")));
        // an explicit choice (for example from the address) wins over the default
        Assert.Equal(["progress"], Strings(r.GetProperty("explicitProgress").GetProperty("selected")));
        Assert.Equal(["diff"], Strings(r.GetProperty("explicitDiff").GetProperty("selected")));
    }

    [Fact]
    public void The_tab_is_kept_in_the_address_and_read_back()
    {
        if (RunNode() is not { } r) return;
        var click = r.GetProperty("afterDiffClick");
        Assert.Equal("diff", click.GetProperty("tab").GetString());
        Assert.Equal("#/p/my%20key/pipeline/7/diff", click.GetProperty("hash").GetString());
        Assert.Equal(1, click.GetProperty("repaints").GetInt32());
        var back = r.GetProperty("afterProgressClick");
        Assert.Equal("progress", back.GetProperty("tab").GetString());
        Assert.Equal("#/p/my%20key/pipeline/7", back.GetProperty("hash").GetString());

        var c = r.GetProperty("cardLinks");
        var rest = c.GetProperty("rest").EnumerateArray().ToArray();
        Assert.Equal("diff", rest[0].GetString());
        Assert.All(rest.Skip(1), x => Assert.Equal(JsonValueKind.Null, x.ValueKind));
        Assert.Equal(["#/p/my%20key/pipeline/7/diff", "#/p/my%20key/pipeline/7"], Strings(c.GetProperty("hashes")));
    }

    [Fact]
    public void The_container_posts_the_theme_on_load_and_on_every_switch_and_follows_the_reported_height()
    {
        if (RunNode() is not { } r) return;
        var sent = r.GetProperty("sent").EnumerateArray().ToArray();
        Assert.Equal(3, sent.Length);
        Assert.All(sent, s => Assert.Equal("*", s.GetProperty("origin").GetString()));
        Assert.All(sent, s => Assert.Equal("autopilot-diff-theme", s.GetProperty("data").GetProperty("type").GetString()));
        Assert.Equal("dark", sent[0].GetProperty("data").GetProperty("theme").GetString());
        Assert.Equal("light", sent[1].GetProperty("data").GetProperty("theme").GetString());
        Assert.Equal(JsonValueKind.Null, sent[2].GetProperty("data").GetProperty("theme").ValueKind);

        Assert.Equal("1235px", r.GetProperty("heightAfterOwn").GetString());
        // messages from another window or of another kind do not change the height
        Assert.Equal("1235px", r.GetProperty("heightFinal").GetString());
    }

    [Fact]
    public void A_refresh_keeps_the_same_frame_and_the_wide_row_has_no_diff_link_because_the_tab_has_it()
    {
        if (RunNode() is not { } r) return;
        var p = r.GetProperty("pageResult");
        Assert.True(p.GetProperty("sameAfterRefresh").GetBoolean());
        Assert.True(p.GetProperty("noFrameOnProgress").GetBoolean());
        Assert.True(p.GetProperty("newOnForce").GetBoolean());
        // Task 646: the wide row is the task, the dots and the time; the System diff is the panel's tab, not a link in the row.
        Assert.Empty(p.GetProperty("cardsWith").EnumerateArray());
        Assert.Empty(p.GetProperty("cardsWithout").EnumerateArray());
        var js = File.ReadAllText(Wwwroot("js/pipeline.js"));
        Assert.DoesNotContain("allow-same-origin", js, StringComparison.Ordinal);
    }
}
