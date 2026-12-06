using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>Runs the real History / Comments tabs (js/taskedit-tabs.js) in Node on a tiny fake DOM. Does nothing without Node.</summary>
public sealed class TaskEditTabsTests : IClassFixture<NodeRunner>
{
    private const string FakeDom = """
        class Node {}
        class Text extends Node { constructor(t) { super(); this.data = t; } get textContent() { return this.data; } }
        class El extends Node {
          constructor(tag) { super(); this.tagName = tag; this.attrs = {}; this.children = []; this.listeners = {}; this.className = ''; this.hidden = false; this.style = {}; this.value = ''; this.disabled = false; }
          setAttribute(k, v) { this.attrs[k] = String(v); }
          getAttribute(k) { return k in this.attrs ? this.attrs[k] : null; }
          addEventListener(t, f) { (this.listeners[t] ||= []).push(f); }
          append(...c) { this.children.push(...c); }
          replaceChildren(...c) { this.children = c; }
          fire(t, ev = {}) { for (const f of this.listeners[t] || []) f(ev); }
          click() { if (!this.disabled) this.fire('click'); }
          focus() { globalThis.focused = this; }
          get textContent() { return this.children.map(c => c.textContent).join(''); }
          set textContent(v) { this.children = [new Text(v)]; }
        }
        globalThis.Node = Node;
        globalThis.document = { createElement: t => new El(t), createTextNode: t => new Text(t) };
        const all = (el, out = []) => { out.push(el); for (const c of el.children) if (c instanceof El) all(c, out); return out; };
        const cls = (el, c) => all(el).filter(e => e.className.split(' ').includes(c));
        const texts = (el, c) => cls(el, c).map(e => e.textContent);
        const tick = () => new Promise(r => setTimeout(r, 0));
        """;

    private readonly NodeRunner node;

    public TaskEditTabsTests(NodeRunner node) => this.node = node;

    private JsonElement? Run(string body)
    {
        var tabs = NodeRunner.Wwwroot("js/taskedit-tabs.js");
        var store = NodeRunner.Wwwroot("js/taskedit-store.js");
        var script = FakeDom + $"\nconst m = await import('{tabs}'); const s = await import('{store}');\n{body}";
        return node.RunJson(script);
    }

    private static string Json(JsonElement? r) => r!.Value.GetRawText();

    private const string Setup = """
        const ago5 = new Date(Date.now() - 3600e3 * 5).toISOString();
        const hist = [{ summary: 'Created', detail: null, createdAt: ago5 }, { summary: 'Edited', detail: 'title changed', createdAt: ago5 }];
        const comms = [{ author: 'ann', body: 'first', createdAt: ago5 }, { author: 'bob', body: 'second', createdAt: ago5 }];
        const inputOf = el => all(el).find(e => e.tagName === 'textarea');
        const postBtn = el => cls(el, 'te-comment-post')[0];
        """;

    [Fact]
    public void Tab_switching_shows_only_the_active_panel_and_sets_aria_selected()
    {
        var r = Run(Setup + """
            const el = m.tabsStrip({ history: hist, comments: comms, postComment: async () => ({}) });
            const sel = () => [el.buttons.History.getAttribute('aria-selected'), el.buttons.Comments.getAttribute('aria-selected'), el.panels.History.hidden, el.panels.Comments.hidden];
            const first = sel();
            el.buttons.Comments.click();
            console.log(JSON.stringify([first, sel(), el.buttons.Comments.getAttribute('role')]));
            """);
        if (r is null) return;
        Assert.Equal("""[["true","false",false,true],["false","true",true,false],"tab"]""", Json(r));
    }

    [Fact]
    public void Arrow_keys_move_between_tabs_and_wrap()
    {
        var r = Run(Setup + """
            const el = m.tabsStrip({ history: hist, comments: comms, postComment: async () => ({}) });
            const key = (t, k) => t.fire('keydown', { key: k, preventDefault() {} });
            key(el.buttons.History, 'ArrowRight');
            const a = [el.buttons.Comments.getAttribute('aria-selected'), globalThis.focused === el.buttons.Comments];
            key(el.buttons.Comments, 'ArrowRight');
            const b = el.buttons.History.getAttribute('aria-selected');
            key(el.buttons.History, 'ArrowLeft');
            console.log(JSON.stringify([a, b, el.buttons.Comments.getAttribute('aria-selected')]));
            """);
        if (r is null) return;
        Assert.Equal("""[["true",true],"true","true"]""", Json(r));
    }

    [Fact]
    public void History_rows_have_mono_time_summary_and_optional_detail_and_an_empty_state()
    {
        var r = Run(Setup + """
            const el = m.historyPanel(hist);
            const empty = m.historyPanel([]);
            console.log(JSON.stringify([cls(el, 'te-hist-row').length, cls(el, 'te-hist-time')[0].className.split(' ').includes('mono'), texts(el, 'te-hist-time'), texts(el, 'te-hist-text'), texts(el, 'te-hist-detail'), texts(empty, 'te-empty')]));
            """);
        if (r is null) return;
        Assert.Equal("""[2,true,["5 h ago","5 h ago"],["Created","Edited"],["title changed"],["No history yet."]]""", Json(r));
    }

