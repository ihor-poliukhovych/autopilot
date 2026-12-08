using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>Phone layout of the task edit page (js/taskedit-phone.js): run in Node on a tiny fake DOM, CSS read as text.</summary>
public sealed class TaskEditPhoneTests : IClassFixture<NodeRunner>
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

    private readonly NodeRunner node;

    public TaskEditPhoneTests(NodeRunner node) => this.node = node;

    private JsonElement? Run(string body)
    {
        string Uri(string f) => NodeRunner.Wwwroot("js/" + f);
        var script = FakeDom + $"\nconst S = await import('{Uri("taskedit-store.js")}'); const P = await import('{Uri("taskedit-phone.js")}');"
            + $" const T = await import('{Uri("taskedit.js")}');\n{body}";
        return node.RunJson(script);
    }

    private const string Mk = "const mk = () => S.createChangeStore({ title: { label: 'Title', value: 'Sample task' }, text: { label: 'Text', value: 'Some text' }, labels: { label: 'Labels', value: ['ui'] } });\n";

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
    public void MoreItems_list_only_the_tracker_link_and_only_for_tracker_projects_and_no_run_action()
    {
        var r = Run("const l = o => P.moreItems(o).map(i => i.label); console.log(JSON.stringify([l({}), l({ tracker: true })]));");
        if (r is null) return;
        Assert.Equal("[[],[\"Open in tracker\"]]", r.Value.GetRawText());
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
    public void Bottom_bar_has_Discard_and_Save_no_run_action_and_reuses_the_header_rules()
    {
        var r = Run(Mk + "const s = mk(); let saved = 0; const e = T.renderShell(7, { phone: true, store: s, onSave: async () => { saved++; } });"
            + " const bar = e.find('te-bottombar'); const o = [texts(bar), bar.find('te-save').disabled, bar.find('te-discard').disabled, bar.find('te-bar-triage')];"
            + " s.set('title', 'Other'); o.push(bar.find('te-save').disabled, e.find('te-unsaved').textContent); await bar.find('te-save').click(); o.push(saved, s.isDirty());"
            + " console.log(JSON.stringify(o));");
        if (r is null) return;
        Assert.Equal("[[\"Discard\",\"Save\"],true,true,null,false,\"Unsaved: Title\",1,false]", r.Value.GetRawText());
    }

    [Fact]
    public void Non_tracker_phone_page_has_no_More_button_and_no_run_action_in_the_sheet()
    {
        var r = Run(Mk + "const e = T.renderShell(7, { phone: true, store: mk(), state: 'closed' });"
            + " const sheet = e.find('te-sheet-layer'); const o = [sheet.hidden, e.find('te-bottombar').find('te-more'), e.find('te-sheet-triage'), e.find('te-sheet-add-pool'), e.find('te-sheet-close')];"
            + " await e.phone.openSheet(); o.push(sheet.hidden, texts(e.find('te-sheet').children[0]), e.find('te-sheet-tracker')); await e.find('te-sheet-cancel').click(); o.push(sheet.hidden);"
            + " console.log(JSON.stringify(o));");
        if (r is null) return;
        Assert.Equal("[true,null,null,null,null,false,[],null,true]", r.Value.GetRawText());
    }

    [Fact]
    public void Tracker_project_keeps_title_and_text_read_only_adds_Open_in_tracker_and_has_no_run_action()
    {
        var r = Run(Mk + "const s = mk(); const e = T.renderShell(7, { phone: true, store: s, readOnly: true, trackerUrl: 'https://tracker.example/7' });"
            + " const t = e.find('te-title'); t.value = 'Changed'; t.fire('input'); await e.find('te-more').click(); const link = e.find('te-sheet-tracker');"
            + " console.log(JSON.stringify([t.readOnly, e.editor.textarea.readOnly, s.isDirty(), texts(e.find('te-sheet').children[0]), link.tagName, link.getAttribute('href'),"
            + " e.find('te-sheet-triage'), e.find('te-sheet-add-pool'), e.find('te-bar-triage')]));");
        if (r is null) return;
        Assert.Equal("[true,true,false,[\"Open in tracker\"],\"a\",\"https://tracker.example/7\",null,null,null]", r.Value.GetRawText());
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
        var css = CssSheet.Load();
        Assert.Equal("sticky", css.Value(".te-bottombar", "position"));
        Assert.Equal("0", css.Value(".te-bottombar", "bottom"));
        Assert.Contains("env(safe-area-inset-bottom)", string.Join(" ", css.For(".te-bottombar").SelectMany(r => r.Declarations.Select(d => d.Value))));
        Assert.Contains("env(safe-area-inset-bottom)", string.Join(" ", css.For(".te-sheet").SelectMany(r => r.Declarations.Select(d => d.Value))));
        Assert.Equal("1 1 0", css.Value(".te-bottombar button", "flex"));
        Assert.Equal("var(--h-touch)", css.Value(".te-bottombar button", "min-height"));
        Assert.StartsWith("2 1 0", css.Value(".te-bottombar .te-save", "flex"));
        Assert.Equal("var(--h-touch)", css.Value(".te-page.is-phone button", "min-height"));
        Assert.Equal("var(--h-touch)", css.Value(".te-sheet-item", "min-height"));
        Assert.Equal("var(--h-touch)", css.Value(".te-back", "min-height"));
        // Colours come only from the theme tokens, so light and dark both work.
        Assert.Empty(css.RawColours(@"is-phone|\.te-(bottombar|sheet|back|taskbar|accordion)", includeRgb: true));
        // Desktop selectors are not restyled by the phone rules (they sit between .te-bottombar and .stepper in the sheet):
        // the shared ones are only touched under .te-page.is-phone.
        var first = css.Rules.ToList().FindIndex(r => r.Selectors.Any(s => s.StartsWith(".te-bottombar", StringComparison.Ordinal)));
        Assert.True(first >= 0);
        var last = css.Rules.ToList().FindIndex(first, r => r.Selectors.Contains(".stepper"));
        Assert.True(last > first);
        var phoneRules = css.Rules.Skip(first).Take(last - first).ToList();
        Assert.DoesNotContain(phoneRules, r => r.Selectors.Any(s => s is ".te-head" or ".te-header" || s.StartsWith(".te-columns", StringComparison.Ordinal)));
    }
}
