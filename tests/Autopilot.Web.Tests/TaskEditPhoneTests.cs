using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>Phone layout of the task edit page (js/taskedit-phone.js): run in Node on a tiny fake DOM, CSS read as text.</summary>
public sealed class TaskEditPhoneTests
{
    private const string FakeDom = """
        class Node {}
        class Text extends Node { constructor(t) { super(); this.data = t; } get textContent() { return this.data; } }
        class El extends Node {
          constructor(tag) { super(); this.tagName = tag; this.attrs = {}; this.children = []; this.listeners = {}; this.className = ''; this.style = {}; this.disabled = false; this.readOnly = false; this.value = ''; this.hidden = false; }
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
        const label = s => s.children[0].children[0].textContent;
        const isOpen = s => s.children[0].getAttribute('aria-expanded') === 'true';
        const texts = el => el.children.map(c => c.textContent);
        """;

    private static JsonElement? Run(string body)
    {
        string Uri(string f) => new Uri(WwwrootFiles.FullPath("js/" + f)).AbsoluteUri;
        var script = FakeDom + $"\nconst S = await import('{Uri("taskedit-store.js")}'); const P = await import('{Uri("taskedit-phone.js")}');"
            + $" const T = await import('{Uri("taskedit.js")}');\n{body}";
        ProcessStartInfo info = new("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add("--input-type=module");
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(script);
        Process? started;
        try { started = Process.Start(info); }
        catch (System.ComponentModel.Win32Exception) { return null; }
        using var process = started ?? throw new InvalidOperationException("node did not start");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return JsonDocument.Parse(output).RootElement.Clone();
    }

    private const string Mk = "const mk = () => S.createChangeStore({ title: { label: 'Title', value: 'Sample task' }, text: { label: 'Text', value: 'Some text' }, labels: { label: 'Labels', value: ['ui'] } });\n";

    private static string Css() => File.ReadAllText(WwwrootFiles.FullPath("app.css")).Replace("\r\n", "\n");

    [Fact]
    public void DefaultOpen_opens_Text_and_sections_with_an_error_or_changed_marker_only()
    {
        var r = Run("console.log(JSON.stringify([P.defaultOpen(P.ACCORDION, {}), P.defaultOpen(P.ACCORDION, { Paths: { error: true }, Pool: { changed: true }, Labels: { changed: false } }),"
            + " P.defaultOpen(P.ACCORDION, { Text: { changed: true }, Nope: { error: true } }), P.defaultOpen()]));");
        if (r is null) return;
        Assert.Equal("[[\"Text\"],[\"Text\",\"Paths\",\"Pool\"],[\"Text\"],[\"Text\"]]", r.Value.GetRawText());
    }

    [Fact]
    public void ChangedMarkers_map_store_fields_to_their_sections()
    {
        var r = Run("console.log(JSON.stringify(P.changedMarkers(['title', 'labels', 'paths', 'parent', 'other'])));");
        if (r is null) return;
        Assert.Equal("{\"Text\":{\"changed\":true},\"Labels\":{\"changed\":true},\"Paths\":{\"changed\":true},\"Parent group\":{\"changed\":true}}", r.Value.GetRawText());
    }

    [Fact]
    public void MoreItems_list_pool_triage_close_and_the_tracker_link_only_for_tracker_projects()
    {
        var r = Run("const l = o => P.moreItems(o).map(i => i.label); console.log(JSON.stringify([l({}), l({ tracker: true }), l({ closed: true })]));");
        if (r is null) return;
        Assert.Equal("[[\"Add to pool\",\"Triage again\",\"Close task\"],[\"Add to pool\",\"Triage again\",\"Close in tracker\",\"Open in tracker\"],[\"Add to pool\",\"Triage again\",\"Reopen task\"]]",
            r.Value.GetRawText());
    }

    [Fact]
    public void IsPhoneLayout_follows_the_touch_query_or_a_touch_root()
    {
        var r = Run("let asked = null; const mq = m => ({ matchMedia: q => { asked = q; return { matches: m }; } });"
            + " const touch = { document: { documentElement: { classList: { contains: c => c === 'touch' } } } };"
            + " console.log(JSON.stringify([P.isPhoneLayout(mq(true)), asked, P.isPhoneLayout(mq(false)), P.isPhoneLayout(touch), P.isPhoneLayout({}), P.PHONE_QUERY]));");
        if (r is null) return;
        Assert.Equal("[true,\"(pointer: coarse), (max-width: 640px)\",false,true,false,\"(pointer: coarse), (max-width: 640px)\"]", r.Value.GetRawText());
    }

    [Fact]
    public void Phone_shell_has_a_task_bar_a_two_line_title_and_both_accordions()
    {
        var r = Run(Mk + "const e = T.renderShell(7, { phone: true, store: mk() }); const bar = e.find('te-taskbar');"
            + " const t = e.find('te-title');"
            + " console.log(JSON.stringify([e.className, bar.find('te-back') !== null, bar.find('te-number').textContent, bar.find('te-state').textContent, bar.find('te-unsaved').textContent,"
            + " t.tagName, t.getAttribute('rows'), e.find('te-accordion').children.map(label), e.find('te-accordion-2').children.map(label), e.find('te-columns'), e.find('te-strip')]));");
        if (r is null) return;
        Assert.Equal("[\"te-page is-phone\",true,\"#7\",\"Open\",\"All changes saved\",\"textarea\",\"2\","
            + "[\"Text\",\"Labels\",\"Paths\",\"Parent group\",\"Triage\",\"Pool\"],[\"History\",\"Comments\"],null,null]", r.Value.GetRawText());
    }

    [Fact]
    public void Phone_title_takes_no_line_breaks_from_Enter_or_paste()
    {
        var r = Run(Mk + "const s = mk(); const e = T.renderShell(7, { phone: true, store: s }); const t = e.find('te-title');"
            + " let blocked = 0; let other = 0; t.fire('keydown', { key: 'Enter', preventDefault: () => { blocked++; } }); t.fire('keydown', { key: 'a', preventDefault: () => { other++; } });"
            + " t.value = 'First line\\nsecond\\r\\n\\r\\nthird\\rend'; t.fire('input');"
            + " console.log(JSON.stringify([blocked, other, t.value, s.get('title'), s.isDirty()]));");
        if (r is null) return;
        Assert.Equal("[1,0,\"First line second third end\",\"First line second third end\",true]", r.Value.GetRawText());
    }

    [Fact]
    public void Phone_opens_Text_and_marked_sections_by_default_and_closes_the_rest()
    {
        var r = Run(Mk + "const clean = T.renderShell(7, { phone: true, store: mk() });"
            + " const s = mk(); s.set('labels', ['ui', 'web']); const marked = T.renderShell(7, { phone: true, store: s, markers: { Pool: { error: true } } });"
            + " const state = e => e.find('te-accordion').children.concat(e.find('te-accordion-2').children).map(x => label(x) + ':' + isOpen(x));"
            + " console.log(JSON.stringify([state(clean), state(marked)]));");
        if (r is null) return;
        Assert.Equal("[[\"Text:true\",\"Labels:false\",\"Paths:false\",\"Parent group:false\",\"Triage:false\",\"Pool:false\",\"History:false\",\"Comments:false\"],"
            + "[\"Text:true\",\"Labels:true\",\"Paths:false\",\"Parent group:false\",\"Triage:false\",\"Pool:true\",\"History:false\",\"Comments:false\"]]", r.Value.GetRawText());
    }

    [Fact]
    public void Bottom_bar_has_Discard_Triage_Save_and_More_and_reuses_the_header_rules()
    {
        var r = Run(Mk + "const s = mk(); let saved = 0; const e = T.renderShell(7, { phone: true, store: s, onSave: async () => { saved++; } });"
            + " const bar = e.find('te-bottombar'); const o = [texts(bar), bar.find('te-save').disabled, bar.find('te-discard').disabled, bar.find('te-bar-triage').disabled];"
            + " s.set('title', 'Other'); o.push(bar.find('te-save').disabled, e.find('te-unsaved').textContent); await bar.find('te-save').click(); o.push(saved, s.isDirty());"
            + " console.log(JSON.stringify(o));");
        if (r is null) return;
        Assert.Equal("[[\"Discard\",\"Triage\",\"Save\",\"More\"],true,true,true,false,\"Unsaved: Title\",1,false]", r.Value.GetRawText());
    }

    [Fact]
    public void More_sheet_lists_the_items_and_Close_task_asks_first()
    {
        var r = Run(Mk + "let closed = 0; let asked = 0; let triaged = 0; let pooled = 0;"
            + " const e = T.renderShell(7, { phone: true, store: mk(), confirm: async () => { asked++; return true; }, onTriage: async () => { triaged++; }, onAddToPool: async () => { pooled++; },"
            + " actions: { close: async () => { closed++; } } });"
            + " const sheet = e.find('te-sheet-layer'); const o = [sheet.hidden]; await e.find('te-more').click();"
            + " o.push(sheet.hidden, texts(e.find('te-sheet').children[0]), e.find('te-sheet-tracker'));"
            + " await e.find('te-sheet-triage').click(); o.push(sheet.hidden, triaged); await e.find('te-more').click(); await e.find('te-sheet-add-pool').click(); o.push(pooled);"
            + " await e.find('te-more').click(); await e.find('te-sheet-close').click(); o.push(asked, closed, e.find('te-state').textContent);"
            + " await e.find('te-more').click(); o.push(texts(e.find('te-sheet').children[0])[2]); await e.find('te-sheet-cancel').click(); o.push(sheet.hidden);"
            + " console.log(JSON.stringify(o));");
        if (r is null) return;
        Assert.Equal("[true,false,[\"Add to pool\",\"Triage again\",\"Close task\"],null,true,1,1,1,1,\"Closed\",\"Reopen task\",true]", r.Value.GetRawText());
    }

    [Fact]
    public void Tracker_project_keeps_title_and_text_read_only_adds_Open_in_tracker_and_keeps_triage_and_pool()
    {
        var r = Run(Mk + "const s = mk(); const e = T.renderShell(7, { phone: true, store: s, readOnly: true, trackerUrl: 'https://tracker.example/7', onTriage: async () => {}, onAddToPool: async () => {} });"
            + " const t = e.find('te-title'); t.value = 'Changed'; t.fire('input'); await e.find('te-more').click(); const link = e.find('te-sheet-tracker');"
            + " console.log(JSON.stringify([t.readOnly, e.editor.textarea.readOnly, s.isDirty(), texts(e.find('te-sheet').children[0]), link.tagName, link.getAttribute('href'),"
            + " e.find('te-sheet-triage').disabled, e.find('te-sheet-add-pool').disabled, e.find('te-bar-triage').disabled]));");
        if (r is null) return;
        Assert.Equal("[true,true,false,[\"Add to pool\",\"Triage again\",\"Close in tracker\",\"Open in tracker\"],\"a\",\"https://tracker.example/7\",false,false,false]", r.Value.GetRawText());
    }

    [Fact]
    public void Desktop_shell_is_unchanged_without_phone()
    {
        var r = Run(Mk + "const e = T.renderShell(7, { store: mk() }); const t = e.find('te-title');"
            + " console.log(JSON.stringify([e.className, t.tagName, e.find('te-columns') !== null, e.find('te-strip') !== null, e.find('te-bottombar'), e.find('te-taskbar'), e.phone]));");
        if (r is null) return;
        Assert.Equal("[\"te-page\",\"input\",true,true,null,null,null]", r.Value.GetRawText());
    }

    [Fact]
    public void Phone_css_is_scoped_sticky_safe_area_padded_44px_and_tokened()
    {
        var css = Css();
        var start = css.IndexOf("/* Task edit, phone layout", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = css.IndexOf(".stepper {", start, StringComparison.Ordinal);
        var block = css[start..end];
        Assert.Matches(@"\.te-bottombar \{[^}]*position: sticky; bottom: 0;[^}]*env\(safe-area-inset-bottom\)", block);
        Assert.Matches(@"\.te-sheet \{[^}]*env\(safe-area-inset-bottom\)", block);
        Assert.Matches(@"\.te-bottombar button \{[^}]*flex: 1 1 0;[^}]*min-height: var\(--h-touch\)", block);
        Assert.Contains(".te-bottombar .te-save { flex: 2 1 0;", block);
        Assert.Matches(@"\.te-page\.is-phone button, [^{]*\{ min-height: var\(--h-touch\); \}", block);
        Assert.Matches(@"\.te-sheet-item \{[^}]*min-height: var\(--h-touch\)", block);
        Assert.Matches(@"\.te-back \{[^}]*min-height: var\(--h-touch\)", block);
        // Colours come only from the theme tokens, so light and dark both work.
        Assert.DoesNotMatch(new Regex(@"#[0-9a-fA-F]{3,8}\b|rgba?\("), block);
        // Desktop selectors are not restyled: shared ones are only touched under .te-page.is-phone.
        Assert.DoesNotContain("\n.te-head {", block);
        Assert.DoesNotContain("\n.te-header {", block);
        Assert.DoesNotContain("\n.te-columns", block);
    }
}
