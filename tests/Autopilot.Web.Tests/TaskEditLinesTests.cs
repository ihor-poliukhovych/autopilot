using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>
/// Runs the special-line parser, the helper bar and the 'Read from the text' strip (js/taskedit-lines.js) in Node
/// on a tiny fake DOM. The Node tests do nothing on a machine without Node.
/// </summary>
public sealed class TaskEditLinesTests
{
    private const string FakeDom = """
        class Node {}
        class Text extends Node { constructor(t) { super(); this.data = t; } get textContent() { return this.data; } }
        class El extends Node {
          constructor(tag) { super(); this.tagName = tag; this.attrs = {}; this.children = []; this.listeners = {}; this.className = ''; this.hidden = false; this.style = {}; this.value = ''; this.disabled = false; this.readOnly = false; this.scrollHeight = 0; this.innerHTML = ''; }
          setAttribute(k, v) { this.attrs[k] = String(v); }
          getAttribute(k) { return k in this.attrs ? this.attrs[k] : null; }
          addEventListener(t, f) { (this.listeners[t] ||= []).push(f); }
          append(...c) { this.children.push(...c); }
          replaceChildren() { this.children = []; }
          focus() {}
          fire(t, ev = {}) { for (const f of this.listeners[t] || []) f(ev); }
          click() { this.fire('click'); }
          get textContent() { return this.children.map(c => c.textContent).join(''); }
          set textContent(v) { this.children = [new Text(v)]; }
        }
        globalThis.Node = Node;
        globalThis.document = { createElement: t => new El(t), createTextNode: t => new Text(t) };
        const all = (el, out = []) => { out.push(el); for (const c of el.children) if (c instanceof El) all(c, out); return out; };
        const cls = (el, c) => all(el).filter(e => e.className.split(' ').includes(c));
        const texts = (el, c) => cls(el, c).map(e => e.textContent);
        """;

