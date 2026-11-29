using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>Runs the change store, header and leave guard (js/taskedit-*.js) in Node on a tiny fake DOM.</summary>
public sealed class TaskEditHeaderTests
{
    private const string FakeDom = """
        class Node {}
        class Text extends Node { constructor(t) { super(); this.data = t; } get textContent() { return this.data; } }
        class El extends Node {
          constructor(tag) { super(); this.tagName = tag; this.attrs = {}; this.children = []; this.listeners = {}; this.className = ''; this.style = {}; this.disabled = false; this.readOnly = false; this.value = ''; }
          setAttribute(k, v) { this.attrs[k] = String(v); }
          getAttribute(k) { return k in this.attrs ? this.attrs[k] : null; }
          addEventListener(t, f) { (this.listeners[t] ||= []).push(f); }
          append(...c) { this.children.push(...c); }
          async click() { if (this.disabled) return; for (const f of this.listeners.click || []) await f({}); }
          fire(t) { for (const f of this.listeners[t] || []) f({}); }
          find(part) { if (this.attrs['data-part'] === part) return this; for (const c of this.children) { const r = c.find?.(part); if (r) return r; } return null; }
          get textContent() { return this.children.map(c => c.textContent).join(''); }
          set textContent(v) { this.children = [new Text(v)]; }
        }
        globalThis.Node = Node;
        globalThis.document = { createElement: t => new El(t), createTextNode: t => new Text(t) };
        const mkWin = () => {
          const l = {};
          let hash = '#/a';
          const location = { get hash() { return hash; }, set hash(v) { hash = v; for (const f of [...(l.hashchange || [])]) f({}); } };
          const w = { location, addEventListener: (t, f) => (l[t] ||= []).push(f), removeEventListener: (t, f) => { l[t] = (l[t] || []).filter(x => x !== f); }, l,
            go(v) { location.hash = v; } };
          return w;
        };
        """;

