using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Saving an existing task on the edit page (js/taskedit-save.js, js/taskedit-header.js, js/taskedit.js,
/// js/taskedit-actions.js): the request body, the busy state, the double-submit guard and the error banner.
/// Runs in Node on a tiny fake DOM. Does nothing without Node.
/// </summary>
public sealed class TaskEditSaveTests : IClassFixture<NodeRunner>
{
    private const string FakeDom = """
        class Node {}
        class Text extends Node { constructor(t) { super(); this.data = t; } get textContent() { return this.data; } }
        class El extends Node {
          constructor(tag) { super(); this.tagName = tag; this.attrs = {}; this.children = []; this.listeners = {}; this.className = ''; this.style = {}; this.disabled = false; this.readOnly = false; this.hidden = false; this.value = ''; }
          setAttribute(k, v) { this.attrs[k] = String(v); }
          getAttribute(k) { return k in this.attrs ? this.attrs[k] : null; }
          addEventListener(t, f) { (this.listeners[t] ||= []).push(f); }
          append(...c) { this.children.push(...c); }
          replaceChildren(...c) { this.children = [...c]; }
          async click() { if (this.disabled) return; for (const f of this.listeners.click || []) await f({}); }
          fire(t, ev = {}) { for (const f of this.listeners[t] || []) f(ev); }
          find(part) { if (this.attrs['data-part'] === part) return this; for (const c of this.children) { const r = c.find?.(part); if (r) return r; } return null; }
          get textContent() { return this.children.map(c => c.textContent).join(''); }
          set textContent(v) { this.children = [new Text(v)]; }
        }
        globalThis.Node = Node;
        globalThis.document = { createElement: t => new El(t), createTextNode: t => new Text(t) };
        const tick = () => new Promise(r => setTimeout(r, 0));
        const later = () => { let done, fail; const p = new Promise((a, b) => { done = a; fail = b; }); return { p, done, fail }; };
        const mkStore = () => S.createChangeStore({
          title: { label: 'Title', value: 'Sample task' }, text: { label: 'Text', value: 'Sample text' }, labels: { label: 'Labels', value: ['ui'] },
          paths: { label: 'Paths', value: ['src/Sample/**'] }, parent: { label: 'Parent', value: 4 } });
        const typeTitle = (p, v) => { const t = p.header.find('te-title'); t.value = v; t.fire('input'); };
        const typeText = (p, v) => { const a = p.editor.textarea; a.value = v; a.fire('input'); };
        """;

    private readonly NodeRunner node;

    public TaskEditSaveTests(NodeRunner node) => this.node = node;

    private JsonElement? Run(string body)
    {
        string Uri(string f) => NodeRunner.Wwwroot("js/" + f);
        var script = FakeDom.Replace("const tick", $"const S = await import('{Uri("taskedit-store.js")}'); const T = await import('{Uri("taskedit.js")}');"
            + $" const A = await import('{Uri("taskedit-actions.js")}'); const V = await import('{Uri("taskedit-save.js")}');\nconst tick") + "\n" + body;
        return node.RunJson(script);
    }

    [Fact]
    public void Save_sends_one_PUT_with_title_text_labels_paths_parent_state_and_the_loaded_version()
    {
        var r = Run("const calls = []; const put = async (path, body) => { calls.push([path, body]); return { version: 8 }; };"
            + "const p = T.renderShell(12, { store: mkStore(), version: 7, actions: A.taskActions('demo', { put, post: async () => ({}) }) });"
            + "typeTitle(p, 'Sample task edited'); typeText(p, 'New text'); await p.header.find('te-save').click();"
            + "console.log(JSON.stringify(calls));");
        if (r is null) return;
        Assert.Equal("[[\"/projects/demo/tasks/12\",{\"title\":\"Sample task edited\",\"body\":\"New text\",\"labels\":[\"ui\"],\"paths\":[\"src/Sample/**\"],"
            + "\"parent\":4,\"state\":\"open\",\"version\":7}]]", r.Value.GetRawText());
    }

    [Theory]
    [InlineData("{ title: 'A', text: 'B', labels: ['x'], paths: [], parent: null, state: 'closed' }", "{}", "{\"title\":\"A\",\"body\":\"B\",\"labels\":[\"x\"],\"paths\":[],\"parent\":0,\"state\":\"closed\"}")]
    [InlineData("{ title: 'A', text: 'B', labels: ['x'], paths: ['src/**'], parent: 3, state: 'open' }", "{ readOnly: true, version: 2 }", "{\"paths\":[\"src/**\"],\"parent\":3,\"state\":\"open\",\"version\":2}")]
    [InlineData("{ title: 'A' }", "{ version: 0 }", "{\"title\":\"A\",\"body\":\"\",\"labels\":[],\"state\":\"open\",\"version\":0}")]
    public void Save_body_clears_parent_with_zero_leaves_out_tracker_fields_and_unknown_paths(string values, string options, string expected)
    {
        var r = Run($"console.log(JSON.stringify(V.saveBody({values}, {options})));");
        if (r is null) return;
        Assert.Equal(expected, r.Value.GetRawText());
    }

    [Fact]
    public void While_saving_the_button_spins_a_progress_line_shows_fields_are_read_only_and_the_page_is_busy()
    {
        var r = Run("const d = later(); const p = T.renderShell(12, { store: mkStore(), version: 1, actions: { save: () => d.p } });"
            + "typeTitle(p, 'Changed'); const e = p.header; const save = e.find('te-save');"
            + "const state = () => [p.getAttribute('aria-busy'), p.className.split(' ').includes('is-saving'), p.find('te-progress').hidden, save.textContent,"
            + " !!save.find('te-spinner'), save.disabled, e.find('te-title').readOnly, p.editor.textarea.readOnly, !!p.panel.inert];"
            + "const before = state(); const run = save.click(); await tick(); const during = state(); d.done({ version: 2 }); await run;"
            + "console.log(JSON.stringify([before, during, state()]));");
        if (r is null) return;
        Assert.Equal("[[\"false\",false,true,\"Save\",false,false,false,false,false],"
            + "[\"true\",true,false,\"Saving...\",true,true,true,true,true],"
            + "[\"false\",false,true,\"Save\",false,true,false,false,false]]", r.Value.GetRawText());
    }

    [Fact]
    public void A_second_click_or_Ctrl_S_while_saving_sends_no_second_request()
    {
        var r = Run("const d = later(); let calls = 0; const p = T.renderShell(12, { store: mkStore(), actions: { save: () => { calls++; return d.p; } } });"
            + "typeTitle(p, 'Changed'); const save = p.header.find('te-save'); const first = save.click(); await tick();"
            + "save.disabled = false; await Promise.race([save.click(), tick()]); let prevented = 0;"
            + "p.fire('keydown', { key: 's', ctrlKey: true, preventDefault: () => { prevented++; } }); await p.header.requestSave(); await p.saver.run();"
            + "const during = calls; d.done({ version: 3 }); await first;"
            + "typeTitle(p, 'Again'); p.fire('keydown', { key: 'S', ctrlKey: true, preventDefault: () => { prevented++; } }); await tick();"
            + "console.log(JSON.stringify([during, calls, prevented]));");
        if (r is null) return;
        Assert.Equal("[1,2,2]", r.Value.GetRawText());
    }

    [Fact]
    public void A_409_shows_a_red_alert_banner_with_the_reason_keeps_the_edits_and_says_Not_saved_and_Try_again()
    {
        var r = Run("const save = async () => { const e = new Error('The task changed since you loaded it: version 7 vs yours 6.'); e.status = 409; throw e; };"
            + "const store = mkStore(); const p = T.renderShell(12, { store, version: 6, actions: { save } });"
            + "typeTitle(p, 'Mine'); typeText(p, 'My text'); await p.header.find('te-save').click(); const b = p.find('te-banner');"
            + "console.log(JSON.stringify([b.hidden, b.getAttribute('role'), b.find('te-banner-text').textContent, store.get('title'), store.get('text'), store.isDirty(),"
            + " p.header.find('te-unsaved').textContent, p.header.find('te-save').textContent, p.header.find('te-save').disabled, p.getAttribute('aria-busy'),"
            + " p.header.find('te-title').value, p.editor.textarea.value, b.find('te-banner-retry').textContent, b.find('te-banner-copy').textContent,"
            + " b.find('te-banner-reload').textContent, p.saver.version()]));");
        if (r is null) return;
        Assert.Equal("[false,\"alert\",\"The task changed since you loaded it: version 7 vs yours 6.\",\"Mine\",\"My text\",true,"
            + "\"Not saved\",\"Try again\",false,\"false\",\"Mine\",\"My text\",\"Try again\",\"Copy my text\",\"Reload and compare\",6]", r.Value.GetRawText());
    }

    [Fact]
    public void Try_again_repeats_the_save_and_success_clears_the_banner_marks_saved_and_uses_the_new_version()
    {
        var r = Run("const bodies = []; let fail = true; const save = async (n, body) => { bodies.push([n, body.version]); if (fail) { fail = false; throw new Error('version 7 vs yours 6'); } return { version: 9 }; };"
            + "const store = mkStore(); const p = T.renderShell(12, { store, version: 6, actions: { save } }); typeTitle(p, 'Mine');"
            + "await p.header.find('te-save').click(); const b = p.find('te-banner'); const o = [b.hidden]; await b.find('te-banner-retry').click();"
            + "o.push(b.hidden, store.isDirty(), p.header.find('te-unsaved').textContent, p.header.find('te-save').textContent, p.getAttribute('aria-busy'), p.saver.version());"
            + "typeTitle(p, 'Mine again'); await p.header.find('te-save').click(); o.push(bodies); console.log(JSON.stringify(o));");
        if (r is null) return;
        Assert.Equal("[false,true,false,\"All changes saved\",\"Save\",\"false\",9,[[12,6],[12,6],[12,9]]]", r.Value.GetRawText());
    }

    [Fact]
    public void Copy_my_text_puts_the_current_text_on_the_clipboard_and_Reload_and_compare_calls_onReload()
    {
        var r = Run("const copied = []; const clipboard = { writeText: async t => { copied.push(t); } }; let reloads = 0;"
            + "const p = T.renderShell(12, { store: mkStore(), clipboard, onReload: () => { reloads++; }, actions: { save: async () => { throw new Error('version 7 vs yours 6'); } } });"
            + "typeText(p, 'My unsaved text'); await p.header.find('te-save').click(); const b = p.find('te-banner');"
            + "await b.find('te-banner-copy').click(); await b.find('te-banner-reload').click();"
            + "console.log(JSON.stringify([copied, b.find('te-banner-note').textContent, reloads]));");
        if (r is null) return;
        Assert.Equal("[[\"My unsaved text\"],\"Text copied.\",1]", r.Value.GetRawText());
    }

    [Fact]
    public void Tracker_projects_keep_title_text_and_labels_read_only_while_and_after_saving_and_do_not_send_them()
    {
        var r = Run("const d = later(); const bodies = []; const store = mkStore(); store.set('paths', ['src/Other/**']);"
            + "const p = T.renderShell(12, { store, readOnly: true, version: 3, actions: { save: (n, body) => { bodies.push(body); return d.p; } } });"
            + "const ro = () => [p.header.find('te-title').readOnly, p.editor.textarea.readOnly];"
            + "const before = ro(); const run = p.header.find('te-save').click(); await tick(); const during = ro(); d.done({ version: 4 }); await run;"
            + "console.log(JSON.stringify([before, during, ro(), bodies, store.get('title'), store.get('text')]));");
        if (r is null) return;
        Assert.Equal("[[true,true],[true,true],[true,true],[{\"paths\":[\"src/Other/**\"],\"parent\":4,\"state\":\"open\",\"version\":3}],\"Sample task\",\"Sample text\"]",
            r.Value.GetRawText());
    }

    [Fact]
    public void Without_a_loaded_store_the_shell_does_not_save_over_a_task()
    {
        var r = Run("let calls = 0; const p = T.renderShell(12, { actions: { save: async () => { calls++; return {}; } } }); typeTitle(p, 'X');"
            + "await p.header.find('te-save').click(); console.log(JSON.stringify([calls, p.saver]));");
        if (r is null) return;
        Assert.Equal("[0,null]", r.Value.GetRawText());
    }

    [Fact]
    public void Save_state_css_uses_tokens_60_percent_opacity_and_a_red_banner()
    {
        var css = CssSheet.Load();
        Assert.Equal(".6", css.Value(".te-page.is-saving .te-title", "opacity"));
        Assert.Equal(".6", css.Value(".te-page.is-saving .te-columns", "opacity"));
        Assert.Equal("1px solid var(--red)", css.Value(".te-banner", "border"));
        Assert.Equal("var(--red)", css.Value(".te-unsaved.is-failed", "color"));
        foreach (var selector in new[] { ".te-banner", ".te-spinner", ".te-progress", ".te-unsaved.is-failed" })
        {
            Assert.True(css.Has(selector), selector);
            Assert.Empty(css.RawColours("^" + System.Text.RegularExpressions.Regex.Escape(selector) + "$"));
        }

        // The save flow never reaches the network by itself: the page hands it the action that sends. A fetch that counts
        // its calls stays at zero through a failed save, a retry and a saved change.
        var r = Run("let fetched = 0; globalThis.fetch = async () => { fetched++; throw new Error('network'); }; let fail = true;"
            + "const save = async () => { if (fail) { fail = false; throw new Error('version 7 vs yours 6'); } return { version: 9 }; };"
            + "const p = T.renderShell(12, { store: mkStore(), version: 6, actions: { save } }); typeTitle(p, 'Mine'); await p.header.find('te-save').click();"
            + "await p.find('te-banner').find('te-banner-retry').click(); typeTitle(p, 'Mine again'); await p.header.find('te-save').click();"
            + "console.log(JSON.stringify([fetched, p.saver.version()]));");
        if (r is not null) Assert.Equal("[0,9]", r.Value.GetRawText());
    }
}