    [Fact]
    public void Comments_list_shows_author_and_relative_time_in_order_and_an_empty_state()
    {
        var r = Run(Setup + """
            const el = m.commentsPanel({ comments: comms, postComment: async () => ({}) });
            const empty = m.commentsPanel({ comments: [], postComment: async () => ({}) });
            console.log(JSON.stringify([texts(el, 'te-comment-who').map(t => t.replace('·', '-')), texts(el, 'te-comment-body'), cls(empty, 'te-empty')[0].hidden, cls(el, 'te-empty')[0].hidden, cls(empty, 'te-comment-list')[0].hidden]));
            """);
        if (r is null) return;
        Assert.Equal("""[["ann - 5 h ago","bob - 5 h ago"],["first","second"],false,true,true]""", Json(r));
    }

    [Fact]
    public void Posting_sends_the_text_at_once_and_leaves_the_store_clean_and_Save_untouched()
    {
        var r = Run(Setup + """
            const store = s.createChangeStore({ title: { value: 'T' } });
            let notified = 0; store.subscribe(() => notified++);
            const sent = [];
            const el = m.commentsPanel({ comments: comms, postComment: async t => { sent.push(t); return { author: 'me', body: t, createdAt: new Date().toISOString() }; } });
            const input = inputOf(el); input.value = '  hello  '; input.fire('input');
            const enabled = !postBtn(el).disabled;
            postBtn(el).click(); await tick();
            console.log(JSON.stringify([sent, enabled, texts(el, 'te-comment-body'), input.value, store.isDirty(), notified]));
            """);
        if (r is null) return;
        Assert.Equal("""[["hello"],true,["first","second","hello"],"",false,0]""", Json(r));
    }

    [Fact]
    public void A_failed_post_shows_an_error_and_keeps_the_typed_text()
    {
        var r = Run(Setup + """
            const el = m.commentsPanel({ comments: [], postComment: async () => { throw new Error('Server said no'); } });
            const input = inputOf(el); input.value = 'keep me'; input.fire('input');
            postBtn(el).click(); await tick();
            const err = cls(el, 'te-comment-error')[0];
            console.log(JSON.stringify([err.hidden, err.textContent, input.value, cls(el, 'te-comment').length, postBtn(el).disabled]));
            """);
        if (r is null) return;
        Assert.Equal("""[false,"Server said no","keep me",0,false]""", Json(r));
    }

    [Fact]
    public void Empty_or_blank_comments_are_not_posted_and_Post_is_disabled_while_in_flight()
    {
        var r = Run(Setup + """
            let calls = 0, release;
            const el = m.commentsPanel({ comments: [], postComment: () => { calls++; return new Promise(res => { release = () => res({ author: 'me', body: 'x', createdAt: new Date().toISOString() }); }); } });
            const input = inputOf(el);
            const initial = postBtn(el).disabled;
            input.value = '   '; input.fire('input');
            const blank = postBtn(el).disabled;
            postBtn(el).fire('click'); await tick();
            input.value = 'x'; input.fire('input');
            postBtn(el).click(); postBtn(el).fire('click'); await tick();
            const during = postBtn(el).disabled;
            release(); await tick();
            console.log(JSON.stringify([initial, blank, calls, during, postBtn(el).disabled]));
            """);
        if (r is null) return;
        Assert.Equal("""[true,true,1,true,true]""", Json(r));
    }

    [Fact]
    public void Shell_mounts_the_tabs_in_the_strip_and_css_uses_tokens_and_touch_targets()
    {
        // The shell draws the tabs strip (History and Comments tabs, then the panel of the open one) in its te-strip region.
        var r = Run($"const sh = await import('{NodeRunner.Wwwroot("js/taskedit.js")}');"
            + " const page = sh.renderShell(5, { history: [{ summary: 'Task created.', createdAt: '2026-11-28T12:18:00Z' }], comments: [{ author: 'me', body: 'first', createdAt: '2026-11-28T12:20:00Z' }] });"
            + " const strip = all(page).find(e => e.attrs['data-part'] === 'te-strip');"
            + " console.log(JSON.stringify([cls(strip, 'te-tab').map(t => t.textContent.replace(/[^A-Za-z]/g, '')), cls(strip, 'te-hist-time').length, texts(strip, 'te-hist-summary').length]));");
        if (r is not null) Assert.Equal("""[["History","Comments"],1,1]""", Json(r));

        var css = CssSheet.Load();
        Assert.Equal("0 0 auto", css.Value(".te-hist-time", "flex"));
        Assert.Equal("6rem", css.Value(".te-hist-time", "min-width"));
        Assert.StartsWith("var(--mono)", css.Value(".te-hist-time", "font-family"));
        Assert.Equal("var(--h-touch)", css.Value(".te-tab", "min-height", "(max-width: 640px)"));
        Assert.Equal("var(--h-touch)", css.Value(".te-comment-post", "min-height", "(max-width: 640px)"));
    }
}