    private static JsonElement? Run(string body)
    {
        var lines = new Uri(WwwrootFiles.FullPath("js/taskedit-lines.js")).AbsoluteUri;
        var editor = new Uri(WwwrootFiles.FullPath("js/taskedit-editor.js")).AbsoluteUri;
        var store = new Uri(WwwrootFiles.FullPath("js/taskedit-store.js")).AbsoluteUri;
        var shell = new Uri(WwwrootFiles.FullPath("js/taskedit.js")).AbsoluteUri;
        var script = FakeDom + $"\nconst m = await import('{lines}'); const ed = await import('{editor}'); const st = await import('{store}'); const sh = await import('{shell}');\n{body}";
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

    private static string Json(JsonElement? r) => r!.Value.GetRawText();

    [Fact]
    public void Parser_reads_paths_and_labels_and_ignores_duplicates_and_empty_entries()
    {
        var r = Run("""
            console.log(JSON.stringify(m.readSpecialLines('# T\nLabels: ui, , ui, pool\n\nDo it.\nPaths: src/a/**, , src/a/**, tests/**')));
            """);
        if (r is null) return;
        Assert.Equal("""{"paths":["src/a/**","tests/**"],"labels":["ui","pool"],"pathsBad":false,"labelsBad":false}""", Json(r));
    }

    [Fact]
    public void Parser_returns_empty_lists_and_no_warning_when_the_lines_are_absent()
    {
        var r = Run("""
            console.log(JSON.stringify([m.readSpecialLines('just text\nno lines'), m.readSpecialLines(''), m.readSpecialLines(null)]));
            """);
        if (r is null) return;
        var none = """{"paths":[],"labels":[],"pathsBad":false,"labelsBad":false}""";
        Assert.Equal($"[{none},{none},{none}]", Json(r));
    }

    [Fact]
    public void Parser_handles_CRLF()
    {
        var r = Run("""
            console.log(JSON.stringify(m.readSpecialLines('# T\r\nLabels: ui, pool\r\nPaths: src/a/**, docs/**\r\nmore\r\n')));
            """);
        if (r is null) return;
        Assert.Equal("""{"paths":["src/a/**","docs/**"],"labels":["ui","pool"],"pathsBad":false,"labelsBad":false}""", Json(r));
    }

    [Fact]
    public void Parser_flags_a_present_line_that_cannot_be_parsed()
    {
        var r = Run("""
            const f = t => { const x = m.readSpecialLines(t); return [x.pathsBad, x.labelsBad]; };
            console.log(JSON.stringify([f('Paths:\nLabels: ui'), f('Paths: , ;'), f('Labels: ui pool'), f('Labels: depends-on:'), f('Labels: , '), f('Labels: slice-of-'), f('Paths: a\nLabels: slice-of-2, depends-on:7')]));
            """);
        if (r is null) return;
        Assert.Equal("[[true,false],[true,false],[false,true],[false,true],[false,true],[false,true],[false,false]]", Json(r));
    }

    [Fact]
    public void Paths_helper_inserts_its_line_at_the_cursor_on_its_own_line()
    {
        var r = Run("""
            const src = 'first\nsecond';
            const mid = m.addPathsLine(src, 3);
            const atStart = m.addPathsLine(src, 6);
            const empty = m.addPathsLine('', 0);
            const crlf = m.addPathsLine('a\r\nb', 3);
            console.log(JSON.stringify([mid, atStart, empty, crlf]));
            """);
        if (r is null) return;
        Assert.Equal("""[{"text":"fir\nPaths: \nst\nsecond","cursor":11},{"text":"first\nPaths: \nsecond","cursor":13},{"text":"Paths: ","cursor":7},{"text":"a\r\nPaths: \r\nb","cursor":10}]""", Json(r));
    }

    [Fact]
    public void Paths_helper_completes_the_existing_line_and_never_duplicates_it()
    {
        var r = Run("""
            const src = 'Do it.\nPaths: src/a/**\nmore';
            const once = m.addPathsLine(src, 0);
            const twice = m.addPathsLine(once.text, 0);
            const empty = m.addPathsLine('x\nPaths:\ny', 0);
            const lines = twice.text.split('\n').filter(l => l.startsWith('Paths')).length;
            console.log(JSON.stringify([once, twice.text === once.text, twice.cursor, lines, empty]));
            """);
        if (r is null) return;
        Assert.Equal("""[{"text":"Do it.\nPaths: src/a/**, \nmore","cursor":24},true,24,1,{"text":"x\nPaths: \ny","cursor":9}]""", Json(r));
    }

    [Fact]
    public void Label_helpers_insert_a_Labels_line_at_the_cursor_or_complete_the_existing_one()
    {
        var r = Run("""
            const inserted = m.addLabelPrefix('# T\nbody', 3, 'depends-on:');
            const completed = m.addLabelPrefix('# T\nLabels: ui, pool\nbody', 0, 'slice-of-');
            const emptyLine = m.addLabelPrefix('Labels:\nbody', 0, 'depends-on:');
            console.log(JSON.stringify([inserted, completed, emptyLine]));
            """);
        if (r is null) return;
        Assert.Equal("""[{"text":"# T\nLabels: depends-on:\nbody","cursor":23},{"text":"# T\nLabels: ui, pool, slice-of-\nbody","cursor":31},{"text":"Labels: depends-on:\nbody","cursor":19}]""", Json(r));
    }

    [Fact]
    public void Label_helpers_never_add_a_duplicate_line_or_label()
    {
        var r = Run("""
            const once = m.addLabelPrefix('# T\nbody', 3, 'depends-on:');
            const twice = m.addLabelPrefix(once.text, 0, 'depends-on:');
            const there = m.addLabelPrefix('Labels: ui, depends-on:370, pool', 0, 'depends-on:');
            const again = m.addLabelPrefix(there.text, 0, 'depends-on:');
            const bare = m.addLabelPrefix('Labels: depends-on:370, depends-on:, ui', 0, 'depends-on:');
            const slice = m.addLabelPrefix('Labels: slice-of-4', 0, 'slice-of-');
            const sliceAgain = m.addLabelPrefix(slice.text, 0, 'slice-of-');
            console.log(JSON.stringify([twice.text === once.text, twice.text.split('\n').filter(l => l.startsWith('Labels')).length,
              there, again.text === there.text, again.cursor, bare, slice.text, sliceAgain.text === slice.text]));
            """);
        if (r is null) return;
        Assert.Equal("""[true,1,{"text":"Labels: ui, depends-on:370, pool, depends-on:","cursor":45},true,45,{"text":"Labels: depends-on:370, depends-on:, ui","cursor":35},"Labels: slice-of-4, slice-of-",true]""", Json(r));
    }

    [Fact]
    public void Compare_says_match_differ_or_bad()
    {
        var r = Run("""
            const read = m.readSpecialLines('Labels: ui, pool\nPaths: a, b');
            console.log(JSON.stringify([
              m.compareWithPanel(read, { paths: ['b', 'a'], labels: ['pool', 'ui'] }),
              m.compareWithPanel(read, { paths: ['a'], labels: ['pool', 'ui'] }),
              m.compareWithPanel(read, { paths: ['a', 'b'], labels: ['ui'] }),
              m.compareWithPanel(m.readSpecialLines('Paths:'), { paths: [], labels: [] }),
              m.compareWithPanel(read, null),
              m.compareWithPanel(m.readSpecialLines('none'), { paths: [], labels: [] })]));
            """);
        if (r is null) return;
        Assert.Equal("""["match","differ","differ","bad",null,"match"]""", Json(r));
    }

    [Fact]
    public void Read_strip_shows_Paths_n_the_labels_and_the_verdict()
    {
        var r = Run("""
            let panel = { paths: ['a', 'b'], labels: ['ui', 'pool'] };
            const s = m.ReadStrip({ getPanel: () => panel });
            const show = t => { s.update(t); return [texts(s, 'te-read-paths')[0], texts(s, 'te-read-labels')[0], cls(s, 'te-read-ok').length, texts(s, 'te-read-warn')]; };
            const match = show('Labels: ui, pool\nPaths: a, b');
            panel = { paths: ['a'], labels: ['ui', 'pool'] };
            const differ = show('Labels: ui, pool\nPaths: a, b');
            const bad = show('Labels: ui pool\nPaths:');
            console.log(JSON.stringify([match, differ, bad, s.attrs.role, texts(s, 'te-read-title')]));
            """);
        if (r is null) return;
        Assert.Equal("""[["Paths 2","Labels ui, pool",1,[]],["Paths 2","Labels ui, pool",0,["differ from the side panel"]],["Paths 0","Labels ui pool",0,["cannot read the Paths and Labels line"]],"status",["Read from the text"]]""", Json(r));
    }

    [Fact]
    public void Helper_bar_in_the_editor_inserts_at_the_cursor_updates_the_store_and_the_strip()
    {
        var r = Run("""
            const store = st.createChangeStore({ text: { value: 'first\nsecond' } });
            const e = ed.TextEditor({ store, helper: { getPanel: () => ({ paths: [], labels: [] }) } });
            const before = [texts(e.readStrip, 'te-read-ok').length];
            e.textarea.selectionStart = 5;
            e.helperBar.buttons['depends-on'].click();
            const afterOne = store.get('text');
            e.textarea.selectionStart = 0;
            e.helperBar.buttons['depends-on'].click();
            e.textarea.selectionStart = 0;
            e.helperBar.buttons.paths.click();
            e.helperBar.buttons.paths.click();
            console.log(JSON.stringify([before, afterOne, store.get('text'), e.textarea.value === store.get('text'), e.textarea.selectionStart,
              texts(e.readStrip, 'te-read-warn'), texts(e, 'te-helper-btn')]));
            """);
        if (r is null) return;
        Assert.Equal("""[[1],"first\nLabels: depends-on:\nsecond","Paths: \nfirst\nLabels: depends-on:\nsecond",true,7,["cannot read the Paths and Labels line"],["+ Paths line","+ depends-on","+ slice-of"]]""", Json(r));
    }

    [Fact]
    public void Read_only_helper_bar_never_edits_the_text_and_sends_Paths_to_the_side_panel()
    {
        var r = Run("""
            const store = st.createChangeStore({ text: { value: 'Labels: ui' } });
            let focused = 0;
            const e = ed.TextEditor({ store, readOnly: true, helper: { onFocusPaths: () => focused++ } });
            for (const id of ['paths', 'depends-on', 'slice-of']) e.helperBar.buttons[id].click();
            const b = e.helperBar.buttons;
            console.log(JSON.stringify([store.get('text'), store.isDirty(), e.textarea.value, focused, [b.paths.disabled, b['depends-on'].disabled, b['slice-of'].disabled]]));
            """);
        if (r is null) return;
        Assert.Equal("""["Labels: ui",false,"Labels: ui",1,[false,true,true]]""", Json(r));
    }

    [Fact]
    public void The_shell_shows_the_helper_bar_and_the_read_strip_in_the_text_region()
    {
        var r = Run("""
            const store = st.createChangeStore({ title: { value: 'T' }, text: { value: 'Paths: a' }, paths: { value: ['a'] }, labels: { value: [] } });
            const page = sh.renderShell(5, { store });
            const region = all(page).find(e => e.attrs['data-part'] === 'te-text');
            console.log(JSON.stringify([cls(region, 'te-helper').length, texts(region, 'te-read-paths'), cls(region, 'te-read-ok').length]));
            """);
        if (r is null) return;
        Assert.Equal("""[1,["Paths 1"],1]""", Json(r));
    }

    [Fact]
    public void Helper_and_strip_css_use_tokens_only_and_44px_phone_targets()
    {
        var css = File.ReadAllText(WwwrootFiles.FullPath("app.css"));
        Assert.Matches(@"\.te-read-warn\s*\{[^}]*color: var\(--amber-text\); background: var\(--amber-soft\)", css);
        Assert.Matches(@"\.te-read-ok\s*\{[^}]*color: var\(--green\)", css);
        Assert.Matches(@"@media \(max-width: 640px\)\s*\{\s*\.te-helper-btn\s*\{\s*height: var\(--h-touch\); min-width: var\(--h-touch\)", css);
        Assert.DoesNotMatch(new Regex(@"\.te-(helper|read)[\w-]*[^{]*\{[^}]*(#[0-9a-fA-F]{3,6}|rgb)"), css);
    }
}