    private static JsonElement? Run(string body)
    {
        string Uri(string f) => new Uri(WwwrootFiles.FullPath("js/" + f)).AbsoluteUri;
        var script = FakeDom + $"\nconst S = await import('{Uri("taskedit-store.js")}'); const H = await import('{Uri("taskedit-header.js")}');"
            + $" const G = await import('{Uri("taskedit-guard.js")}'); const T = await import('{Uri("taskedit.js")}');\n{body}";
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

    private const string Mk = "const mk = () => S.createChangeStore({ title: { label: 'Title', value: 'A' }, text: { label: 'Text', value: 'x' } });\n";

    [Fact]
    public void Store_is_dirty_only_while_a_field_differs_and_reverting_removes_it()
    {
        var r = Run(Mk + "const s = mk(); const o = [s.isDirty()]; s.set('title', 'B'); s.set('text', 'y'); o.push(s.isDirty(), s.changed()); s.set('title', 'A'); o.push(s.changed()); s.set('text', 'x'); o.push(s.isDirty()); console.log(JSON.stringify(o));");
        if (r is null) return;
        Assert.Equal("[false,true,[\"title\",\"text\"],[\"text\"],false]", r.Value.GetRawText());
    }

    [Fact]
    public void Store_markSaved_keeps_current_values_and_discard_restores_saved_ones()
    {
        var r = Run(Mk + "const s = mk(); s.set('title', 'B'); s.markSaved(); const o = [s.isDirty(), s.get('title')]; s.set('title', 'C'); s.discard(); o.push(s.get('title'), s.isDirty()); console.log(JSON.stringify(o));");
        if (r is null) return;
        Assert.Equal("[false,\"B\",\"B\",false]", r.Value.GetRawText());
    }

    [Fact]
    public void Header_shows_number_title_and_state_pill()
    {
        var r = Run(Mk + "const o = ['open', 'closed', 'draft'].map(st => { const e = H.editHeader({ store: mk(), number: 369, state: st }); return [e.find('te-number').textContent, e.find('te-title').value, e.find('te-state').textContent]; }); console.log(JSON.stringify(o));");
        if (r is null) return;
        Assert.Equal("[[\"#369\",\"A\",\"Open\"],[\"#369\",\"A\",\"Closed\"],[\"#369\",\"A\",\"Draft\"]]", r.Value.GetRawText());
    }

    [Fact]
    public void Clean_header_disables_buttons_and_says_all_changes_saved()
    {
        var r = Run(Mk + "const e = H.editHeader({ store: mk(), number: 1 }); console.log(JSON.stringify([e.find('te-save').disabled, e.find('te-discard').disabled, e.find('te-unsaved').textContent]));");
        if (r is null) return;
        Assert.Equal("[true,true,\"All changes saved\"]", r.Value.GetRawText());
    }

    [Fact]
    public void Dirty_header_enables_buttons_and_lists_changed_fields()
    {
        var r = Run(Mk + "const s = mk(); const e = H.editHeader({ store: s, number: 1 }); s.set('title', 'B'); s.set('text', 'y'); console.log(JSON.stringify([e.find('te-save').disabled, e.find('te-discard').disabled, e.find('te-unsaved').textContent]));");
        if (r is null) return;
        Assert.Equal("[false,false,\"Unsaved: Title, Text\"]", r.Value.GetRawText());
    }

    [Fact]
    public async Task Discard_restores_and_Save_calls_onSave_then_marks_saved()
    {
        var r = Run(Mk + "const s = mk(); let calls = 0; const e = H.editHeader({ store: s, number: 1, onSave: async () => { calls++; } });"
            + "s.set('title', 'B'); await e.find('te-discard').click(); const o = [s.get('title'), e.find('te-title').value, e.find('te-unsaved').textContent];"
            + "s.set('title', 'B'); await e.find('te-save').click(); o.push(calls, s.isDirty(), s.getSaved('title'), e.find('te-unsaved').textContent);"
            + "const f = mk(); const e2 = H.editHeader({ store: f, number: 1, onSave: async () => { throw new Error('no'); } }); f.set('title', 'Z'); await e2.find('te-save').click(); o.push(f.isDirty());"
            + "console.log(JSON.stringify(o));");
        await Task.CompletedTask;
        if (r is null) return;
        Assert.Equal("[\"A\",\"A\",\"All changes saved\",1,false,\"B\",\"All changes saved\",true]", r.Value.GetRawText());
    }

    [Fact]
    public void Read_only_title_input_is_readonly_and_ignores_typing()
    {
        var r = Run(Mk + "const s = mk(); const e = H.editHeader({ store: s, number: 1, readOnly: true }); const t = e.find('te-title'); t.value = 'Q'; t.fire('input');"
            + "const w = H.editHeader({ store: mk(), number: 1 }).find('te-title'); console.log(JSON.stringify([t.readOnly, s.isDirty(), w.readOnly]));");
        if (r is null) return;
        Assert.Equal("[true,false,false]", r.Value.GetRawText());
    }

    [Fact]
    public void Beforeunload_prevents_default_only_while_dirty_and_cleanup_removes_it()
    {
        var r = Run(Mk + "const s = mk(); const w = mkWin(); const off = G.leaveGuard(s, { win: w, confirm: () => true }); const fire = () => { let p = false; for (const f of w.l.beforeunload) f({ preventDefault() { p = true; } }); return p; };"
            + "const o = [fire()]; s.set('title', 'B'); o.push(fire()); off(); o.push(w.l.beforeunload.length, w.l.hashchange.length); console.log(JSON.stringify(o));");
        if (r is null) return;
        Assert.Equal("[false,true,0,0]", r.Value.GetRawText());
    }

    [Fact]
    public void Hash_navigation_asks_only_while_dirty_and_stays_when_declined()
    {
        var r = Run(Mk + "const s = mk(); const w = mkWin(); let asked = 0; let answer = false; G.leaveGuard(s, { win: w, confirm: () => { asked++; return answer; } });"
            + "w.go('#/b'); const o = [asked, w.location.hash]; s.set('title', 'B'); w.go('#/c'); o.push(asked, w.location.hash); answer = true; w.go('#/d'); o.push(asked, w.location.hash); console.log(JSON.stringify(o));");
        if (r is null) return;
        Assert.Equal("[0,\"#/b\",1,\"#/b\",2,\"#/d\"]", r.Value.GetRawText());
    }

    [Fact]
    public void RenderShell_fills_the_header_and_keeps_the_other_regions()
    {
        var r = Run("const e = T.renderShell(369); console.log(JSON.stringify([e.find('te-header').find('te-save') !== null, e.find('te-text') !== null, e.find('te-side') !== null, e.find('te-strip') !== null]));");
        if (r is null) return;
        Assert.Equal("[true,true,true,true]", r.Value.GetRawText());
    }

    [Fact]
    public void New_code_has_no_network_and_css_is_sticky_tokened_and_44px_on_phones()
    {
        foreach (var f in new[] { "taskedit-store.js", "taskedit-header.js", "taskedit-guard.js" })
        {
            var js = File.ReadAllText(WwwrootFiles.FullPath("js/" + f));
            Assert.DoesNotContain("fetch(", js);
            Assert.DoesNotContain("api.js", js);
        }
        var css = File.ReadAllText(WwwrootFiles.FullPath("app.css"));
        Assert.Matches(@"\.te-header\s*\{[^}]*position: sticky", css);
        Assert.Matches(@"\.te-header\s*\{[^}]*background: var\(--surface\)", css);
        Assert.Matches(@"@media \(max-width: 600px\)\s*\{[\s\S]*?\.te-actions button\s*\{[^}]*var\(--h-touch\)", css);
    }
}
